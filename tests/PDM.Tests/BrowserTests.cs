using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PDM.Core;
using PDM.Core.Engine;
using PDM.Core.Ipc;
using PDM.Core.Models;
using PDM.Core.Relay;

namespace PDM.Tests;

/// <summary>
/// PDM's extension in a real browser, with PDM's list and engine at the other end ("--browser=path of the browser"). Its own
/// run: the tests share one browser and build on each other.
/// </summary>
internal static partial class Program
{
    /// <summary>PDM without its windows; answers the extension like the app does.</summary>
    private sealed class PdmForBrowser : IDisposable
    {
        private readonly TestContext _context = new();

        public PdmForBrowser(string folder)
        {
            var settings = new AppSettings { DownloadFolder = folder, MaxConcurrentDownloads = 5, ProxyMode = ProxyMode.None };
            settings.Normalize();
            Manager = new DownloadManager(settings, _context) { EngineOptionsOverride = () => new EngineOptions { Connections = 8, RetryDelayScale = 0.05 } };
        }

        public DownloadManager Manager { get; }
        /// <summary>The user has just switched the way through the browser off.</summary>
        public volatile bool Refuses;
        private readonly HandOvers _handOvers = new() { Patience = TimeSpan.FromSeconds(5) };
        /// <summary>How the hand-overs ended.</summary>
        public ConcurrentQueue<bool?> HandedOver { get; } = new();
        /// <summary>Everything the extension said, in order.</summary>
        public ConcurrentQueue<BridgeMessage> Heard { get; } = new();
        public string AllHeard => string.Join(", ", Heard.Select(m => m is DownloadMessage d ? "download " + string.Join(" ", d.Items.Select(i => i.Url)) : m.ToString()));
        public string? Client => Heard.Select(m => m is PingMessage p ? p.Client : m is RelayMessage r ? r.Client : m is DownloadMessage d ? d.Items[0].BrowserId : null).LastOrDefault(c => c != null);
        public RelaySession? Browser => Client is { } c ? Manager.Browsers.Find(c) : null;

        public T Ui<T>(Func<T> act) => _context.Do(act);

        public async Task<byte[]?> HandleAsync(byte[] request, Stream connection, CancellationToken ct)
        {
            BridgeMessage message;
            try { message = BridgeProtocol.Parse(request, Allowed); }
            catch (BridgeException ex) { return BridgeProtocol.Error(ex.Code); }
            Heard.Enqueue(message);
            switch (message)
            {
                case PingMessage p:
                    return BridgeProtocol.Ok(0, Ui(() => Manager.WantsBrowser(p.Client)));
                case RelayMessage when Refuses:
                    return BridgeProtocol.Error("relay");
                case RelayMessage r:
                    await Manager.Browsers.ServeAsync(connection, r.Client, ct);
                    return null;
                case DownloadMessage d:
                    List<DownloadItem> items = [];
                    await _handOvers.RunAsync(connection, d.Confirm, () => Task.FromResult((Ui(() =>
                    {
                        items = Manager.AddPending(d.Items);
                        return BridgeProtocol.Ok(d.Items.Count, Manager.WantsBrowser(d.Items[0].BrowserId), d.Confirm != null);
                    }), true)), taken =>
                    {
                        HandedOver.Enqueue(taken);
                        Ui(() =>
                        {
                            if (taken == true) foreach (var item in items) Manager.StartNow(item);
                            else if (taken == false) Manager.Remove(items, deleteFiles: false);
                            return 0;
                        });
                        return Task.CompletedTask;
                    }, ct);
                    return null;
                case HandedOverMessage h:
                    return _handOvers.Confirm(h.Id, h.Taken) ? BridgeProtocol.Ok() : BridgeProtocol.Error("id");
                default:
                    return BridgeProtocol.Error("type");
            }
        }

        public async Task<DownloadItem> ItemAsync(string url) =>
            await Until(() => Ui(() => Manager.Items.Any(i => i.Url == url)), 10) ? Ui(() => Manager.Items.First(i => i.Url == url))
                : throw new Exception("PDM did not get " + url + "; it heard: " + AllHeard);

        public void Dispose() => Manager.Dispose();
    }

    private static RealBrowser _browser = null!;
    private static BrowserBridge _bridge = null!;
    private static PdmForBrowser _pdm = null!;
    private static string _keptFolder = "";

