using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PDM.Core.Relay;

namespace PDM.Tests;

/// <summary>
/// Stands in for a browser with a VPN and PDM's extension: speaks the extension's side of the relay. The names ending in
/// ".test" exist nowhere, so only this browser gets there (all of them are the test server, except "dead.test"), and the
/// server can tell its requests from PDM's own ones, as a site can tell a VPN's address from the user's.
/// </summary>
internal sealed class FakeBrowser : IDisposable
{
    public const string Opera = "opera-0123456789abcdef";
    private const int Window = 1024 * 1024, Piece = 192 * 1024;

    private readonly Stream _in, _out;
    private readonly Action _close;
    private readonly TestServer _server;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _write = new(1);
    private readonly ConcurrentDictionary<int, Call> _calls = new();
    private int _parallel, _maxParallel, _cancelled;

    private sealed class Call
    {
        public CancellationTokenSource Stop { get; } = new();
        public long Unacked;
        public SemaphoreSlim Acked { get; } = new(0);
    }

    /// <summary>"GET https://host/path" of every request, in order.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();
    public int MaxParallel => Volatile.Read(ref _maxParallel);
    public int Cancelled => Volatile.Read(ref _cancelled);
    public long Sent;
    /// <summary>Misbehaves: sends without waiting for acknowledgements.</summary>
    public bool IgnoreWindow { get; init; }
    /// <summary>PDM does not need it any more.</summary>
    public bool SaidGoodbye { get; private set; }
    /// <summary>Completes when the connection has ended.</summary>
    public Task Served { get; private set; } = Task.CompletedTask;

    private FakeBrowser(TestServer server, Stream input, Stream output, Action close)
    {
        (_server, _in, _out, _close) = (server, input, output, close);
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, MaxConnectionsPerServer = 100 }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static FakeBrowser Connect(RelayHub hub, TestServer server, string client = Opera, bool ignoreWindow = false)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var socket = new TcpClient();
        socket.Connect((IPEndPoint)listener.LocalEndpoint);
        var stream = socket.GetStream();
        var browser = new FakeBrowser(server, stream, stream, socket.Dispose) { IgnoreWindow = ignoreWindow };
        browser.Served = hub.ServeAsync(new NetworkStream(listener.AcceptSocket(), ownsSocket: true), client, CancellationToken.None);
        _ = browser.RunAsync();
        return browser;
    }

    /// <summary>Connects as the extension does, through the helper program.</summary>
    public static async Task<FakeBrowser> ConnectAsync(System.Diagnostics.Process host, TestServer server, string client = Opera)
    {
        var browser = new FakeBrowser(server, host.StandardOutput.BaseStream, host.StandardInput.BaseStream, host.StandardInput.Close) { Served = host.WaitForExitAsync() };
        await browser.SendAsync(new { type = "relay", client });
        _ = browser.RunAsync();
        return browser;
    }

    private async Task RunAsync()
    {
        try
        {
            var size = new byte[4];
            while (true)
            {
                await _in.ReadExactlyAsync(size);
                var frame = new byte[BinaryPrimitives.ReadInt32LittleEndian(size)];
                if (frame.Length > 1024 * 1024) throw new InvalidDataException("browsers refuse messages above 1 MB");
                await _in.ReadExactlyAsync(frame);
                var message = JsonDocument.Parse(frame).RootElement;
                switch (message.GetProperty("t").GetString())
                {
                    case "get":
                        _calls[message.GetProperty("id").GetInt32()] = new Call();
                        _ = Task.Run(() => FetchAsync(message));
                        break;
                    case "ack":
                        if (_calls.TryGetValue(message.GetProperty("id").GetInt32(), out var acked))
                        {
                            Interlocked.Add(ref acked.Unacked, -message.GetProperty("n").GetInt64());
                            acked.Acked.Release();
                        }
                        break;
                    case "cancel":
                        Interlocked.Increment(ref _cancelled);
                        if (_calls.TryGetValue(message.GetProperty("id").GetInt32(), out var cancelled)) cancelled.Stop.Cancel();
                        break;
                    case "bye":
                        SaidGoodbye = true;
                        _close();
                        return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { foreach (var call in _calls.Values) call.Stop.Cancel(); }
    }

    private async Task FetchAsync(JsonElement message)
    {
        var id = message.GetProperty("id").GetInt32();
        var call = _calls[id];
        var ct = call.Stop.Token;
        var url = new Uri(message.GetProperty("url").GetString()!);
        Requests.Enqueue(message.GetProperty("method").GetString() + " " + url);
        try
        {
            if (url.Host == "dead.test" || !url.Host.EndsWith(".test", StringComparison.Ordinal) && !url.IsLoopback) throw new HttpRequestException("net::ERR_CONNECTION_RESET");
            using var request = new HttpRequestMessage(new HttpMethod(message.GetProperty("method").GetString()!), _server.Base + url.PathAndQuery);
            if (message.TryGetProperty("body", out var body)) request.Content = new ByteArrayContent(body.GetBytesFromBase64());
            foreach (var h in message.GetProperty("headers").EnumerateArray())
                if (!request.Headers.TryAddWithoutValidation(h[0].GetString()!, h[1].GetString())) request.Content?.Headers.TryAddWithoutValidation(h[0].GetString()!, h[1].GetString());
            request.Headers.Host = url.Authority;
            request.Headers.Add("X-Via", "browser");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var headers = response.Headers.Concat(response.Content.Headers).SelectMany(h => h.Value.Select(v => new[] { h.Key, v })).ToArray();
            await SendAsync(new { t = "head", id, status = (int)response.StatusCode, headers });

            var now = Interlocked.Increment(ref _parallel);
            for (int seen; (seen = Volatile.Read(ref _maxParallel)) < now && Interlocked.CompareExchange(ref _maxParallel, now, seen) != seen;) { }
            try
            {
                await using var content = await response.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[Piece];
                for (int n; (n = await content.ReadAsync(buffer, ct)) > 0;)
                {
                    while (!IgnoreWindow && Interlocked.Read(ref call.Unacked) >= Window) await call.Acked.WaitAsync(ct);
                    Interlocked.Add(ref call.Unacked, n);
                    Interlocked.Add(ref Sent, n);
                    await SendAsync(new { t = "data", id, d = Convert.ToBase64String(buffer, 0, n) });
                }
            }
            finally { Interlocked.Decrement(ref _parallel); }
            await SendAsync(new { t = "end", id });
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            await SendAsync(new { t = "fail", id, error = ex.Message });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
        finally { _calls.TryRemove(id, out _); }
    }

    private Task SendAsync(object message) => SendRawAsync(JsonSerializer.SerializeToUtf8Bytes(message));

    public async Task SendRawAsync(byte[] json, int? size = null)
    {
        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, size ?? json.Length);
        json.CopyTo(frame, 4);
        await _write.WaitAsync();
        try
        {
            await _out.WriteAsync(frame);
            await _out.FlushAsync();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { _write.Release(); }
    }

    /// <summary>The browser is closed.</summary>
    public void Dispose() => _close();
}
