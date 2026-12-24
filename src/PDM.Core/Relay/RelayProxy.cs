using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using PDM.Core.Engine;

namespace PDM.Core.Relay;

/// <summary>
/// Lets yt-dlp and FFmpeg work through a browser. They know proxies and a browser extension can only fetch addresses, so this
/// is a proxy that hands every request to the browser. It exists only while such a video job runs, listens on 127.0.0.1 and
/// serves only who knows its random password, which yt-dlp gets through its environment.
///
/// To pass an https request on it has to read it, so it answers with a certificate of its own that yt-dlp is told not to
/// check. It never leaves this PC: the connection to the site is made, and the site's certificate checked, by the browser.
/// </summary>
public sealed class RelayProxy : IDisposable
{
    private const int MaxHead = 64 * 1024;
    private const int MaxBody = RelaySession.MaxBody;

    private static readonly Lazy<SslStreamCertificateContext> Certificate = new(CreateCertificate);

    private readonly RelayRoute _route;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    private readonly byte[] _login;
    private volatile bool _browserGone;

    public RelayProxy(RelayRoute route)
    {
        _route = route;
        _login = Encoding.ASCII.GetBytes("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("pdm:" + _password)));
        _listener.Start();
        _ = AcceptAsync();
    }

    /// <summary>The last request found no browser: what yt-dlp then says about the site is not the reason.</summary>
    public bool BrowserGone => _browserGone;

    public string Address => $"http://pdm:{_password}@127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    /// <summary>Environment for yt-dlp (and the FFmpeg it starts): everything through this proxy.</summary>
    public Dictionary<string, string> ToolEnvironment() =>
        new() { ["HTTP_PROXY"] = Address, ["HTTPS_PROXY"] = Address, ["ALL_PROXY"] = Address, ["NO_PROXY"] = "" };

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }

