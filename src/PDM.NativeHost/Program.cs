using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace PDM.NativeHost;

/// <summary>
/// Native messaging host started by the browser. It forwards each message from the extension to the
/// running PDM app over the per-user named pipe (tagged with the calling extension's origin) and writes
/// the answer back. When the extension fetches for PDM, it passes messages on in both directions until one side ends the
/// connection. It never touches the network or the disk except for starting PDM.exe.
/// stdout is reserved for the protocol, so nothing else is printed.
/// </summary>
internal static partial class Program
{
    private const int MaxMessage = 8 * 1024 * 1024;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);

    [GeneratedRegex("^chrome-extension://[a-p]{32}/$")]
    private static partial Regex OriginPattern();

    /// <summary>Our Firefox add-on (Firefox passes the manifest path and the calling add-on's ID).</summary>
    private const string FirefoxId = "pdm-download-manager@maetorn";

    private static async Task<int> Main(string[] args)
    {
        // Chrome/Opera/Edge pass the caller's origin as the first argument (and --parent-window=N on Windows);
        // Firefox passes the path of our host manifest and the calling add-on's ID. Only our own add-on is accepted.
        var origin = args.FirstOrDefault(a => a.StartsWith("chrome-extension://", StringComparison.Ordinal))
            ?? (args.Contains(FirefoxId, StringComparer.Ordinal) ? FirefoxId : null);
        if (origin == null || (origin != FirefoxId && !OriginPattern().IsMatch(origin))) return 2;

        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();
        var pipeName = "PDM.ipc." + (WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName);

        while (true)
        {
            byte[]? message;
            try { message = await ReadFrameAsync(stdin).ConfigureAwait(false); }
            catch { return 1; }
            if (message == null) return 0; // browser closed the port

            byte[] reply;
            try
            {
                var (type, source) = Describe(message);
                var payload = type == null ? [] : Wrap(origin, message);
                if (type == "relay") return await RelayAsync(pipeName, payload, stdin, stdout).ConfigureAwait(false);
                reply = type == null ? Error("bad-json") : await ForwardAsync(pipeName, payload, type, source).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                reply = Error(ex is TimeoutException ? "not-running" : "bridge");
            }
            try { await WriteFrameAsync(stdout, reply).ConfigureAwait(false); }
            catch { return 1; }
        }
    }

    /// <summary>What the message is for; no type when it is not a JSON object.</summary>
    private static (string? Type, string Source) Describe(byte[] message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message, new JsonDocumentOptions { MaxDepth = 16 });
            return doc.RootElement.ValueKind == JsonValueKind.Object ? (Text(doc.RootElement, "type"), Text(doc.RootElement, "source")) : (null, "");
        }
        catch (JsonException) { return (null, ""); }

        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    /// <summary>The message, by now known to be JSON, with the origin the browser told us.</summary>
    private static byte[] Wrap(string origin, byte[] message) => [.. Encoding.UTF8.GetBytes("{\"origin\":\"" + origin + "\",\"msg\":"), .. message, (byte)'}'];

    private static async Task<byte[]> ForwardAsync(string pipeName, byte[] payload, string type, string source)
    {
        // The extension waits 40 seconds in all, then the browser goes on by itself: an answer after that would reach nobody, and
        // PDM must notice (the pipe is closed) instead of downloading the file as well.
        var end = DateTime.UtcNow.AddSeconds(35);
        // The app may bring its window to the front (the browser, our parent, has the foreground right): only PDM,
        // identified by the process at the other end of the pipe, gets that right.
        var wantsForeground = type is "download" or "video" or "show";
        var reply = await TrySendAsync(pipeName, payload, TimeSpan.FromMilliseconds(800), wantsForeground, end).ConfigureAwait(false);
        if (reply != null) return reply;

        // App not running: start it for actions that need it, then retry for a while.
        // The user closed PDM on purpose (the app leaves this marker, removed when PDM starts): an automatic capture of a
        // browser download must not start it again; the browser keeps the download. Things the user asks for
        // themselves (context menu, video button, "Open PDM") still start it.
        var closedByUser = File.Exists(Path.Combine(AppContext.BaseDirectory, "closed-by-user.flag"));
        if (type is not ("download" or "video" or "show")) return Error(closedByUser ? "closed-by-user" : "not-running");
        if (closedByUser && type == "download" && source == "capture") return Error("closed-by-user");
        if (!LaunchApp()) return Error("not-installed");
        var until = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(300).ConfigureAwait(false);
            reply = await TrySendAsync(pipeName, payload, TimeSpan.FromMilliseconds(500), wantsForeground, end).ConfigureAwait(false);
            if (reply != null) return reply;
        }
        return Error("not-running");
    }

    /// <summary>Connects the extension with PDM, which uses the same message format on its pipe: bytes are passed on as they
    /// are. Ends with either side; never starts PDM.</summary>
    private static async Task<int> RelayAsync(string pipeName, byte[] first, Stream stdin, Stream stdout)
    {
        try
        {
            using var pdm = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pdm.ConnectAsync(800).ConfigureAwait(false);
            await WriteFrameAsync(pdm, first).ConfigureAwait(false);
            // Not awaited to the end: a read from the browser that is still waiting ends with this process.
            await Task.WhenAny(CopyAsync(stdin, pdm), CopyAsync(pdm, stdout)).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { return 1; }

        static async Task CopyAsync(Stream from, Stream to)
        {
            var buffer = new byte[256 * 1024];
            try
            {
                for (int n; (n = await from.ReadAsync(buffer).ConfigureAwait(false)) > 0;)
                {
                    await to.WriteAsync(buffer.AsMemory(0, n)).ConfigureAwait(false);
                    await to.FlushAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }
    }

    private static async Task<byte[]?> TrySendAsync(string pipeName, byte[] payload, TimeSpan connectTimeout, bool allowForeground, DateTime end)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync((int)connectTimeout.TotalMilliseconds).ConfigureAwait(false);
            if (allowForeground && GetNamedPipeServerProcessId(client.SafePipeHandle, out var pdm)) AllowSetForegroundWindow((int)pdm);
            await WriteFrameAsync(client, payload).ConfigureAwait(false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp((end - DateTime.UtcNow).TotalSeconds, 1, 30)));
            return await ReadFrameAsync(client, cts.Token).ConfigureAwait(false);
        }
        catch (TimeoutException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; } // pipe owned by someone else: never talk to it
    }

    private static bool LaunchApp()
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            var pathFile = Path.Combine(dir, "app-path.txt");
            if (!File.Exists(pathFile)) return false;
            var exe = File.ReadAllText(pathFile).Trim();
            if (!Path.IsPathFullyQualified(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(exe)) return false;
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
            psi.ArgumentList.Add("--tray");
            // Do not hand our stdio (the browser's pipes) to the app.
            psi.RedirectStandardInput = false;
            psi.RedirectStandardOutput = false;
            using var p = Process.Start(psi);
            return p != null;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] Error(string code) => Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"" + code + "\"}");

    private static async Task<byte[]?> ReadFrameAsync(Stream s, CancellationToken ct = default)
    {
        var header = new byte[4];
        if (!await ReadExactlyAsync(s, header, ct).ConfigureAwait(false)) return null;
        var len = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (len > MaxMessage) throw new InvalidDataException();
        var body = new byte[len];
        if (!await ReadExactlyAsync(s, body, ct).ConfigureAwait(false)) throw new EndOfStreamException();
        return body;
    }

    private static async Task<bool> ReadExactlyAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        var read = 0;
        while (read < buf.Length)
        {
            var n = await s.ReadAsync(buf.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) return read == 0 ? false : throw new EndOfStreamException();
            read += n;
        }
        return true;
    }

    private static async Task WriteFrameAsync(Stream s, byte[] body)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)body.Length);
        await s.WriteAsync(header).ConfigureAwait(false);
        await s.WriteAsync(body).ConfigureAwait(false);
        await s.FlushAsync().ConfigureAwait(false);
    }
}
