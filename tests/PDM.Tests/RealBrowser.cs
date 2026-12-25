using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using PDM.Core;
using PDM.Core.Ipc;

namespace PDM.Tests;

/// <summary>
/// A real browser (Chromium, Edge …) without a window, with PDM's real extension, steered through its debugging port. The
/// test server is its proxy, which is what a VPN built into a browser is: names ending in ".test" exist only there, and the
/// server sees that a request came that way.
/// </summary>
internal sealed class RealBrowser : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly Process _process;
    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sending = new(1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _answers = new();
    private int _nextId;

    private RealBrowser(Process process) => _process = process;

    public static async Task<RealBrowser> StartAsync(string exe, string profile, string extension, string proxy)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in new[]
        {
            "--headless=new", "--user-data-dir=" + profile, "--remote-debugging-port=0", "--no-first-run", "--no-default-browser-check",
            "--disable-extensions-except=" + extension, "--load-extension=" + extension,
            "--proxy-server=" + proxy, "--proxy-bypass-list=<-loopback>", "--ignore-certificate-errors",
        }) psi.ArgumentList.Add(a);
        // As administrator (build servers) the browser would start itself anew with fewer rights; as root (containers) it has no sandbox.
        psi.ArgumentList.Add(OperatingSystem.IsWindows() ? "--do-not-de-elevate" : "--no-sandbox");
        psi.ArgumentList.Add("about:blank");
        var process = Process.Start(psi)!;
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var browser = new RealBrowser(process);
        try
        {
            var portFile = Path.Combine(profile, "DevToolsActivePort");
            string[] lines = [];
            for (var end = DateTime.UtcNow + Patience; lines.Length < 2; await Task.Delay(50))
            {
                if (process.HasExited) throw new Exception("the browser ended at once, exit code " + process.ExitCode);
                if (DateTime.UtcNow > end) throw new TimeoutException("the browser did not start");
                try { lines = File.ReadAllLines(portFile); } catch (IOException) { }
            }
            await browser._socket.ConnectAsync(new Uri($"ws://127.0.0.1:{lines[0]}{lines[1]}"), CancellationToken.None);
            _ = browser.ReadAsync();
            return browser;
        }
        catch
        {
            browser.Dispose();
            throw;
        }
    }

    private async Task ReadAsync()
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult part;
                do
                {
                    part = await _socket.ReceiveAsync(buffer, CancellationToken.None);
                    message.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);
                if (part.MessageType == WebSocketMessageType.Close) break;
                var json = JsonDocument.Parse(message.ToArray()).RootElement;
                if (json.TryGetProperty("id", out var id) && _answers.TryRemove(id.GetInt32(), out var waiting)) waiting.TrySetResult(json);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException) { }
        foreach (var waiting in _answers.Values) waiting.TrySetException(new IOException("the browser is gone"));
    }

    /// <summary>One command of the DevTools protocol.</summary>
    public async Task<JsonElement> CallAsync(string method, object? parameters = null, string? session = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var answer = _answers[id] = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var message = new Dictionary<string, object> { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new { } };
        if (session != null) message["sessionId"] = session;
        await _sending.WaitAsync();
        try { await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { _sending.Release(); }
        var json = await answer.Task.WaitAsync(Patience);
        if (json.TryGetProperty("error", out var error)) throw new Exception($"{method}: {error}");
        return json.GetProperty("result");
    }

    /// <summary>Runs a script in a page or in the extension; returns what it returns (promises are awaited).</summary>
    public async Task<JsonElement> RunAsync(string session, string script)
    {
        var result = await CallAsync("Runtime.evaluate", new { expression = script, awaitPromise = true, returnByValue = true, userGesture = true }, session);
        if (result.TryGetProperty("exceptionDetails", out var problem)) throw new Exception("script: " + problem);
        return result.GetProperty("result").TryGetProperty("value", out var value) ? value : default;
    }

    private async Task<string> AttachAsync(string target) =>
        (await CallAsync("Target.attachToTarget", new { targetId = target, flatten = true })).GetProperty("sessionId").GetString()!;

    public Task DetachAsync(string session) => CallAsync("Target.detachFromTarget", new { sessionId = session });

    /// <summary>A new tab, when its page is there.</summary>
    public async Task<string> OpenAsync(string url)
    {
        var target = (await CallAsync("Target.createTarget", new { url })).GetProperty("targetId").GetString()!;
        var session = await AttachAsync(target);
        for (var end = DateTime.UtcNow + Patience; DateTime.UtcNow < end; await Task.Delay(50))
            if ((await RunAsync(session, "location.href !== 'about:blank' && document.readyState")) is { ValueKind: JsonValueKind.String } state && state.GetString() == "complete") return session;
        throw new TimeoutException("page did not load: " + url);
    }

    private async Task<string?> FindBackgroundAsync() =>
        (await CallAsync("Target.getTargets")).GetProperty("targetInfos").EnumerateArray()
            .Where(t => t.GetProperty("type").GetString() == "service_worker" && t.GetProperty("url").GetString()!.StartsWith(ExtensionInfo.Origin, StringComparison.Ordinal))
            .Select(t => t.GetProperty("targetId").GetString()).FirstOrDefault();

    /// <summary>All that is open in the browser, for a message.</summary>
    public async Task<string> TargetsAsync() =>
        string.Join(", ", (await CallAsync("Target.getTargets")).GetProperty("targetInfos").EnumerateArray().Select(t => t.GetProperty("type") + " " + t.GetProperty("url")));

    /// <summary>The browser has put the extension's background script to sleep.</summary>
    public async Task<bool> IsAsleepAsync() => await FindBackgroundAsync() == null;

    /// <summary>The extension's background script; null while it sleeps. It cannot fall asleep until <see cref="DetachAsync"/>.</summary>
    public async Task<string?> BackgroundAsync()
    {
        if (await FindBackgroundAsync() is not { } target) return null;
        var session = await AttachAsync(target);
        for (var end = DateTime.UtcNow + Patience; (await RunAsync(session, "typeof chrome")).GetString() != "object"; await Task.Delay(50)) // only just started
            if (DateTime.UtcNow > end) throw new TimeoutException("the extension's background script did not start");
        return session;
    }

    /// <summary>CPU time of all the browser's processes so far, in seconds.</summary>
    public async Task<double> CpuSecondsAsync() =>
        (await CallAsync("SystemInfo.getProcessInfo")).GetProperty("processInfo").EnumerateArray().Sum(p => p.GetProperty("cpuTime").GetDouble());

    public void Dispose()
    {
        _socket.Dispose();
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            _process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _process.Dispose();
    }
}

