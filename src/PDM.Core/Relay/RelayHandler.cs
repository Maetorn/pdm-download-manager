using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using PDM.Core.Engine;

namespace PDM.Core.Relay;

/// <summary>
/// PDM's own connection, and the browser in its place when the first request shows that PDM cannot get the file itself: the
/// site is blocked by the provider, does not serve this country, or made the link for the address of the browser's VPN. Once
/// PDM's own connection has worked, or the browser's, the download stays with it.
/// </summary>
/// <param name="expected">Content type the browser saw, if known.</param>
public sealed class RouteHandler(RelayRoute route, HttpMessageHandler own, HttpMessageHandler browser, string? expected) : HttpMessageHandler
{
    private readonly HttpMessageInvoker _own = new(own), _browser = new(browser);
    private volatile bool _ownWorks;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!_ownWorks) route.Start();
        if (route.InUse) return await ByBrowserAsync(request, ct).ConfigureAwait(false);
        if (_ownWorks) return await OwnAsync(request, ct).ConfigureAwait(false);

        var url = request.RequestUri;
        HttpResponseMessage? answer = null;
        Exception? error = null;
        try
        {
            answer = await OwnAsync(request, ct).ConfigureAwait(false);
            if (!IsRefusal(answer))
            {
                if ((int)answer.StatusCode < 400)
                {
                    _ownWorks = true;
                    route.OwnIsEnough();
                }
                return answer;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException) { error = ex; }

        var final = request.RequestUri; // after redirects
        try
        {
            if (route.MayTakeOver && await route.CanTakeOverAsync(ct).ConfigureAwait(false))
            {
                request.RequestUri = url;
                // Logins that PDM's own connection added, for the site and for its proxy, are not for the browser to pass on.
                request.Headers.Authorization = request.Headers.ProxyAuthorization = null;
                var other = await ByBrowserAsync(request, ct).ConfigureAwait(false);
                if (!IsRefusal(other) && (int)other.StatusCode < 400)
                {
                    answer?.Dispose();
                    route.Use();
                    Log.Info("PDM cannot get this itself, the browser can: downloading through it");
                    return other;
                }
                other.Dispose();
            }
        }
        catch (Exception ex) when (ex is not BrowserGoneException && ex is HttpRequestException or TimeoutException) { } // the browser cannot either
        catch
        {
            answer?.Dispose();
            throw;
        }
        request.RequestUri = final;
        if (answer == null) ExceptionDispatchInfo.Throw(error!);
        return answer;
    }

    private Task<HttpResponseMessage> OwnAsync(HttpRequestMessage request, CancellationToken ct) =>
        HttpDownloader.LimitHeadersAsync(t => _own.SendAsync(request, t), ct);

    private async Task<HttpResponseMessage> ByBrowserAsync(HttpRequestMessage request, CancellationToken ct)
    {
        await route.WaitAsync(ct).ConfigureAwait(false); // no part of the time a server has for its answer
        return await HttpDownloader.LimitHeadersAsync(t => _browser.SendAsync(request, t), ct).ConfigureAwait(false);
    }

    /// <summary>The site does not give PDM the file: it says so, or sends a web page where the browser saw something else.</summary>
    private bool IsRefusal(HttpResponseMessage answer) =>
        answer.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.UnavailableForLegalReasons
        || IsPage(answer.Content.Headers.ContentType?.MediaType) && !string.IsNullOrEmpty(expected) && !IsPage(expected);

    private static bool IsPage(string? type) =>
        type != null && (type.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) || type.StartsWith("application/xhtml", StringComparison.OrdinalIgnoreCase));

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _own.Dispose();
            _browser.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Lets PDM's own download engine work through a browser. Behaves like the engine's own connection: follows up to 10
/// redirects (never from https to http), cookies and site logins only go to their own host.
/// </summary>
public sealed class RelayHandler(RelayRoute route, CookieContainer? cookies) : HttpMessageHandler
{
    private const int MaxRedirects = 10;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        string? login = null;
        for (var hop = 0; ; hop++)
        {
            var url = request.RequestUri!;
            var headers = new List<KeyValuePair<string, string>>();
            foreach (var (name, values) in request.Headers.NonValidated) headers.Add(new(name, values.ToString())); // as written, like PDM's own connection
            if (request.Content != null) foreach (var (name, values) in request.Content.Headers.NonValidated) headers.Add(new(name, values.ToString()));
            if (cookies?.GetCookieHeader(url) is { Length: > 0 } own) headers.Add(new("Cookie", own));
            if (login != null) headers.Add(new("Authorization", login));

            var answer = await route.SendAsync(request.Method.Method, url.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped), headers, body, ct).ConfigureAwait(false);
            var response = new HttpResponseMessage((HttpStatusCode)answer.Status) { RequestMessage = request, Content = new StreamContent(answer.Body) };
            foreach (var (name, value) in RelayHeaders.Clean(answer.Headers))
            {
                if (name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
                {
                    try { cookies?.SetCookies(url, value); } catch (CookieException) { }
                }
                else if (!response.Headers.TryAddWithoutValidation(name, value)) response.Content.Headers.TryAddWithoutValidation(name, value);
            }

            if (hop >= MaxRedirects) return response;
            if (answer.Status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                var next = location.IsAbsoluteUri ? location : new Uri(url, location);
                if (next.Scheme != Uri.UriSchemeHttps && (next.Scheme != Uri.UriSchemeHttp || url.Scheme != Uri.UriSchemeHttp)) return response;
                response.Dispose();
                if (next.Host != url.Host) login = null;
                request.RequestUri = next;
            }
            else if (answer.Status == 401 && login == null && response.Headers.WwwAuthenticate.Any(h => h.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
                     && NetConfig.BasicLogin(url) is { } saved)
            {
                response.Dispose();
                login = saved;
            }
            else return response;
        }
    }
}

public static class RelayHeaders
{
    private static readonly HashSet<string> Connection = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "TE", "Trailer", "Upgrade", "Proxy-Authenticate", "Proxy-Authorization",
    };

    /// <summary>Belongs to one connection between two programs and is never passed on.</summary>
    public static bool IsOfConnection(string name) => Connection.Contains(name);

    /// <summary>Without what belongs to one connection; and, as the browser unpacks compressed answers, without the size and
    /// name of the compression.</summary>
    public static List<KeyValuePair<string, string>> Clean(List<KeyValuePair<string, string>> headers)
    {
        var packed = headers.Any(h => h.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase) && !h.Value.Trim().Equals("identity", StringComparison.OrdinalIgnoreCase));
        return headers.Where(h => !IsOfConnection(h.Key)
            && !(packed && (h.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)))).ToList();
    }
}