    private static async Task RunBrowserTestsAsync(string exe, string? hostExe)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_work, "browser")).FullName;
        (var profile, _keptFolder) = NewProfile(folder);
        _pdm = new PdmForBrowser(Path.Combine(folder, "saved by PDM"));
        using var bridge = _bridge = new BrowserBridge(profile, hostExe, (r, c, ct) => _pdm.HandleAsync(r, c, ct));
        using var browser = _browser = await RealBrowser.StartAsync(exe, profile, Path.Combine(RepoRoot()!, "extension", "opera"), _srv.Base);
        var hello = await Until(() => _pdm.Client != null, 20);
        await RunAsync("Real browser: starts with PDM's extension, which says hello and gives its id", async () => Assert(hello, $"PDM heard: {_pdm.AllHeard}; helper: {await AskHelperAsync()}; running in the browser: {await _browser.TargetsAsync()}"));

        await RunAsync("Real browser: click on a file of a site only the browser reaches → PDM takes it over and downloads it through the browser", Relayed(TestBrowserHandOver));
        await RunAsync("Real browser: a site refuses PDM's address → through the browser; PDM gets it itself → the browser is let go", Relayed(TestBrowserOnlyWhenNeeded));
        await RunAsync("Real browser: PDM begins when the browser says it has let go; it goes on itself → PDM does not; says nothing → waits in the list", Relayed(TestBrowserConfirms));
        await RunAsync("Real browser: sends exactly what PDM gives it and returns the answer unchanged (http)", Relayed(() => TestBrowserFetch("http://blocked.test")));
        await RunAsync("Real browser: the same with https", Relayed(() => TestBrowserFetch("https://blocked.test")));
        await RunAsync("Real browser: switches to https by itself where a site demands it → PDM follows", Relayed(TestBrowserUpgrade));
        await RunAsync("Real browser: yt-dlp's way: PDM's local proxy, then the browser", Relayed(TestBrowserProxy));
        await RunAsync("Real browser: PDM does not want the connection → the extension does not try again", Relayed(TestBrowserRefused));
        await RunAsync("Real browser: stops with PDM: cancelled requests, a reader that does not read", Relayed(TestBrowserFlow));
        await RunAsync("Real browser: PDM closed → the browser downloads files itself; started again → the extension comes back by itself", Relayed(TestBrowserComesBack));
        await RunAsync("Real browser: speed through the browser", Relayed(TestBrowserSpeed));
        await RunAsync("Real browser: an idle connection stays as long as PDM needs it; afterwards the extension falls asleep", Relayed(TestBrowserIdle));
        await RunAsync("Real browser: newer files of the extension → it loads them by itself, once; the video button in open pages goes on working", () => TestBrowserNewExtension(exe, profile));
        _pdm.Dispose();
    }

    /// <summary>What comes back when the extension talks to the helper, for a message.</summary>
    private static Task<string> AskHelperAsync() => FromExtensionAsync("{ type: 'ping' }");

    /// <summary>The extension says something to PDM; PDM's answer.</summary>
    private static async Task<string> FromExtensionAsync(string message)
    {
        string? background;
        for (var end = DateTime.UtcNow.AddSeconds(10); (background = await _browser.BackgroundAsync()) == null; await Task.Delay(100))
            if (DateTime.UtcNow > end) return "(the extension does not run)";
        try { return (await _browser.RunAsync(background, $"chrome.runtime.sendNativeMessage('{AppPaths.NativeHostName}', {message}).then(JSON.stringify, String)")).ToString(); }
        finally { await _browser.DetachAsync(background); }
    }

    /// <summary>
    /// Waits until a script in the extension's background returns this. The browser gives no answer at all when the extension
    /// is replaced meanwhile; then it is asked again.
    /// </summary>
    private static async Task ExtensionSaysAsync(string expected, string script)
    {
        async Task<string> AskAsync()
        {
            if (await _browser.BackgroundAsync() is not { } background) return "(does not run)";
            var answer = await _browser.RunAsync(background, script);
            await _browser.DetachAsync(background);
            return answer.ToString();
        }
        var said = "";
        for (var end = DateTime.UtcNow.AddSeconds(30); said != expected && DateTime.UtcNow < end; await Task.Delay(200))
            try { said = await AskAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception ex) { said = ex.Message; }
        Eq(expected, said, "the extension: " + script);
    }

    /// <summary>What a click on PDM's icon opens; it asks PDM how things are. Does not wait: it closes when the extension reloads.</summary>
    private static Task OpenPopupAsync() => _browser.CallAsync("Target.createTarget", new { url = ExtensionInfo.Origin + "popup.html" });

    /// <summary>Settings for a new browser, and the folder where it puts what it downloads itself.</summary>
    private static (string Profile, string Kept) NewProfile(string folder)
    {
        var profile = Directory.CreateDirectory(Path.Combine(folder, "profile")).FullName;
        Directory.CreateDirectory(Path.Combine(profile, "Default"));
        var kept = Directory.CreateDirectory(Path.Combine(folder, "saved by the browser")).FullName;
        File.WriteAllText(Path.Combine(profile, "Default", "Preferences"), JsonSerializer.Serialize(new
        {
            download = new { default_directory = kept, prompt_for_download = false },
            extensions = new { ui = new { developer_mode = true } }, // like the user's: without it the extension does not come back when it reloads itself
        }));
        return (profile, kept);
    }

    private static string KeptByBrowser() => string.Join(", ", Directory.GetFiles(_keptFolder).Select(Path.GetFileName));

    /// <summary>The browser has dropped its own copy: a moment after PDM has said yes. One that it keeps would stay.</summary>
    private static async Task NothingKeptAsync() => Assert(await Until(() => KeptByBrowser() == "", 10), "the browser's own copy: " + KeptByBrowser());

    /// <summary>The browser has downloaded a file itself.</summary>
    private static async Task KeptAsync(string name, int size)
    {
        var file = Path.Combine(_keptFolder, name);
        Assert(await Until(() => File.Exists(file), 20), "the browser's downloads: " + KeptByBrowser());
        Eq(TestServer.ExpectedSha(size), Sha(file), "sha256");
        File.Delete(file);
    }

    /// <summary>A click with the mouse on a link in a page.</summary>
    private static async Task ClickAsync(string page, string href)
    {
        await _browser.RunAsync(page, $"document.body.innerHTML = '<a style=\"position:fixed;inset:0\">x</a>'; document.querySelector('a').href = {JsonSerializer.Serialize(href)}");
        foreach (var type in new[] { "mousePressed", "mouseReleased" }) await _browser.CallAsync("Input.dispatchMouseEvent", new { type, x = 100, y = 100, button = "left", clickCount = 1 }, page);
    }

    /// <summary>The connection to the browser; opened now if it is not there.</summary>
    private static async Task<RelaySession> ConnectedAsync()
    {
        if (_pdm.Browser is { } there) return there;
        var popup = await _browser.OpenAsync(ExtensionInfo.Origin + "popup.html"); // says hello to PDM
        return await Until(() => _pdm.Browser != null, 10) ? _pdm.Browser! : throw new Exception("the extension did not connect; PDM heard: " + _pdm.AllHeard + " " + popup);
    }

    private static async Task TestBrowserHandOver()
    {
        const int size = 20_000_000;
        var page = await _browser.OpenAsync("http://blocked.test/site/index.html");
        var path = $"/file/{size}/some%20name.zip";
        if (OperatingSystem.IsWindows()) // PDM encrypts what it keeps of cookies with Windows
        {
            await _browser.RunAsync(page, "document.cookie = 'session=abc; path=/'");
            path += "?mode=cookie";
        }
        await ClickAsync(page, path);
        var item = await _pdm.ItemAsync("http://blocked.test" + path);
        Assert(RelayHub.IsValidClient(item.BrowserId ?? ""), "which browser: " + item.BrowserId);
        Assert(await Until(() => item.Status is DownloadStatus.Completed or DownloadStatus.Error, 30) && item.Status == DownloadStatus.Completed, "completed: " + item.Status + " " + item.Error);
        Assert(item.ViaBrowser, "through the browser");
        Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
        Eq("some name.zip", Path.GetFileName(item.FullPath), "name");
        Note("this browser calls itself " + item.BrowserId![..item.BrowserId!.IndexOf('-')]);
        await NothingKeptAsync();
    }

    /// <summary>Runs a script in the extension, which stays awake until <paramref name="act"/> is done.</summary>
    private static async Task WithExtensionAsync(string change, string undo, Func<Task> act)
    {
        string? extension = null;
        for (var i = 0; i < 40 && (extension = await _browser.BackgroundAsync()) == null; i++) await Task.Delay(250);
        Assert(extension != null, "the extension's background script");
        await _browser.RunAsync(extension!, change);
        try { await act(); }
        finally
        {
            await _browser.RunAsync(extension!, undo);
            await _browser.DetachAsync(extension!);
        }
    }

    // The browser's download goes on although the extension has cancelled it, as when it has just finished.
    private const string CannotStop = "globalThis.realCancel = chrome.downloads.cancel; chrome.downloads.cancel = async () => {}; 1";
    private const string CanStop = "chrome.downloads.cancel = globalThis.realCancel; 1";
    // The extension gets PDM's yes, but the browser does not answer it: PDM hears nothing more.
    private const string FallsSilent = "globalThis.realStop = stopDownload; stopDownload = () => new Promise(() => {}); 1";
    private const string Speaks = "stopDownload = globalThis.realStop; 1";

    private static async Task TestBrowserConfirms()
    {
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        string Url(string name) => $"{_srv.BaseLocalhost}/file/3000000/{name}";
        async Task<bool?> HandOverAsync(string name)
        {
            _pdm.HandedOver.Clear();
            await ClickAsync(page, "/file/3000000/" + name);
            bool? how = null;
            Assert(await Until(() => _pdm.HandedOver.TryDequeue(out how), 20), name + ": not settled; PDM heard: " + _pdm.AllHeard);
            return how;
        }

        Eq((bool?)true, await HandOverAsync("confirmed.zip"), "the browser has let go");
        var item = await _pdm.ItemAsync(Url("confirmed.zip"));
        Assert(await Until(() => item.Status == DownloadStatus.Completed, 20), "completed: " + item.Status);
        await NothingKeptAsync();

        await WithExtensionAsync(CannotStop, CanStop, async () =>
        {
            Eq((bool?)false, await HandOverAsync("kept by the browser.zip".Replace(" ", "%20")), "the browser goes on");
            await KeptAsync("kept by the browser.zip", 3_000_000);
        });
        Assert(!_pdm.Ui(() => _pdm.Manager.Items.Any(i => i.Url.Contains("kept"))), "PDM has it, too");

        await WithExtensionAsync(FallsSilent, Speaks, async () =>
        {
            Eq(null, await HandOverAsync("silent.zip"), "nobody knows");
            await KeptAsync("silent.zip", 3_000_000); // the browser went on with it in the end: PDM must not have
        });
        var silent = await _pdm.ItemAsync(Url("silent.zip"));
        await Task.Delay(500);
        Eq(DownloadStatus.Paused, silent.Status, "stays in the list, not running");
        _pdm.Ui(() => { _pdm.Manager.Remove([silent], deleteFiles: false); return 0; }); // PDM keeps the browser connected for what has not begun
    }

    private static async Task TestBrowserOnlyWhenNeeded()
    {
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        await ClickAsync(page, "/file/5000000/refused.zip?mode=vpn");
        var refused = await _pdm.ItemAsync($"{_srv.BaseLocalhost}/file/5000000/refused.zip?mode=vpn");
        Assert(await Until(() => refused.Status is DownloadStatus.Completed or DownloadStatus.Error, 30) && refused.Status == DownloadStatus.Completed, "completed: " + refused.Status + " " + refused.Error);
        Assert(refused.ViaBrowser, "through the browser");
        Eq(TestServer.ExpectedSha(5_000_000), Sha(refused.FullPath), "sha256");

        await ClickAsync(page, "/file/5000000/open.zip");
        var open = await _pdm.ItemAsync($"{_srv.BaseLocalhost}/file/5000000/open.zip");
        Assert(await Until(() => open.Status is DownloadStatus.Completed or DownloadStatus.Error, 30) && open.Status == DownloadStatus.Completed, "completed: " + open.Status + " " + open.Error);
        Assert(!open.ViaBrowser, "PDM's own connection");
        await _pdm.Ui(() => { _pdm.Manager.LetBrowsersGo(TimeSpan.Zero); return Task.CompletedTask; });
        Assert(await Until(() => _pdm.Manager.Browsers.IsEmpty), "let go");
        var background = await _browser.BackgroundAsync() ?? throw new Exception("no background script");
        Eq(0, (await _browser.RunAsync(background, "chrome.alarms.getAll().then((a) => a.length)")).GetInt32(), "and does not try to come back");
        Eq(0, (await _browser.RunAsync(background, "chrome.declarativeNetRequest.getSessionRules().then((r) => r.length)")).GetInt32(), "no rules left");
        Eq(0, (await _browser.RunAsync(background, "chrome.downloads.search({}).then((d) => d.length)")).GetInt32(), "nothing in the browser's own list");
        await _browser.DetachAsync(background);
    }

    /// <summary>A request as the server got it, in a form that can be compared: header names in lower case, in one order,
    /// without what belongs to the connection and the two headers no extension can keep the browser from adding.</summary>
    private static string Comparable(string echo, string site)
    {
        var end = echo.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var lines = echo[..end].Split("\r\n");
        return lines[0].Replace(" " + site + "/", " /") + "\n" + string.Join("\n", lines.Skip(1).Select(l => l[..l.IndexOf(':')].ToLowerInvariant() + l[l.IndexOf(':')..])
            .Where(l => l.Split(':')[0] is not ("host" or "connection" or "proxy-connection") && l is not ("cache-control: no-cache" or "pragma: no-cache")).Order(StringComparer.Ordinal)) + "\n" + echo[end..];
    }

    private static async Task TestBrowserFetch(string site)
    {
        using var hold = _pdm.Ui(() => _pdm.Manager.HoldBrowser(_pdm.Client));
        var session = await ConnectedAsync();
        // The browser has cookies of its own for this site.
        var page = await _browser.OpenAsync(site + "/site/index.html");
        await _browser.RunAsync(page, "document.cookie = 'browser=secret; path=/'");
        var route = new RelayRoute(_pdm.Manager.Browsers, session.Client, always: true);
        using var http = new HttpClient(new RelayHandler(route, null)) { Timeout = Soon };
        using var own = HttpDownloader.CreateClient(null);

        HttpRequestMessage Request(string root, HttpMethod method, string path, params (string, string)[] headers)
        {
            var request = new HttpRequestMessage(method, root + path);
            request.Headers.TryAddWithoutValidation("User-Agent", "Some Browser/1.0 (x)");
            foreach (var (name, value) in headers) Assert(request.Headers.TryAddWithoutValidation(name, value), name);
            return request;
        }
        async Task Same(string what, HttpMethod method, string path, string? body, params (string, string)[] headers)
        {
            async Task<string> Ask(HttpClient client, string root)
            {
                using var request = Request(root, method, path, headers);
                if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using var response = await client.SendAsync(request);
                return await response.Content.ReadAsStringAsync();
            }
            Eq(Comparable(await Ask(own, _srv.Base), _srv.Base), Comparable(await Ask(http, site), site), what);
        }
        await Same("nothing special", HttpMethod.Get, "/echo?a=1&b=%2F%20x", null);
        await Same("a download", HttpMethod.Get, "/echo?q=2", null, ("Accept", "*/*"), ("Accept-Encoding", "identity"), ("Cookie", "sid=\"a b\"; t=1"), ("Referer", "https://page.example/?q=1"), ("Range", "bytes=0-99"), ("If-Range", "\"v1\""));
        await Same("yt-dlp", HttpMethod.Get, "/echo?q=3", null, ("Accept", "text/html,*/*;q=0.8"), ("Accept-Encoding", "gzip, deflate"), ("Accept-Language", "en-us,en;q=0.5"), ("Sec-Fetch-Mode", "navigate"), ("Origin", "https://page.example"), ("X-Youtube-Client-Name", "1"), ("Authorization", "Bearer x"));
        await Same("letters outside ASCII", HttpMethod.Get, "/echo?q=ş", null, ("Cookie", "şehir=Ağrı; b=é"), ("Referer", "https://page.example/ığdır"), ("X-Own", "ş"));
        await Same("POST", HttpMethod.Post, "/echo?q=4", "{\"ü\":1}", ("Origin", "https://page.example"));
        var rare = await session.SendAsync("GET", site + "/echo?x=a|b^c*d&y=%7C%5E||*^|", [new("Cookie", "k=v")], null, default);
        var asked = await new StreamReader(rare.Body).ReadToEndAsync();
        await rare.Body.DisposeAsync();
        Assert(asked.Contains("/echo?x=a|b^c*d&y=%7C%5E||*^| HTTP/1.1\r\n") && asked.Contains("\r\nCookie: k=v\r\n", StringComparison.OrdinalIgnoreCase), "characters with a meaning in rules: " + asked);
        await Same("a long address", HttpMethod.Get, "/echo?long=" + new string('x', 12_000), null, ("Cookie", "k=v"));

        using (var echo = await http.SendAsync(Request(site, HttpMethod.Get, "/echo?q=5")))
        {
            Eq(HttpStatusCode.OK, echo.StatusCode, "status");
            Assert(!(await echo.Content.ReadAsStringAsync()).Contains("browser=secret"), "the browser's cookies stay with it");
        }
        using (var gzip = await http.SendAsync(Request(site, HttpMethod.Get, "/gzip"))) Eq(new string('a', 100_000), await gzip.Content.ReadAsStringAsync(), "unpacked");
        using (var part = await http.SendAsync(Request(site, HttpMethod.Get, "/file/5000/a.bin", ("Range", "bytes=1000-1999"))))
            Assert(part.StatusCode == HttpStatusCode.PartialContent && part.Content.Headers.ContentRange?.ToString() == "bytes 1000-1999/5000" && part.Content.Headers.ContentLength == 1000 && (await part.Content.ReadAsByteArrayAsync()).Length == 1000, "part");
        using (var head = await http.SendAsync(Request(site, HttpMethod.Head, "/echo?q=6"))) Assert(head.StatusCode == HttpStatusCode.OK && head.Content.Headers.ContentLength > 0, "HEAD");
        using (var none = await http.SendAsync(Request(site, HttpMethod.Get, "/missing"))) Eq(HttpStatusCode.NotFound, none.StatusCode, "404");
        var jar = new CookieContainer();
        using (var withCookies = new HttpClient(new RelayHandler(route, jar)) { Timeout = Soon })
        using (var moved = await withCookies.SendAsync(Request(site, HttpMethod.Get, "/redirect?to=/echo%3Fq=7")))
        {
            var text = await moved.Content.ReadAsStringAsync();
            Assert(text.Contains("/echo?q=7 HTTP/1.1\r\n") && text.Contains("\r\nCookie: hop=1\r\n", StringComparison.OrdinalIgnoreCase), "followed by PDM, with the cookie of the redirect: " + text);
            Eq("a=1; b=2; hop=1", string.Join("; ", jar.GetAllCookies().Select(c => c.ToString()).Order()), "cookies of the answers");
        }
        var names = await session.SendAsync("GET", site + "/names", [], null, default);
        await names.Body.DisposeAsync();
        var header = string.Join("; ", names.Headers.Select(h => h.Key.ToLowerInvariant() + "=" + h.Value));
        Assert(header.Contains("şarkı üß.mp3") && header.Contains("x-latin=café"), "file names in other scripts: " + header);
        Eq("şarkı üß.mp3", (await HttpDownloader.ProbeAsync(new DownloadJob { Url = new Uri(site + "/names"), Route = route }, default)).FileName, "PDM reads the name");
        var error = "";
        try { using var dead = await http.SendAsync(Request("https://dead.test", HttpMethod.Get, "/x")); }
        catch (HttpRequestException ex) { error = ex.Message; }
        Eq("browser: net::ERR_TUNNEL_CONNECTION_FAILED", error, "a site that cannot be reached");

        // Several at once for the same address, with the same headers (parts of a file) and with others.
        var answers = await Task.WhenAll(Enumerable.Range(0, 24).Select(async i =>
        {
            using var response = await http.SendAsync(Request(site, HttpMethod.Get, "/echo?same", ("Cookie", "n=" + i % 3), ("X-Number", i.ToString())));
            var text = await response.Content.ReadAsStringAsync();
            return text.Contains($"\r\nCookie: n={i % 3}\r\n", StringComparison.OrdinalIgnoreCase) && text.Contains($"X-Number: {i}\r\n", StringComparison.OrdinalIgnoreCase);
        }));
        Assert(answers.All(a => a), "each with its own headers");
        var cookies = (await _browser.RunAsync(page, "document.cookie")).GetString();
        Eq("browser=secret", string.Join("; ", cookies!.Split("; ").Where(c => !c.StartsWith("session="))), "the browser did not keep cookies of PDM's requests");
    }

    private static async Task TestBrowserUpgrade()
    {
        using var hold = _pdm.Ui(() => _pdm.Manager.HoldBrowser(_pdm.Client));
        var session = await ConnectedAsync();
        // Browsers know that all names ending in ".dev" want https.
        var first = await session.SendAsync("GET", "http://pdm-test.dev/echo?q=1", [], null, default);
        await first.Body.DisposeAsync();
        Eq("307 https://pdm-test.dev/echo?q=1", first.Status + " " + first.Headers.FirstOrDefault(h => h.Key.Equals("Location", StringComparison.OrdinalIgnoreCase)).Value, "what PDM hears of it");
        using var http = new HttpClient(new RelayHandler(new RelayRoute(_pdm.Manager.Browsers, session.Client, always: true), null)) { Timeout = Soon };
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://pdm-test.dev/echo?q=2") { Headers = { { "X-Own", "1" } } };
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert(text.StartsWith("GET /echo?q=2 ") && text.Contains("X-Own: 1\r\n", StringComparison.OrdinalIgnoreCase), "answer: " + text);
        Eq("https://pdm-test.dev/echo?q=2", request.RequestUri!.AbsoluteUri, "where it came from");
    }

    private static async Task TestBrowserProxy()
    {
        using var hold = _pdm.Ui(() => _pdm.Manager.HoldBrowser(_pdm.Client));
        var session = await ConnectedAsync();
        using var proxy = new RelayProxy(new RelayRoute(_pdm.Manager.Browsers, session.Client, always: true));
        using var http = ProxyClient(proxy);
        await CheckRelayProxy(http);
        Assert(!proxy.BrowserGone && session.IsOpen, "still connected");
    }

    private static async Task TestBrowserRefused()
    {
        await _pdm.Ui(() => { _pdm.Manager.LetBrowsersGo(TimeSpan.Zero); return Task.CompletedTask; });
        Assert(await Until(() => _pdm.Manager.Browsers.IsEmpty), "nobody connected");
        using var hold = _pdm.Ui(() => _pdm.Manager.HoldBrowser(_pdm.Client));
        _pdm.Refuses = true;
        try
        {
            int Asked() => _pdm.Heard.Count(m => m is RelayMessage);
            var before = Asked();
            await _browser.OpenAsync(ExtensionInfo.Origin + "popup.html");
            Assert(await Until(() => Asked() == before + 1, 10), "asked: " + _pdm.AllHeard);
            var background = await _browser.BackgroundAsync() ?? throw new Exception("no background script");
            for (var i = 0; i < 10; i++, await Task.Delay(50)) Eq(0, (await _browser.RunAsync(background, "chrome.alarms.getAll().then((a) => a.length)")).GetInt32(), "does not try again");
            await _browser.DetachAsync(background);
            Eq(before + 1, Asked(), "asked once");
        }
        finally { _pdm.Refuses = false; }
        await ConnectedAsync(); // and when PDM wants it again, it comes
    }

    private static async Task TestBrowserIdle()
    {
        // Browsers put a script without anything to do to sleep after 30 seconds; here nobody may be attached to it as a debugger.
        using (_pdm.Ui(() => _pdm.Manager.HoldBrowser(_pdm.Client)))
        {
            var session = await ConnectedAsync();
            await Task.Delay(TimeSpan.FromSeconds(40));
            Assert(session.IsOpen && _pdm.Browser == session, "still connected after 40 seconds");
            var answer = await session.SendAsync("GET", "http://blocked.test/echo?idle", [], null, default);
            Assert((await TextOf(answer.Body)).Contains("/echo?idle "), "and works");
        }
        await _pdm.Ui(() => { _pdm.Manager.LetBrowsersGo(TimeSpan.Zero); return Task.CompletedTask; });
        Assert(await Until(() => _pdm.Manager.Browsers.IsEmpty), "let go");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!await _browser.IsAsleepAsync() && sw.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(500);
        Assert(await _browser.IsAsleepAsync(), "asleep");
        Note($"asleep {sw.Elapsed.TotalSeconds:F0} s after PDM's goodbye");
    }

    private static async Task TestBrowserFlow()
    {
        using var hold = _pdm.Ui(() => _pdm.Manager.HoldBrowser(_pdm.Client));
        var session = await ConnectedAsync();
        _srv.ResetCounters();
        var big = await session.SendAsync("GET", "http://blocked.test/file/4000000000/big.bin?mode=plain", [], null, default);
        var buffer = new byte[100_000];
        await big.Body.ReadExactlyAsync(buffer);
        long sent = 0;
        for (var i = 0; i < 20 && sent != _srv.BytesServed; i++, await Task.Delay(500)) sent = _srv.BytesServed;
        Assert(sent < 100_000_000 && _srv.BytesServed == sent, $"PDM reads nothing: the server has to wait (sent {sent}, then {_srv.BytesServed})");
        Note($"while PDM reads nothing the browser takes {sent / 1024.0 / 1024:F1} MB and then stops");
        await big.Body.DisposeAsync();
        Assert(await Until(() => session.OpenCalls == 0), "cancelled");
        await Task.Delay(300);
        var after = _srv.BytesServed;
        await Task.Delay(500);
        Eq(after, _srv.BytesServed, "the server sends no more");
    }

    private static async Task TestBrowserComesBack()
    {
        const int size = 30_000_000;
        using (_pdm.Ui(() => _pdm.Manager.HoldBrowser(_pdm.Client)))
        {
            await ConnectedAsync();
            var background = await _browser.BackgroundAsync() ?? throw new Exception("no background script");
            _bridge.Close(); // PDM is closed, without a goodbye
            try
            {
                Assert(await Until(() => _pdm.Browser == null), "gone");
                var alarms = "";
                for (var i = 0; i < 50 && alarms.Length == 0; i++, await Task.Delay(100)) alarms = (await _browser.RunAsync(background, "chrome.alarms.getAll().then((a) => a.map((x) => x.name + ' ' + Math.round((x.scheduledTime - Date.now()) / 1000)).join())")).GetString()!;
                Assert(alarms.StartsWith("relay:0 ") && int.Parse(alarms[8..]) is > 20 and <= 30, "asks again in 30 seconds: " + alarms);
                var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
                await ClickAsync(page, "/file/3000000/kept.zip");
                await KeptAsync("kept.zip", 3_000_000);
                // Not waiting for it: PDM is still closed when it asks for the first time, and back at the second.
                await _browser.RunAsync(background, "chrome.alarms.create('relay:0', { when: Date.now() })");
                for (var i = 0; i < 50 && !alarms.StartsWith("relay:1"); i++, await Task.Delay(100)) alarms = (await _browser.RunAsync(background, "chrome.alarms.getAll().then((a) => a.map((x) => x.name).join())")).GetString()!;
                Eq("relay:1", alarms, "still closed");
            }
            finally { _bridge.Open(); }
            await _browser.RunAsync(background, "chrome.alarms.create('relay:1', { when: Date.now() })");
            Assert(await Until(() => _pdm.Browser != null, 10), "back");
            Eq("", (await _browser.RunAsync(background, "chrome.alarms.getAll().then((a) => a.map((x) => x.name).join())")).GetString(), "no more tries");
            await _browser.DetachAsync(background);
        }
        // And in the middle of a download: the extension is reloaded, the download goes on.
        var item = _pdm.Ui(() => _pdm.Manager.Add(new AddRequest { Url = $"http://blocked.test/file/{size}/on.bin?mode=slow", BrowserId = _pdm.Client }));
        await ConnectedAsync();
        Assert(await Until(() => item.DownloadedBytes > size / 5, 20), "started: " + item.Status + " " + item.Error);
        var old = await _browser.BackgroundAsync() ?? throw new Exception("no background script");
        try { await _browser.RunAsync(old, "setTimeout(() => chrome.runtime.reload(), 0)"); } catch (Exception ex) when (ex is not TimeoutException) { }
        Assert(await Until(() => item.Status is DownloadStatus.Completed or DownloadStatus.Error, 40) && item.Status == DownloadStatus.Completed, "completed: " + item.Status + " " + item.Error);
        Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
    }

    /// <summary>PDM was updated: newer files are in the extension's folder, and PDM's answers say so. In a browser of its own.</summary>
    private static async Task TestBrowserNewExtension(string exe, string usedProfile)
    {
        static void Copy(string from, string to)
        {
            foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
        var folder = Path.Combine(_work, "browser", "new extension");
        var extension = Path.Combine(folder, "extension");
        void PutVersion(string version)
        {
            Copy(Path.Combine(RepoRoot()!, "extension", "opera"), extension);
            var manifest = Path.Combine(extension, "manifest.json");
            File.WriteAllText(manifest, Regex.Replace(File.ReadAllText(manifest), "(\"version\": *)\"[^\"]*\"", $"$1\"{version}\""));
        }
        PutVersion("0.0.1");
        var (profile, _) = NewProfile(folder);
        Copy(Path.Combine(usedProfile, "NativeMessagingHosts"), Path.Combine(profile, "NativeMessagingHosts"));
        var other = _browser;
        using var browser = _browser = await RealBrowser.StartAsync(exe, profile, extension, _srv.Base);
        try
        {
            var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
            await _browser.RunAsync(page, "document.body.innerHTML = '<video style=\"position:fixed;left:50px;top:100px;width:400px;height:300px\"></video>'");
            await PressVideoButtonAsync(page, "#before");

            PutVersion("0.0.2");
            BridgeProtocol.ExtensionVersion = "0.0.2";
            await OpenPopupAsync();
            await ExtensionSaysAsync("0.0.2", "chrome.runtime.getManifest().version");
            await PressVideoButtonAsync(page, "#after");
            Eq(1, (await _browser.RunAsync(page, "document.querySelectorAll('pdm-video-button').length")).GetInt32(), "buttons in the page");

            // The browser uses another folder than PDM: loading the files again does not help, so it is tried only once.
            BridgeProtocol.ExtensionVersion = "0.0.3";
            const string state = "chrome.storage.local.get('reloadTried').then((s) => [chrome.runtime.getManifest().version, s.reloadTried, typeof first].join(' '))";
            await ExtensionSaysAsync("1", "globalThis.first = 1");
            await OpenPopupAsync();
            await ExtensionSaysAsync("0.0.2 0.0.3 undefined", state);
            await ExtensionSaysAsync("1", "globalThis.first = 1");
            await OpenPopupAsync();
            await Task.Delay(4000);
            await ExtensionSaysAsync("0.0.2 0.0.3 number", state);
        }
        finally
        {
            BridgeProtocol.ExtensionVersion = null;
            _browser = other;
        }
    }

    /// <summary>Moves the mouse over the page's video and presses the button that PDM's extension shows there.</summary>
    private static async Task PressVideoButtonAsync(string page, string place)
    {
        Task Mouse(string type, int x, int y, string button = "none") => _browser.CallAsync("Input.dispatchMouseEvent", new { type, x, y, button, clickCount = button == "none" ? 0 : 1 }, page);
        bool Heard() => _pdm.Heard.OfType<VideoMessage>().Any(v => v.PageUrl.EndsWith(place));
        await _browser.CallAsync("Page.bringToFront", null, page);
        await _browser.RunAsync(page, $"location.hash = '{place}'");
        for (var i = 0; i < 50 && !Heard(); i++, await Task.Delay(200))
        {
            await Mouse("mouseMoved", 200 + i, 200);
            await Task.Delay(100);
            await Mouse("mouseMoved", 390, 90);
            await Mouse("mousePressed", 390, 90, "left");
            await Mouse("mouseReleased", 390, 90, "left");
        }
        Assert(Heard(), $"PDM hears of the button ({place}); until now: {_pdm.AllHeard}");
    }

    private static async Task TestBrowserSpeed()
    {
        using var hold = _pdm.Ui(() => _pdm.Manager.HoldBrowser(_pdm.Client));
        await ConnectedAsync();
        const long size = 512L * 1024 * 1024;
        var cpu = await _browser.CpuSecondsAsync();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (o, path, _) = await Download("", 4, new DownloadJob { Url = new Uri($"http://blocked.test/file/{size}?mode=plain"), Route = new RelayRoute(_pdm.Manager.Browsers, _pdm.Client, always: true) });
        sw.Stop();
        cpu = await _browser.CpuSecondsAsync() - cpu;
        Assert(o.Completed && new FileInfo(path).Length == size, "completed: " + o);
        Note($"one large file: {size / 1024 / 1024 / sw.Elapsed.TotalSeconds:F0} MB/s; the browser used {cpu:F1} s of CPU time for {size / 1024 / 1024} MB");
        File.Delete(path);

        using var http = new HttpClient(new RelayHandler(new RelayRoute(_pdm.Manager.Browsers, _pdm.Client, always: true), null)) { Timeout = Soon };
        sw.Restart();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async worker =>
        {
            for (var i = 0; i < 50; i++) Eq(100_000, (await http.GetByteArrayAsync($"http://blocked.test/file/100000/{worker}-{i}.ts")).Length, "size");
        }));
        Note($"many small ones: {200 / sw.Elapsed.TotalSeconds:F0} pieces of 100 KB per second");
    }
}