/// <summary>
/// The way from the extension to this process. On Windows the real one: the helper program, registered in the registry like
/// PDM does (what was registered before is put back afterwards), and PDM's pipe. Elsewhere, where neither exists, this test
/// program plays the helper, so the extension can be tested there, too.
/// </summary>
internal sealed class BrowserBridge : IDisposable
{
    public const string HelperArgument = "--act-as-helper";

    private readonly List<Action> _undo = [];

    public BrowserBridge(string profile, string? hostExe, Func<byte[], Stream, CancellationToken, Task<byte[]?>> handler)
    {
        PipeName = OperatingSystem.IsWindows() ? AppPaths.PipeName : "pdm-tests-" + Guid.NewGuid().ToString("N")[..8];
        _handler = handler;
        var folder = Directory.CreateDirectory(Path.Combine(profile, "NativeMessagingHosts")).FullName;
        var manifest = Path.Combine(folder, AppPaths.NativeHostName + ".json");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(manifest, NativeHostRegistration.ChromiumManifest([ExtensionInfo.Origin], hostExe ?? throw new Exception("needs PDM.NativeHost.exe")));
            foreach (var root in NativeHostRegistration.RegistryRoots)
            {
                using var key = Registry.CurrentUser.CreateSubKey(root + "\\" + AppPaths.NativeHostName);
                var before = key.GetValue("") as string;
                key.SetValue("", manifest);
                _undo.Add(() =>
                {
                    if (before == null) Registry.CurrentUser.DeleteSubKeyTree(root + "\\" + AppPaths.NativeHostName, throwOnMissingSubKey: false);
                    else using (var k = Registry.CurrentUser.CreateSubKey(root + "\\" + AppPaths.NativeHostName)) k.SetValue("", before);
                });
            }
        }
        else
        {
            var script = Path.Combine(folder, "helper.sh");
            File.WriteAllText(script, $"#!/bin/sh\nexec '{Environment.ProcessPath}' '{typeof(BrowserBridge).Assembly.Location}' {HelperArgument} {PipeName} \"$@\"\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(manifest, NativeHostRegistration.ChromiumManifest([ExtensionInfo.Origin], script));
        }
        Open();
    }

