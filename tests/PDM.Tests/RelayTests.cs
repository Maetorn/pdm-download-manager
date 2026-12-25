using System.Net;
using System.Net.Http;
using System.Text;
using PDM.Core;
using PDM.Core.Engine;
using PDM.Core.Ipc;
using PDM.Core.Models;
using PDM.Core.Relay;
using PDM.Core.Video;

namespace PDM.Tests;

/// <summary>Downloads through the browser, with a stand-in for the browser (<see cref="FakeBrowser"/>).</summary>
internal static partial class Program
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    /// <summary>Runs a test without the system's proxy (which would answer for names that do not exist) and with short waits.</summary>
    private static Func<Task> Relayed(Func<Task> test) => async () =>
    {
        var (patience, shortPatience, probeLimit) = (RelayRoute.Patience, RelayRoute.ShortPatience, HttpDownloader.ProbeLimit);
        NetConfig.Configure(new AppSettings { ProxyMode = ProxyMode.None });
        (RelayRoute.Patience, RelayRoute.ShortPatience) = (TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(300));
        try { await test(); }
        finally
        {
            NetConfig.Configure(new AppSettings());
            (RelayRoute.Patience, RelayRoute.ShortPatience, HttpDownloader.ProbeLimit) = (patience, shortPatience, probeLimit);
        }
    };

    private static async Task<string> TextOf(Stream body)
    {
        using var reader = new StreamReader(body);
        return await reader.ReadToEndAsync();
    }

    private static async Task<bool> Until(Func<bool> condition, double seconds = 5)
    {
        for (var end = Environment.TickCount64 + seconds * 1000; Environment.TickCount64 < end; await Task.Delay(20)) if (condition()) return true;
        return condition();
    }

    private static async Task TestRelaySession()
    {
        var hub = new RelayHub();
        using var browser = FakeBrowser.Connect(hub, _srv);
        var session = await hub.WaitAsync(FakeBrowser.Opera, Soon, default) ?? throw new Exception("not connected");

        // A request goes out as PDM gives it, the answer comes back as the server gave it.
        var body = Encoding.UTF8.GetBytes("{\"ü\":1}");
        var echo = await session.SendAsync("POST", "http://blocked.test/echo?a=1&b=%2F%20x", [new("Cookie", "sid=\"a b\"; t=1"), new("Referer", "https://page.example/?q=1"), new("Range", "bytes=0-99"), new("Content-Type", "application/json")], body, default);
        Eq(200, echo.Status, "status");
        Eq("a=1,b=2", string.Join(",", echo.Headers.Where(h => h.Key == "Set-Cookie").Select(h => h.Value)), "each cookie of the answer by itself");
        var text = await TextOf(echo.Body);
        foreach (var part in new[] { "POST /echo?a=1&b=%2F%20x HTTP/1.1", "Host: blocked.test\r\n", "Cookie: sid=\"a b\"; t=1\r\n", "Referer: https://page.example/?q=1\r\n", "Range: bytes=0-99\r\n", "Content-Type: application/json\r\n", "\r\n\r\n{\"ü\":1}" })
            Assert(text.Contains(part), $"'{part}' in:\n{text}");
        var redirect = await session.SendAsync("GET", "http://blocked.test/redirect?to=/echo", [], null, default);
        Assert(redirect.Status == 302 && redirect.Headers.Any(h => h is { Key: "Location", Value: "/echo" }), "a redirect comes back as such");
        await redirect.Body.DisposeAsync();
        Assert(await Until(() => session.OpenCalls == 0), "nothing left open");
        await Task.Delay(100);
        var cancelled = browser.Cancelled; // the redirect's empty content may have been given up before its end arrived

        // Slow reader: the browser stops when the window is full, so nothing piles up in PDM.
        var before = browser.Sent;
        var big = await session.SendAsync("GET", "http://blocked.test/file/6000000?mode=plain", [], null, default);
        var some = new byte[1000];
        await big.Body.ReadExactlyAsync(some);
        await Task.Delay(400);
        var waiting = browser.Sent - before;
        Assert(waiting is >= RelaySession.Window and <= RelaySession.Window + 200 * 1024, $"{waiting / 1024} KB on their way");
        using (var all = new MemoryStream())
        {
            await big.Body.CopyToAsync(all);
            Eq(6000000 - some.Length, (int)all.Length, "the rest");
        }
        await big.Body.DisposeAsync();
        Eq(cancelled, browser.Cancelled, "complete answers need no cancel");

        // Given up half-way: the browser stops.
        var left = await session.SendAsync("GET", "http://blocked.test/file/90000000?mode=slow", [], null, default);
        await left.Body.ReadExactlyAsync(some);
        await left.Body.DisposeAsync();
        Assert(await Until(() => browser.Cancelled == cancelled + 1), "cancelled in the browser");
        using (var stop = new CancellationTokenSource(200))
            Assert(await Assert2Throws<OperationCanceledException>(() => session.SendAsync("GET", "http://blocked.test/file/1000?mode=hang", [], null, stop.Token)), "a cancel while waiting for the answer");
        Assert(await Until(() => browser.Cancelled == cancelled + 2 && session.OpenCalls == 0), "and that one, too");

        Assert((await Throws<HttpRequestException>(() => session.SendAsync("GET", "http://dead.test/x", [], null, default))).Message.Contains("ERR_CONNECTION_RESET"), "the browser's error");
        await Throws<HttpRequestException>(() => session.SendAsync("POST", "http://blocked.test/echo", [], new byte[RelaySession.MaxBody + 1], default));
        Assert(session.IsOpen, "a request that is too large does not end the connection");

        // The browser is closed while it fetches.
        var cut = await session.SendAsync("GET", "http://blocked.test/file/90000000?mode=slow", [], null, default);
        browser.Dispose();
        await Throws<IOException>(() => cut.Body.CopyToAsync(Stream.Null));
        await Throws<BrowserGoneException>(() => session.SendAsync("GET", "http://blocked.test/echo", [], null, default));
        Assert(await Until(() => hub.Find(null) == null), "not in the list any more");
    }

    private static async Task TestRelayGarbage()
    {
        var hub = new RelayHub();
        foreach (var (what, bytes, size) in new (string, string, int?)[]
        {
            ("no JSON", "hello", null), ("not an object", "[1]", null), ("a number as text", "{\"t\":\"head\",\"id\":\"x\"}", null), ("no base64", "{\"t\":\"data\",\"id\":1,\"d\":\"###\"}", null),
            ("too deep", "{\"x\":" + new string('[', 50) + new string(']', 50) + "}", null), ("a frame of 2 GB", "{}", int.MaxValue),
        })
        {
            using var browser = FakeBrowser.Connect(hub, _srv);
            Assert(await hub.WaitAsync(FakeBrowser.Opera, Soon, default) != null, "connected");
            await browser.SendRawAsync(Encoding.UTF8.GetBytes(bytes), size);
            await browser.Served.WaitAsync(Soon);
            Assert(hub.Find(null) == null, what + ": the connection is closed");
        }

        using var greedy = FakeBrowser.Connect(hub, _srv, ignoreWindow: true);
        var session = (await hub.WaitAsync(FakeBrowser.Opera, Soon, default))!;
        await greedy.SendRawAsync("{\"t\":\"data\",\"id\":77,\"d\":\"AAAA\"}"u8.ToArray()); // nobody asked for this
        var answer = await session.SendAsync("GET", "http://blocked.test/file/50000000?mode=plain", [], null, default);
        await Task.Delay(500);
        Assert((await Throws<IOException>(() => answer.Body.CopyToAsync(Stream.Null))).Message.Contains("too much data"), "a browser that ignores the window cannot fill the memory");
        Assert(session.IsOpen, "the others go on");
    }

    private static async Task TestRelayHub()
    {
        Assert(RelayHub.IsValidClient("opera-0123456789abcdef") && RelayHub.IsValidClient("browser-3f2b0c9e-aaaa-4bbb-8ccc-000000000000"), "good ids");
        Assert(!new[] { null, "", "opera", "opera-1", "-0123456789abcdef", "opera_0123456789abcdef", "opera-<script>0123", "0123456789abcdef", "opera-" + new string('a', 80) }.Any(RelayHub.IsValidClient), "bad ids");
        Eq("Opera", RelayHub.NameOf(FakeBrowser.Opera), "name");
        Eq(null, RelayHub.NameOf("browser-0123456789abcdef"), "a browser without a known name");

        var hub = new RelayHub();
        var connected = new System.Collections.Concurrent.ConcurrentQueue<string>();
        hub.Connected += connected.Enqueue;
        const string chrome = "chrome-0123456789abcdef";
        using var other = FakeBrowser.Connect(hub, _srv, chrome);
        Assert(await Until(() => hub.Find(chrome) != null), "Chrome is there");
        Eq(chrome, hub.Find(null)?.Client, "a job from no browser takes any");
        Eq(null, await hub.WaitAsync(FakeBrowser.Opera, TimeSpan.FromMilliseconds(300), default), "Chrome is no replacement for Opera and its VPN");

        var wait = hub.WaitAsync(FakeBrowser.Opera, Soon, default);
        using var opera = FakeBrowser.Connect(hub, _srv);
        Eq(FakeBrowser.Opera, (await wait)?.Client, "whoever waits is told");
        Eq(chrome + "," + FakeBrowser.Opera, string.Join(",", connected), "connections");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Eq(FakeBrowser.Opera, (await hub.WaitAsync(OldOpera, TimeSpan.FromMilliseconds(300), default))?.Client, "the same browser under a new id (extension installed again)");
        Assert(sw.ElapsedMilliseconds >= 250, "but only after waiting for the real one");

        // The extension connects again before PDM has noticed that the old connection is dead.
        using var again = FakeBrowser.Connect(hub, _srv);
        await opera.Served.WaitAsync(Soon);
        Assert(hub.Find(FakeBrowser.Opera) != null, "the new one is used");

        // Browsers that are not needed any more are let go.
        hub.CloseIdle(_ => false, TimeSpan.FromMinutes(5));
        Assert(hub.Find(chrome) != null, "not idle for long enough");
        hub.CloseIdle(c => c != chrome, TimeSpan.Zero);
        Assert(hub.Find(chrome) == null, "no new requests from now on");
        await other.Served.WaitAsync(Soon);
        Assert(await Until(() => other.SaidGoodbye), "told so, and not just cut off");
        Assert(hub.Find(FakeBrowser.Opera) != null && !again.SaidGoodbye, "the needed one stays");
    }

    /// <summary>What the extension says about itself, and what PDM answers.</summary>
    private static void TestRelayBridge()
    {
        BridgeMessage Parse(string message, string origin = ExtensionInfo.Origin) => BridgeProtocol.Parse(Wrap(origin, message), Allowed);
        const string client = "\"client\":\"" + FakeBrowser.Opera + "\"";
        Eq(FakeBrowser.Opera, ((PingMessage)Parse("{\"type\":\"ping\"," + client + "}")).Client, "ping");
        Eq(null, ((PingMessage)Parse("{\"type\":\"ping\"}")).Client, "ping from an extension that cannot fetch (Firefox, older versions)");
        Eq(null, ((PingMessage)Parse("{\"type\":\"ping\",\"client\":\"<opera>-0123456789\"}")).Client, "a bad id is none");
        Eq(FakeBrowser.Opera, ((RelayMessage)Parse("{\"type\":\"relay\"," + client + "}")).Client, "connection for fetching");
        foreach (var bad in new[] { "{\"type\":\"relay\"}", "{\"type\":\"relay\",\"client\":7}", "{\"type\":\"relay\",\"client\":\"opera\"}" })
            Eq("client", Throws<BridgeException>(() => Task.FromResult(Parse(bad))).Result.Code, bad);
        Eq("origin", Throws<BridgeException>(() => Task.FromResult(Parse("{\"type\":\"relay\"," + client + "}", "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/"))).Result.Code, "another extension cannot offer itself");
        var download = (DownloadMessage)Parse("{\"type\":\"download\"," + client + ",\"items\":[{\"url\":\"https://a.example/1.zip\"},{\"url\":\"https://a.example/2.zip\"}]}");
        Assert(download.Items.All(i => i.BrowserId == FakeBrowser.Opera && !i.ViaBrowser), "each link knows its browser");
        Eq(FakeBrowser.Opera, ((VideoMessage)Parse("{\"type\":\"video\"," + client + ",\"pageUrl\":\"https://a.example/watch\"}")).BrowserId, "a video, too");
        Assert(!Encoding.UTF8.GetString(BridgeProtocol.Ok(1)).Contains("relay"), "most answers do not ask for the browser");
        Assert(Encoding.UTF8.GetString(BridgeProtocol.Ok(1, relay: true)).Contains("\"relay\":true"), "asks it to connect");
    }

    private const string OldOpera = "opera-ffffffffffffffff";

    /// <summary>The download list and its browser: when PDM asks for it, waits for it, goes on with it, lets it go.</summary>
    private static async Task TestRelayManager()
    {
        var settings = new AppSettings { DownloadFolder = Path.Combine(_work, "relay-list"), MaxConcurrentDownloads = 3, ProxyMode = ProxyMode.None };
        settings.Normalize();
        var context = new TestContext();
        using var mgr = new DownloadManager(settings, context);
        mgr.EngineOptionsOverride = () => new EngineOptions { Connections = 4, RetryDelayScale = 0.05 };
        T Ui<T>(Func<T> act)
        {
            var done = new TaskCompletionSource<T>();
            context.Post(_ => { try { done.SetResult(act()); } catch (Exception ex) { done.SetException(ex); } }, null);
            return done.Task.WaitAsync(Soon).GetAwaiter().GetResult();
        }
        DownloadItem Add(string url, string? browser = FakeBrowser.Opera, bool start = true) => Ui(() => mgr.Add(new AddRequest { Url = url, BrowserId = browser, StartNow = start }));
        bool Wants(string browser = FakeBrowser.Opera) => Ui(() => mgr.WantsBrowser(browser));
        Task<bool> Reaches(DownloadItem item, DownloadStatus status) => Until(() => item.Status == status, 30);
        void Remove(DownloadItem item) => Ui(() => { mgr.Remove(item, deleteFile: true); return 0; });
        void LetGo() => Ui(() => { mgr.LetBrowsersGo(TimeSpan.Zero); return 0; });

        // Nothing to do: no browser is asked for.
        Assert(!Wants() && !Ui(() => mgr.WantsBrowser(null)), "nothing to do");
        // PDM gets the file itself: the browser is wanted until that is clear, and no longer.
        var (easy, asked, chromeAsked) = Ui(() =>
        {
            var item = mgr.Add(new AddRequest { Url = $"{_srv.Base}/file/{16L * 1024 * 1024}?mode=slow", BrowserId = FakeBrowser.Opera });
            return (item, mgr.WantsBrowser(FakeBrowser.Opera), mgr.WantsBrowser("chrome-0123456789abcdef"));
        });
        Assert(asked, "nobody knows yet whether PDM gets it");
        Assert(!chromeAsked, "but Chrome has nothing to do with it");
        Assert(await Until(() => easy.DownloadedBytes > 0 && !Wants()), "PDM's own connection does");
        Assert(await Reaches(easy, DownloadStatus.Completed) && !easy.ViaBrowser, "done without the browser");

        // Only the browser gets there: PDM asks for it with its answer to the hand-over, and it connects.
        const long size = 16L * 1024 * 1024;
        var blocked = Add($"http://blocked.test/file/{size}?mode=slow");
        Assert(Wants(), "asked for");
        using var opera = FakeBrowser.Connect(mgr.Browsers, _srv);
        Assert(await Until(() => blocked.ViaBrowser && blocked.DownloadedBytes > size / 4, 20), "through the browser: " + blocked.Status + " " + blocked.Error);
        Assert(!Wants(), "it is there already");
        LetGo();
        Assert(!opera.SaidGoodbye, "stays while it is needed");

        // Closed in the middle: the list says so, and the download goes on by itself when it is back.
        opera.Dispose();
        Assert(await Until(() => blocked.StatusDetail == "browser"), "waits for it");
        Assert(await Reaches(blocked, DownloadStatus.Error) && blocked.Error == "browser" && blocked.RetryAt == null, "gives its place to others after a while: " + blocked.Error);
        Assert(Wants(), "still asked for");
        using (var chrome = FakeBrowser.Connect(mgr.Browsers, _srv, "chrome-0123456789abcdef"))
        {
            await Task.Delay(200);
            Eq(DownloadStatus.Error, blocked.Status, "Chrome has another way into the internet");
        }
        var before = blocked.DownloadedBytes;
        using var back = FakeBrowser.Connect(mgr.Browsers, _srv);
        Assert(await Reaches(blocked, DownloadStatus.Completed), "went on: " + blocked.Status + " " + blocked.Error);
        Assert(before > 0 && _srv.BytesServed > 0, "with what it had");
        Eq(TestServer.ExpectedSha(size), Sha(blocked.FullPath), "sha256");
        LetGo();
        Assert(await Until(() => back.SaidGoodbye), "let go when nothing needs it");
        Assert(await Until(() => mgr.Browsers.IsEmpty), "gone");

        // Paused by the user: the browser's return does not start it.
        var paused = Add("http://blocked.test/file/90000000?mode=slow", start: false);
        Assert(Wants(), "\"download later\" from a browser: it has to be there when its turn comes");
        Ui(() => { mgr.Resume(paused); return 0; });
        Assert(await Until(() => paused is { Status: DownloadStatus.Error, Error: "network" }, 20), "without a browser it is an ordinary network error: " + paused.Status + " " + paused.Error);
        Ui(() => { mgr.Pause(paused); return 0; });
        paused.ViaBrowser = true;
        Ui(() => { mgr.Resume(paused); return 0; });
        Assert(await Until(() => paused is { Status: DownloadStatus.Error, Error: "browser" }, 20), "waits for its browser: " + paused.Status + " " + paused.Error);
        Ui(() => { mgr.Pause(paused); return 0; });
        using (var third = FakeBrowser.Connect(mgr.Browsers, _srv))
        {
            await Task.Delay(300);
            Eq(DownloadStatus.Paused, paused.Status, "stays paused");
            LetGo();
            Assert(!third.SaidGoodbye, "the browser stays for when it goes on");
            Remove(paused);
            LetGo();
            Assert(await Until(() => third.SaidGoodbye), "removed: nothing left to do");
        }

        // The extension was removed and installed again: it has a new id.
        var old = Add("http://blocked.test/file/300000", OldOpera, start: false);
        Assert(Wants(), "the new one works for the old one's downloads");
        Assert(!Wants("edge-0123456789abcdef"), "Edge does not");
        Ui(() => { old.ViaBrowser = true; mgr.Resume(old); return 0; });
        using (var fresh = FakeBrowser.Connect(mgr.Browsers, _srv))
        {
            Assert(await Reaches(old, DownloadStatus.Completed), "done by the new one: " + old.Status + " " + old.Error);
            Eq(FakeBrowser.Opera, old.BrowserId, "and remembered");
        }

        // A window holds the browser while it is open.
        var (first, second) = Ui(() => (mgr.HoldBrowser(FakeBrowser.Opera), mgr.HoldBrowser(FakeBrowser.Opera)));
        Ui(() => { first.Dispose(); first.Dispose(); return 0; });
        Assert(Wants(), "one window is still open");
        Ui(() => { second.Dispose(); return 0; });
        Assert(!Wants(), "both closed");
        // So does a look-up that waits for any browser, until it ends.
        using (var stop = new CancellationTokenSource())
        {
            var way = Ui(() => mgr.RouteFor(null, browserOnly: true))!;
            var lookup = HttpDownloader.ProbeAsync(new DownloadJob { Url = new Uri($"{_srv.Base}/file/5000"), Route = way }, stop.Token);
            Assert(await Until(() => way.IsWaiting) && Wants() && Wants("edge-0123456789abcdef"), "a window waits for a browser");
            stop.Cancel();
            try { await lookup.WaitAsync(Soon); } catch (OperationCanceledException) { }
            Assert(!Wants(), "no longer");
        }

        // The setting.
        var waiting = Add("http://blocked.test/file/300000", start: false);
        settings.BrowserRoute = BrowserRoute.Never;
        Assert(!Wants(), "never");
        Ui(() => { mgr.Resume(waiting); return 0; });
        Assert(await Until(() => waiting.Status == DownloadStatus.Error, 20) && waiting.Error == "network", "PDM's own connection only: " + waiting.Error);
        Remove(waiting);
        settings.BrowserRoute = BrowserRoute.Always;
        Assert(Wants() && Wants("edge-0123456789abcdef"), "always: every browser is to be there, for whatever comes");
        using var last = FakeBrowser.Connect(mgr.Browsers, _srv);
        Assert(await Until(() => !mgr.Browsers.IsEmpty), "connected");
        LetGo();
        Assert(!last.SaidGoodbye, "and to stay");
        var typed = Add($"{_srv.Base}/file/300000", browser: null);
        Assert(await Reaches(typed, DownloadStatus.Completed) && last.Requests.Count > 0, "through the browser although PDM could: " + typed.Error);
        Eq(FakeBrowser.Opera, typed.BrowserId, "remembers which one");
    }

    /// <summary>"Download through the browser" in the list's menu, and the setting, while downloads are in every state.</summary>
    private static async Task TestRelayChoice()
    {
        var settings = new AppSettings { DownloadFolder = Path.Combine(_work, "relay-choice"), MaxConcurrentDownloads = 5, ProxyMode = ProxyMode.None };
        settings.Normalize();
        var context = new TestContext();
        using var mgr = new DownloadManager(settings, context);
        mgr.EngineOptionsOverride = () => new EngineOptions { Connections = 4, RetryDelayScale = 0.05 };
        void Ui(Action act)
        {
            var done = new TaskCompletionSource();
            context.Post(_ => { try { act(); done.SetResult(); } catch (Exception ex) { done.SetException(ex); } }, null);
            done.Task.WaitAsync(Soon).GetAwaiter().GetResult();
        }
        DownloadItem Add(string path)
        {
            DownloadItem? item = null;
            Ui(() => item = mgr.Add(new AddRequest { Url = _srv.Base + path }));
            return item!;
        }
        Task<bool> Reaches(DownloadItem item, DownloadStatus status) => Until(() => item.Status == status, 30);
        using var opera = FakeBrowser.Connect(mgr.Browsers, _srv);

        // Running, PDM gets it itself: goes on through the browser, and back, with what is there.
        const long size = 48L * 1024 * 1024;
        var item = Add($"/file/{size}?mode=slow");
        Assert(await Until(() => item.DownloadedBytes > size / 8), "PDM's own connection: " + item.Status + " " + item.Error);
        Eq(0, opera.Requests.Count, "no need for the browser");
        Ui(() => mgr.SetBrowserOnly(item, true));
        Assert(await Until(() => opera.Requests.Count > 0 && item is { ViaBrowser: true, ActiveConnections: > 0 }), "through the browser");
        Assert(item.DownloadedBytes > size / 8, "with what was there");
        Assert(item is { ByBrowser: true, BrowserId: FakeBrowser.Opera }, "the list can say so, and which browser it is");
        Assert(await Until(() => item.DownloadedBytes > size / 3, 20), "goes on");
        // Chosen again: nothing to change, nothing starts again.
        var disturbed = false;
        void Watch(object? _, System.ComponentModel.PropertyChangedEventArgs e) => disturbed |= e.PropertyName is nameof(DownloadItem.Status) or nameof(DownloadItem.ByBrowser);
        item.PropertyChanged += Watch;
        Ui(() => mgr.SetBrowserOnly(item, true));
        await Task.Delay(250);
        item.PropertyChanged -= Watch;
        Assert(!disturbed && item is { Status: DownloadStatus.Downloading, ByBrowser: true }, "goes on undisturbed: " + item.Status);
        Ui(() => mgr.SetBrowserOnly(item, false));
        Assert(await Until(() => item is { ViaBrowser: false, ByBrowser: false, ActiveConnections: > 0 }), "PDM's own connection again");
        var asked = opera.Requests.Count;
        Assert(await Reaches(item, DownloadStatus.Completed), "completed: " + item.Error);
        Assert(opera.Requests.Count <= asked + 1 && !item.ViaBrowser, "the browser had nothing more to do");
        Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
        Assert(_srv.BytesServed < size * 1.4, $"without starting over ({_srv.BytesServed / 1048576} MB sent)");

        // Paused in the moment between the two ways: stays paused, and remembers the choice.
        item = Add($"/file/{size}?mode=slow,name");
        Assert(await Until(() => item.DownloadedBytes > 0), "runs");
        Ui(() => { mgr.SetBrowserOnly(item, true); mgr.Pause(item); });
        Assert(await Reaches(item, DownloadStatus.Paused) && item is { BrowserOnly: true, ViaBrowser: true }, "the user's last word counts");
        await Task.Delay(200);
        Eq(DownloadStatus.Paused, item.Status, "still paused");
        Ui(() => { mgr.SetBrowserOnly(item, false); mgr.Remove(item, deleteFile: true); });

        // Finished, but what came was not right: the choice alone starts nothing, "Restart" then follows it.
        item = Add("/file/70000?mode=vpnpage");
        Assert(await Reaches(item, DownloadStatus.Completed) && item.TotalBytes == 9, "a web page, and nothing says that it is wrong");
        Ui(() => mgr.SetBrowserOnly(item, true));
        await Task.Delay(200);
        Eq(DownloadStatus.Completed, item.Status, "a finished file stays as it is");
        Ui(() => mgr.Restart(item));
        Assert(await Until(() => item is { Status: DownloadStatus.Completed, TotalBytes: 70000 }, 20), "the file: " + item.Status + " " + item.Error);
        Assert(!item.ByBrowser, "the browser has done its part");

        // Chosen in the window for a new download.
        opera.Requests.Clear();
        Ui(() => item = mgr.Add(new AddRequest { Url = _srv.Base + "/file/70004", BrowserOnly = true }));
        Assert(await Reaches(item, DownloadStatus.Completed) && opera.Requests.Count > 0 && item is { BrowserOnly: true, ViaBrowser: true }, "through the browser although PDM could: " + item.Error);

        // Failed: tries again at once. Refused for the browser, too: says so.
        item = Add("/file/1000?mode=forbidden");
        Assert(await Reaches(item, DownloadStatus.Error), "refused");
        opera.Requests.Clear();
        Ui(() => mgr.SetBrowserOnly(item, true));
        Assert(await Until(() => opera.Requests.Count > 0 && item.Status == DownloadStatus.Error) && item.Error == "http:403", "refused there, too: " + item.Error);

        // The browser is closed: this one waits for it, whether PDM could get it or not …
        opera.Dispose();
        Assert(await Until(() => mgr.Browsers.IsEmpty), "closed");
        var before = Add("/file/70001?mode=slow");
        Assert(await Reaches(before, DownloadStatus.Completed), "others do not need it");
        Ui(() => { mgr.SetBrowserOnly(before, true); mgr.Restart(before); });
        Assert(await Until(() => before.StatusDetail == "browser"), "waits: " + before.Status);
        // … until the user takes the choice back.
        Ui(() => mgr.SetBrowserOnly(before, false));
        Assert(await Reaches(before, DownloadStatus.Completed), "without it again: " + before.Error);

        // The setting is changed while downloads wait for the browser, and after they have given up.
        settings.BrowserRoute = BrowserRoute.Always;
        Ui(() => mgr.ApplySettings(settings));
        var tired = Add("/file/70002");
        Assert(await Reaches(tired, DownloadStatus.Error) && tired.Error == "browser", "waited in vain: " + tired.Error);
        var waits = Add("/file/70003");
        Assert(await Until(() => waits.StatusDetail == "browser"), "waits");
        settings.BrowserRoute = BrowserRoute.Never;
        Ui(() => mgr.ApplySettings(settings));
        Assert(await Reaches(waits, DownloadStatus.Completed) && await Reaches(tired, DownloadStatus.Completed), "both without the browser: " + waits.Error + " " + tired.Error);
    }

    /// <summary>What the windows for a new link and for the site grabber do.</summary>
    private static async Task TestRelayWindows()
    {
        // The time for a link check starts when the browser is there; the window learns that it is waited for.
        var hub = new RelayHub();
        var notes = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        var route = new RelayRoute(hub, null, always: true) { WaitingChanged = notes.Enqueue };
        var (patience, limit) = (RelayRoute.Patience, HttpDownloader.ProbeLimit);
        (RelayRoute.Patience, HttpDownloader.ProbeLimit) = (Soon, TimeSpan.FromSeconds(1.5));
        var check = HttpDownloader.ProbeAsync(new DownloadJob { Url = new Uri($"{_srv.Base}/file/5000"), Route = route }, default);
        Assert(await Until(() => notes.Count == 1 && route.IsWaiting), "waits for the browser");
        await Task.Delay(1800);
        using (var opera = FakeBrowser.Connect(hub, _srv))
        {
            Eq(5000L, (await check.WaitAsync(Soon)).TotalBytes, "size");
            (RelayRoute.Patience, HttpDownloader.ProbeLimit) = (patience, limit);
            Eq("True,False", string.Join(",", notes), "waiting, no longer waiting");
            Eq(FakeBrowser.Opera, route.Client, "whichever came");
            var page = await HttpDownloader.ProbeAsync(new DownloadJob { Url = new Uri($"{_srv.Base}/file/5000?mode=vpnpage") }, default);
            Assert(page.IsPage, "the window can say that it is a web page");

            // A site only the browser can reach.
            GrabberOptions Site(RelayRoute? way) => new() { StartUrl = "http://blocked.test/site/index.html", Depth = 1, Route = way };
            Eq(0, (await new SiteGrabber().RunAsync(Site(null), default)).Count, "not without the browser");
            var found = await new SiteGrabber().RunAsync(Site(new RelayRoute(hub, null)), default);
            Eq("/dl.php?id=7&x=1|/files/a.zip|/files/b.pdf|/files/pic.jpg", string.Join("|", found.Select(f => f.Url.Replace("http://blocked.test", "")).Order(StringComparer.Ordinal)), "the files of the site");

            // Closed while it reads: keeps what was found.
            var grabber = new SiteGrabber { Progress = (pages, _) => { if (pages == 1) opera.Dispose(); } };
            found = await grabber.RunAsync(Site(new RelayRoute(hub, null, always: true)), default);
            Assert(found.Count is > 0 and < 4, $"{found.Count} files of the first page");
        }
        // PDM needed the browser before, and it is not there now: that is what the window has to say, not that the site is slow.
        try { await HttpDownloader.ProbeAsync(new DownloadJob { Url = new Uri("http://blocked.test/file/5000"), Route = new RelayRoute(hub, FakeBrowser.Opera, neededBefore: true) }, default); Assert(false, "no browser, no answer"); }
        catch (BrowserGoneException) { }
        try { await new SiteGrabber().RunAsync(new() { StartUrl = _srv.Base + "/site/index.html", Route = new RelayRoute(hub, null, always: true) }, default); Assert(false, "\"always\": never without the browser"); }
        catch (BrowserGoneException) { }
    }

    /// <summary>The host exists only for the browser: PDM's own connection fails, the browser's works.</summary>
    private static async Task TestRelayDownload()
    {
        var hub = new RelayHub();
        using var browser = FakeBrowser.Connect(hub, _srv);
        var route = new RelayRoute(hub, FakeBrowser.Opera);
        const long size = 12L * 1024 * 1024 + 777;
        var (o, path, dl) = await Download("", 8, new DownloadJob { Url = new Uri($"http://blocked.test/file/{size}?mode=slow"), Route = route, Referrer = "https://page.example/" });
        Assert(o.Completed, "completed: " + o);
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
        Assert(route.InUse, "through the browser");
        Assert(browser.MaxParallel is >= 2 and <= RelayRoute.MaxConnections, $"{browser.MaxParallel} connections at once: the user's own pages need some, too");

        // Redirects, and cookies only for their own host.
        _srv.CookieLog.Clear();
        var cookies = Cookies.Build([new() { Name = "sid", Value = "1", Domain = "first.test", Path = "/" }, new() { Name = "sid", Value = "2", Domain = "second.test", Path = "/" }]);
        var job = new DownloadJob { Url = new Uri("http://first.test/redirect?to=http://second.test/file/300000"), Route = new RelayRoute(hub, FakeBrowser.Opera), Cookies = cookies };
        (o, path, _) = await Download("", 1, job);
        Assert(o.Completed, "redirected: " + o);
        Eq(TestServer.ExpectedSha(300000), Sha(path), "sha256 after the redirect");
        Eq("http://second.test/file/300000", job.FinalUrl?.ToString(), "final address");
        Eq("first.test|sid=1,second.test|sid=2", string.Join(",", _srv.CookieLog), "cookies");
        Eq("hop=1; sid=1", string.Join("; ", cookies!.GetCookieHeader(new Uri("http://first.test/")).Split("; ").Order()), "cookies the site sets are kept, for that site");

        // Asked only for name and size (the "add download" window).
        var info = await HttpDownloader.ProbeAsync(new DownloadJob { Url = new Uri("http://blocked.test/file/5000?mode=name"), Route = new RelayRoute(hub, FakeBrowser.Opera) }, default);
        Eq("naïve café üß.bin|5000|True", $"{info.FileName}|{info.TotalBytes}|{info.SupportsRanges}", "probe");
    }

    private static async Task TestRelayRules()
    {
        var hub = new RelayHub();
        using var browser = FakeBrowser.Connect(hub, _srv);
        async Task<(string? Result, bool Used, int Asked)> Get(string url, string? expected = null, string? client = FakeBrowser.Opera, bool always = false)
        {
            browser.Requests.Clear();
            var route = new RelayRoute(hub, client, always);
            var (o, path, _) = await Download("", 4, new DownloadJob { Url = new Uri(url), Route = route, ExpectedType = expected });
            return (o.Completed ? new FileInfo(path).Length.ToString() : o.ErrorCode, route.InUse, browser.Requests.Count);
        }

        Eq(("200000", false, 0), await Get($"{_srv.Base}/file/200000"), "PDM gets it itself: the browser is not asked");
        Eq(("200000", true, 1), await Get($"{_srv.Base}/file/200000?mode=vpn,norange"), "refused for this address, not for the browser's");
        Eq(("200000", true, 1), await Get($"{_srv.Base}/file/200000?mode=vpnpage,norange", "application/zip"), "a web page where the browser saw a file");
        Eq(("9", false, 0), await Get($"{_srv.Base}/file/200000?mode=vpnpage,norange"), "a web page when nothing says that it is wrong");
        Eq(("http:404", false, 1), await Get(_srv.Base + "/missing"), "not there for the browser either");
        Eq(("http:403", false, 1), await Get($"{_srv.Base}/file/1000?mode=forbidden"), "refused for both");
        var (dead, usedForDead, _) = await Get("http://dead.test/x");
        Eq(("network", false), (dead, usedForDead), "down for both: the download waits for the network, not for the browser");
        Eq(("200000", false, 0), await Get($"{_srv.Base}/file/200000?mode=r429,norange"), "\"too many requests\" is no reason to change the way");
        Eq(("200000", true, 1), await Get($"{_srv.Base}/file/200000?mode=vpn,norange", client: null), "added in PDM: any connected browser");
        Eq(("200000", true, 1), await Get($"{_srv.Base}/file/200000?mode=norange", always: true), "the user wants everything through the browser");

        // Without a browser everything is as before, after one short wait.
        var empty = new RelayHub();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (alone, _, _) = await Download("", 4, new DownloadJob { Url = new Uri($"{_srv.Base}/file/1000?mode=vpn"), Route = new RelayRoute(empty, FakeBrowser.Opera) });
        Eq("http:403", alone.ErrorCode, "no browser there");
        Assert(sw.ElapsedMilliseconds < 1500, $"after {sw.ElapsedMilliseconds} ms");
        (alone, _, _) = await Download("", 4, new DownloadJob { Url = new Uri($"{_srv.Base}/file/1000"), Route = new RelayRoute(empty, FakeBrowser.Opera, always: true) });
        Eq("browser", alone.ErrorCode, "\"always\": never without the browser");
        Assert(!File.Exists(Path.Combine(_work, "nothing")) && _srv.Requests > 0, "server was used by the others");

        // The logins PDM's own connection used are not handed on.
        NetConfig.Configure(new AppSettings { ProxyMode = ProxyMode.None, Logins = [] });
        browser.Requests.Clear();
        var (login, _, _) = await Download("", 1, new DownloadJob { Url = new Uri($"{_srv.Base}/auth/1000"), Route = new RelayRoute(hub, FakeBrowser.Opera, always: true) });
        Eq("http:401", login.ErrorCode, "a site login through the browser: none saved");
        Eq(1, browser.Requests.Count, "asked once");
    }

    private static async Task TestRelayBrowserLeaves()
    {
        var hub = new RelayHub();
        const long size = 24L * 1024 * 1024;
        var url = new Uri($"http://blocked.test/file/{size}?mode=slow");
        var browser = FakeBrowser.Connect(hub, _srv);
        FakeBrowser? second = null;
        var route = new RelayRoute(hub, FakeBrowser.Opera);
        try
        {
            // The extension is reloaded in the middle of a download: it waits and goes on.
            var (o, path, _) = await Download("", 4, new DownloadJob { Url = url, Route = route }, async d =>
            {
                await Until(() => d.Downloaded > size / 4, 20);
                browser.Dispose();
                Assert(await Until(() => route.IsWaiting), "waits for the browser");
                second = FakeBrowser.Connect(hub, _srv);
            });
            Assert(o.Completed, "completed after a new connection: " + o);
            Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");

            // Closed and not opened again: a reason of its own, and what is there stays for later.
            var job = new DownloadJob { Url = url, Route = new RelayRoute(hub, FakeBrowser.Opera) };
            HttpDownloader? first = null;
            (o, path, _) = await Download("", 4, job, async d =>
            {
                first = d;
                await Until(() => d.Downloaded > size / 4, 20);
                second!.Dispose();
            });
            Eq("browser", o.ErrorCode, "the browser is gone");
            var served = _srv.BytesServed;
            using var third = FakeBrowser.Connect(hub, _srv);
            var again = new RelayRoute(hub, FakeBrowser.Opera, neededBefore: true);
            Assert(await Until(() => again.IsConnected), "back");
            (o, path, _) = await Download("", 4, new DownloadJob
            {
                Url = url, Route = again, TempPath = path, TotalBytes = job.TotalBytes, SupportsRanges = job.SupportsRanges, ETag = job.ETag, LastModified = job.LastModified,
                FinalUrl = job.FinalUrl, Segments = first!.SnapshotSegments(),
            });
            Assert(o.Completed && Sha(path) == TestServer.ExpectedSha(size), "continued later: " + o);
            Assert(_srv.BytesServed - served < size * 0.9, "without starting over");
        }
        finally
        {
            browser.Dispose();
            second?.Dispose();
        }
    }

    /// <summary>The real way: browser, helper program, named pipe, PDM.</summary>
    private static async Task TestNativeHostRelay(string hostExe)
    {
        System.Diagnostics.Process Start()
        {
            var psi = new System.Diagnostics.ProcessStartInfo(hostExe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
            psi.ArgumentList.Add(ExtensionInfo.Origin);
            psi.ArgumentList.Add("--parent-window=0");
            return System.Diagnostics.Process.Start(psi)!;
        }

        // PDM is not running: the helper ends at once, says nothing, and does not start it.
        using (var alone = Start())
        {
            using var nobody = await FakeBrowser.ConnectAsync(alone, _srv);
            await nobody.Served.WaitAsync(Soon);
            Eq(1, alone.ExitCode, "nobody there");
        }

        var hub = new RelayHub();
        using var server = new PipeServer(AppPaths.PipeName, async (request, connection, ct) =>
        {
            if (BridgeProtocol.Parse(request, Allowed) is not RelayMessage relay) return BridgeProtocol.Error("relay");
            await hub.ServeAsync(connection, relay.Client, ct);
            return null;
        });
        server.Start();
        if (!server.Running) throw new Exception("PDM app seems to be running (pipe name taken) — close it to run this test");

        using (var host = Start())
        {
            using var browser = await FakeBrowser.ConnectAsync(host, _srv);
            Assert(await hub.WaitAsync(FakeBrowser.Opera, Soon, default) != null, "connected through the helper");
            const long size = 64L * 1024 * 1024;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (o, path, _) = await Download("", 4, new DownloadJob { Url = new Uri($"http://blocked.test/file/{size}"), Route = new RelayRoute(hub, FakeBrowser.Opera) });
            sw.Stop();
            Assert(o.Completed, "completed: " + o);
            Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
            Note($"through helper and pipe: {size / 1024 / 1024 / sw.Elapsed.TotalSeconds:F0} MB/s; the helper used {host.TotalProcessorTime.TotalSeconds:F2} s of CPU time and {host.PeakWorkingSet64 / 1024 / 1024} MB of memory");
            hub.CloseIdle(_ => false, TimeSpan.Zero);
            await browser.Served.WaitAsync(Soon);
            Assert(browser.SaidGoodbye, "let go in good order");
            Eq(0, host.ExitCode, "and the helper is gone");
        }

        // The browser is closed: PDM notices. PDM is closed: the helper ends, so the extension notices.
        using (var host = Start())
        {
            var browser = await FakeBrowser.ConnectAsync(host, _srv);
            Assert(await hub.WaitAsync(FakeBrowser.Opera, Soon, default) != null, "connected again");
            browser.Dispose();
            await browser.Served.WaitAsync(Soon);
            Assert(await Until(() => hub.IsEmpty), "PDM knows that the browser is gone");
        }
        using (var host = Start())
        {
            using var browser = await FakeBrowser.ConnectAsync(host, _srv);
            Assert(await hub.WaitAsync(FakeBrowser.Opera, Soon, default) != null, "and again");
            server.Dispose();
            await browser.Served.WaitAsync(Soon);
        }
    }

    /// <summary>What yt-dlp and FFmpeg talk to, asked here by .NET's HTTP client.</summary>
    private static HttpClient ProxyClient(RelayProxy proxy, string? password = null)
    {
        var address = new Uri(proxy.Address);
        var login = address.UserInfo.Split(':');
        return new(new SocketsHttpHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{address.Port}") { Credentials = new NetworkCredential(login[0], password ?? login[1]) }, UseCookies = false, AllowAutoRedirect = false,
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        }) { Timeout = Soon };
    }

    /// <summary>What yt-dlp and FFmpeg do, through PDM's local proxy and a browser.</summary>
    /// <param name="asked">Called after each POST with its address.</param>
    private static async Task CheckRelayProxy(HttpClient http, Action<string>? asked = null)
    {
        foreach (var site in new[] { "http://blocked.test", "https://blocked.test", "https://blocked.test:8443" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, site + "/echo?x=1&chunked") { Content = new StringContent("{\"ü\":1}", Encoding.UTF8, "application/json") };
            request.Headers.Add("Cookie", "sid=1");
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert(response.StatusCode == HttpStatusCode.OK && text.StartsWith("POST ") && text.Contains("/echo?x=1&chunked HTTP/1.1\r\n") && text.Contains("\r\nCookie: sid=1\r\n", StringComparison.OrdinalIgnoreCase) && text.EndsWith("\r\n\r\n{\"ü\":1}"), site + ": " + text);
            Assert(!text.Contains("Proxy-Auth", StringComparison.OrdinalIgnoreCase), "the proxy's password stays here");
            Eq("a=1,b=2", string.Join(",", response.Headers.GetValues("Set-Cookie")), "cookies");
            asked?.Invoke(site + "/echo?x=1&chunked");
        }
        for (var i = 0; i < 3; i++) Eq(TestServer.ExpectedSha(3_000_000), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await http.GetByteArrayAsync("https://blocked.test/file/3000000"))).ToLowerInvariant(), "file " + i);
        using (var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "https://blocked.test/echo"))) Assert(head.Content.Headers.ContentLength > 0, "HEAD");
        using (var moved = await http.GetAsync("https://blocked.test/redirect?to=/echo"))
            Assert(moved.StatusCode == HttpStatusCode.Found && moved.Headers.Location?.ToString() == "/echo" && moved.Headers.GetValues("Set-Cookie").Single() == "hop=1; Path=/", "redirects are the client's business");
        using (var part = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://blocked.test/file/5000") { Headers = { Range = new(1000, 1999) } }))
            Assert(part.StatusCode == HttpStatusCode.PartialContent && (await part.Content.ReadAsByteArrayAsync()).Length == 1000, "a part");
        await Throws<HttpRequestException>(() => http.GetAsync("https://dead.test/x"));
    }

    private static async Task TestRelayProxy()
    {
        var hub = new RelayHub();
        using var browser = FakeBrowser.Connect(hub, _srv);
        var route = new RelayRoute(hub, FakeBrowser.Opera, always: true);
        using var proxy = new RelayProxy(route);
        var address = new Uri(proxy.Address);
        Assert(address.Host == "127.0.0.1" && proxy.ToolEnvironment()["HTTPS_PROXY"] == proxy.Address, "address");

        using var http = ProxyClient(proxy);
        await CheckRelayProxy(http, asked: url => Eq("POST " + url, browser.Requests.Last(), "address the browser got"));
        Assert(!proxy.BrowserGone, "that was the site, not the browser");

        // Another program on this PC does not know the password.
        var asked = browser.Requests.Count;
        using (var stranger = ProxyClient(proxy, "wrong"))
        {
            Eq(HttpStatusCode.ProxyAuthenticationRequired, (await stranger.GetAsync("http://blocked.test/echo")).StatusCode, "wrong password");
            await Throws<HttpRequestException>(() => stranger.GetAsync("https://blocked.test/echo"));
        }
        using (var socket = new System.Net.Sockets.TcpClient("127.0.0.1", address.Port))
        {
            await socket.GetStream().WriteAsync("GET http://blocked.test/echo HTTP/1.1\r\nHost: blocked.test\r\n\r\n"u8.ToArray());
            Assert((await TextOf(socket.GetStream())).StartsWith("HTTP/1.1 407 "), "no password");
        }
        using (var socket = new System.Net.Sockets.TcpClient("127.0.0.1", address.Port))
        {
            await socket.GetStream().WriteAsync("\0\u0001garbage\r\n\r\n"u8.ToArray());
            Eq("", await TextOf(socket.GetStream()), "garbage: closed without an answer");
        }
        Eq(asked, browser.Requests.Count, "the browser saw none of it");

        browser.Dispose();
        await Throws<HttpRequestException>(() => http.GetAsync("https://blocked.test/echo"));
        Assert(proxy.BrowserGone, "now it is the browser");
        proxy.Dispose();
        await Throws<HttpRequestException>(() => http.GetAsync("https://blocked.test/echo"));
    }

    private static async Task TestRelayVideo()
    {
        var dir = FakeYtDlp.Install(Path.Combine(_work, "fake-relay"));
        var tools = new ToolManager(dir);
        var folder = Path.Combine(_work, "relayed");
        var hub = new RelayHub();
        using var browser = FakeBrowser.Connect(hub, _srv);
        List<FakeYtDlp.Call> calls = [];
        string Calls() => string.Join(",", calls.Select(c => c + (c.Args.Contains("--no-check-certificates") ? " browser" : "")));
        async Task<(string? Result, bool Used)> Get(string page, RelayRoute? route = null)
        {
            route ??= new RelayRoute(hub, FakeBrowser.Opera);
            var runner = new YtDlpRunner(tools, page, folder, new VideoOptions { Format = YtDlpRunner.FormatFor(720) }, null)
            {
                Engine = new EngineOptions { Connections = 8, MaxRetries = 1, RetryDelayScale = 0.05 }, JobId = Guid.NewGuid(), Route = route,
            };
            var outcome = await runner.RunAsync(CancellationToken.None);
            calls = FakeYtDlp.Calls(dir);
            Eq(outcome.Completed, runner.OutputPath != null && File.Exists(runner.OutputPath), "the file is there");
            return (outcome.Completed ? "ok" : outcome.ErrorCode, route.InUse);
        }

        // A site this PC cannot reach: everything through the browser from the start, yt-dlp's part and PDM's.
        Eq(("ok", true), await Get("http://blocked.test/file/700000"), "a plain file on a blocked site");
        Eq("N J browser", Calls(), "yt-dlp is not sent out in vain first");
        Eq(("ok", true), await Get("https://blocked.test/file/1000"), "HLS on a blocked site");
        Eq("N J browser,N D browser", Calls(), "both runs through the browser");
        Eq("4", calls[1].After("--concurrent-fragments"), "fewer pieces at once");
        Assert(browser.Requests.Contains("GET https://blocked.test/file/1000"), "over https: " + string.Join(", ", browser.Requests));

        // Reachable, but not for this address.
        Eq(("ok", true), await Get(_srv.Base + "/file/600000?mode=vpn"), "403 for PDM");
        Eq("N J,N J browser", Calls(), "a second time through the browser");
        Eq((VideoErrors.Geo, false), await Get(_srv.Base + "/file/1000?needs=country"), "blocked for the browser's country, too");
        Eq("N J,N J browser", Calls(), "tried both ways");
        Eq(("ok", false), await Get(_srv.Base + "/file/500000"), "an ordinary video");
        Eq("N J", Calls(), "is not touched");

        // A login is a login everywhere.
        browser.Requests.Clear();
        Eq((VideoErrors.Login, false), await Get(_srv.Base + "/file/1000?needs=login"), "a page that wants a login");
        Eq("N J", Calls(), "no second try");

        var info = await YtDlpRunner.GetInfoAsync(tools, "https://blocked.test/file/1000", false, default, route: new RelayRoute(hub, FakeBrowser.Opera));
        Eq("video", info.Title, "\"Get qualities\"");
        calls = FakeYtDlp.Calls(dir);
        Eq("N J browser", Calls(), "through the browser, too");

        browser.Dispose();
        Assert(await Until(() => hub.Find(null) == null), "closed");
        Eq(("browser", false), await Get("http://blocked.test/file/700000", new RelayRoute(hub, FakeBrowser.Opera, neededBefore: true)), "needs the browser, which is closed");
        Eq("", Calls(), "yt-dlp is not started for nothing");
        var gone = await Throws<VideoException>(() => YtDlpRunner.GetInfoAsync(tools, "https://blocked.test/file/1000", false, default, route: new RelayRoute(hub, FakeBrowser.Opera, always: true)));
        Eq("browser", gone.Outcome.ErrorCode, "and \"Get qualities\" says so");
    }

    /// <summary>Servers that serve two connections and leave the others without an answer: fewer are used, nothing fails.</summary>
    private static async Task TestFewConnectionsAllowed()
    {
        const long size = 16L * 1024 * 1024;
        var old = HttpDownloader.HeaderTimeout;
        HttpDownloader.HeaderTimeout = TimeSpan.FromMilliseconds(700);
        try
        {
            foreach (var mode in new[] { "two", "twohang" })
            {
                var path = Path.Combine(_work, mode + ".bin");
                var dl = new HttpDownloader(new DownloadJob { Url = new Uri($"{_srv.Base}/file/{size}?mode={mode},slow") }, new EngineOptions { Connections = 8, MaxRetries = 4, RetryDelayScale = 0.05 })
                {
                    ResolveTempPath = _ => path,
                };
                var o = await dl.RunAsync(default);
                Assert(o.Completed, mode + ": " + o);
                Eq(TestServer.ExpectedSha(size), Sha(path), mode + ": sha256");
                Assert(dl.TargetConnections < 8, $"{mode}: {dl.TargetConnections} connections in the end");
            }
            // Nobody answers at all: a network error (tried again later by itself), not an unknown one.
            var silent = new HttpDownloader(new DownloadJob { Url = new Uri(_srv.Base + "/file/1000?mode=hang") }, new EngineOptions { RetryDelayScale = 0.05 });
            Eq("network", (await silent.RunAsync(default)).ErrorCode, "a server that never answers");
        }
        finally { HttpDownloader.HeaderTimeout = old; }
    }
}