    private static SslStreamCertificateContext CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=PDM on this PC", key, HashAlgorithmName.SHA256);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        // Windows' TLS cannot use a key that only exists in this process's memory: loading it from a file format stores it for
        // the current user until the certificate is released.
        var certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => certificate.Dispose();
        return SslStreamCertificateContext.Create(certificate, null, offline: true);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket socket;
            try { socket = await _listener.AcceptSocketAsync(_stop.Token).ConfigureAwait(false); }
            catch (SocketException) when (!_stop.IsCancellationRequested)
            {
                await Task.Delay(50).ConfigureAwait(false); // a client that hung up at once
                continue;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            _ = Task.Run(() => ServeAsync(socket));
        }
    }

    private async Task ServeAsync(Socket socket)
    {
        var ct = _stop.Token;
        socket.NoDelay = true;
        using var raw = new NetworkStream(socket, ownsSocket: true);
        SslStream? tls = null;
        try
        {
            var connection = new Connection(raw);
            string? site = null; // inside an https tunnel: scheme and host of its requests
            while (await connection.ReadHeadAsync(ct).ConfigureAwait(false) is { } head)
            {
                if (site == null && !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(head.Value("Proxy-Authorization") ?? ""), _login))
                {
                    await connection.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"PDM\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct).ConfigureAwait(false);
                    return;
                }
                if (site == null && head.Method == "CONNECT")
                {
                    await connection.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n", ct).ConfigureAwait(false);
                    tls = new SslStream(raw, leaveInnerStreamOpen: true);
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = Certificate.Value,
                        ApplicationProtocols = [SslApplicationProtocol.Http11],
                    }, ct).ConfigureAwait(false);
                    connection = new Connection(tls);
                    site = "https://" + (head.Target.EndsWith(":443", StringComparison.Ordinal) ? head.Target[..^4] : head.Target);
                    continue;
                }
                if (!await PassOnAsync(connection, head, site + head.Target, ct).ConfigureAwait(false)) return;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or AuthenticationException or ObjectDisposedException or InvalidDataException) { }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
        {
            // Closing without an answer tells yt-dlp that the site cannot be reached, as it would see it itself.
            if (ex is BrowserGoneException) _browserGone = true;
        }
        finally { tls?.Dispose(); }
    }

    /// <returns>Whether the connection can be used for another request.</returns>
    private async Task<bool> PassOnAsync(Connection connection, Head head, string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new InvalidDataException("address");
        byte[]? body = null;
        if (long.TryParse(head.Value("Content-Length"), out var length) && length > 0)
        {
            if (length > MaxBody) throw new InvalidDataException("body");
            body = await connection.ReadBodyAsync((int)length, ct).ConfigureAwait(false);
        }
        else if (head.Value("Transfer-Encoding") != null) throw new InvalidDataException("body of unknown size");

        var headers = head.Headers.Where(h => !RelayHeaders.IsOfConnection(h.Key) && !h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
            && !h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && !h.Key.Equals("Expect", StringComparison.OrdinalIgnoreCase)).ToList();

        await _route.WaitAsync(ct).ConfigureAwait(false);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(HttpDownloader.HeaderTimeout);
        RelayResponse answer;
        try { answer = await _route.SendAsync(head.Method, url, headers, body, limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("no response headers"); }
        _browserGone = false;

        await using (answer.Body.ConfigureAwait(false))
        {
            var clean = RelayHeaders.Clean(answer.Headers);
            var hasBody = head.Method != "HEAD" && answer.Status is >= 200 and not (204 or 304);
            var size = clean.FirstOrDefault(h => h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Value;
            var known = long.TryParse(size, out var left);
            var text = new StringBuilder($"HTTP/1.1 {answer.Status} {(HttpStatusCode)answer.Status}\r\n");
            foreach (var (name, value) in clean)
                if (IsClean(name) && IsClean(value)) text.Append(name).Append(": ").Append(value).Append("\r\n");
            if (hasBody && !known) text.Append("Transfer-Encoding: chunked\r\n");
            await connection.WriteAsync(text.Append("\r\n").ToString(), ct).ConfigureAwait(false);
            if (!hasBody) return true;

            var buffer = new byte[64 * 1024];
            while (true)
            {
                var n = await answer.Body.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (known && n > left) throw new InvalidDataException("more than announced");
                if (known) left -= n;
                else await connection.WriteAsync(n == 0 ? "0\r\n\r\n" : n.ToString("x") + "\r\n", ct).ConfigureAwait(false);
                if (n == 0) return !known || left == 0;
                await connection.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                if (!known) await connection.WriteAsync("\r\n", ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsClean(string text) => !text.AsSpan().ContainsAny('\r', '\n', '\0');

    private sealed record Head(string Method, string Target, List<KeyValuePair<string, string>> Headers)
    {
        public string? Value(string name) => Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    }

    /// <summary>One client connection: request heads and bodies in, answers out.</summary>
    private sealed class Connection(Stream stream)
    {
        private readonly byte[] _buffer = new byte[MaxHead];
        private int _start, _end;

        /// <summary>The next request; null when the client is done.</summary>
        public async Task<Head?> ReadHeadAsync(CancellationToken ct)
        {
            if (_start > 0) _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
            (_start, _end) = (0, _end - _start);
            while (true)
            {
                var size = _buffer.AsSpan(0, _end).IndexOf("\r\n\r\n"u8);
                if (size >= 0)
                {
                    _start = size + 4;
                    return Parse(Encoding.UTF8.GetString(_buffer, 0, size));
                }
                if (_end == _buffer.Length) throw new InvalidDataException("request too large");
                var n = await stream.ReadAsync(_buffer.AsMemory(_end), ct).ConfigureAwait(false);
                if (n == 0) return null;
                _end += n;
            }
        }

        private static Head Parse(string text)
        {
            var lines = text.Split("\r\n");
            var parts = lines[0].Split(' ');
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) throw new InvalidDataException("request line");
            var headers = new List<KeyValuePair<string, string>>();
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) throw new InvalidDataException("header");
                headers.Add(new(line[..colon].Trim(), line[(colon + 1)..].Trim()));
            }
            return new Head(parts[0], parts[1], headers);
        }

        public async Task<byte[]> ReadBodyAsync(int length, CancellationToken ct)
        {
            var body = new byte[length];
            var here = Math.Min(length, _end - _start);
            _buffer.AsSpan(_start, here).CopyTo(body);
            _start += here;
            await stream.ReadExactlyAsync(body.AsMemory(here), ct).ConfigureAwait(false);
            return body;
        }

        public Task WriteAsync(string text, CancellationToken ct) => WriteAsync(Encoding.UTF8.GetBytes(text), ct);

        public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            await stream.WriteAsync(data, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
    }
}