    private readonly Func<byte[], Stream, CancellationToken, Task<byte[]?>> _handler;
    private IDisposable? _pipe;

    public string PipeName { get; }

    /// <summary>PDM is running.</summary>
    public void Open()
    {
        if (!OperatingSystem.IsWindows())
        {
            _pipe = new SimplePipe(PipeName, _handler);
            return;
        }
        var server = new PipeServer(PipeName, _handler);
        server.Start();
        if (!server.Running) throw new Exception("PDM app seems to be running (pipe name taken) — close it to run this test");
        _pipe = server;
    }

    /// <summary>PDM is closed.</summary>
    public void Close() => _pipe?.Dispose();

    public void Dispose()
    {
        Close();
        foreach (var undo in _undo) undo();
    }

    private sealed class SimplePipe : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();

        public SimplePipe(string name, Func<byte[], Stream, CancellationToken, Task<byte[]?>> handler) => _ = Task.Run(async () =>
        {
            while (true)
            {
                var connection = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                try { await connection.WaitForConnectionAsync(_stop.Token); }
                catch (OperationCanceledException) { await connection.DisposeAsync(); return; }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await using (connection)
                            if (await PipeFraming.ReadAsync(connection, _stop.Token) is { } request && await handler(request, connection, _stop.Token) is { } answer)
                                await PipeFraming.WriteAsync(connection, answer, _stop.Token);
                    }
                    catch (Exception ex) when (ex is not (OperationCanceledException or IOException)) { Console.Error.WriteLine("PDM stand-in: " + ex); }
                });
            }
        });

        public void Dispose() => _stop.Cancel();
    }

    /// <summary>This process was started by the browser in place of PDM.NativeHost.exe.</summary>
    public static async Task<int> ActAsHelperAsync(string pipeName, string origin)
    {
        var (stdin, stdout) = (Console.OpenStandardInput(), Console.OpenStandardOutput());
        while (await PipeFraming.ReadAsync(stdin, CancellationToken.None) is { } message)
        {
            using var pdm = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            var relay = JsonDocument.Parse(message).RootElement.GetProperty("type").GetString() == "relay";
            byte[]? answer = null;
            try
            {
                await pdm.ConnectAsync(500);
                byte[] wrapped = [.. Encoding.UTF8.GetBytes("{\"origin\":\"" + origin + "\",\"msg\":"), .. message, (byte)'}'];
                await PipeFraming.WriteAsync(pdm, wrapped, CancellationToken.None);
                if (relay)
                {
                    await Task.WhenAny(stdin.CopyToAsync(pdm), pdm.CopyToAsync(stdout));
                    return 0;
                }
                answer = await PipeFraming.ReadAsync(pdm, CancellationToken.None);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException) { if (relay) return 1; }
            await PipeFraming.WriteAsync(stdout, answer ?? BridgeProtocol.Error("not-running"), CancellationToken.None);
        }
        return 0;
    }
}
