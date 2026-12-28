using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PDM.Core;
using PDM.Core.Engine;
using PDM.Core.Ipc;
using PDM.Core.Models;
using PDM.Core.Relay;
using PDM.Core.Security;
using PDM.Core.Video;

namespace PDM.Tests;

internal static partial class Program
{
    private static int _pass, _fail;
    private static readonly List<string> Report = new();
    private static string _work = "";
    private static TestServer _srv = null!;

    private static async Task<int> Main(string[] args)
    {
        if (FakeYtDlp.IsThisProcess) return FakeYtDlp.Run(args);
        if (args.Length == 4 && args[0] == GentleBench.ChildArgument) return await GentleBench.RunChildAsync(args);
        if (args.Length > 2 && args[0] == BrowserBridge.HelperArgument) return await BrowserBridge.ActAsHelperAsync(args[1], args[2]);
        // The whole suite runs under the app's process protections, so anything they would break shows up here.
        Hardening.Apply();
        _work = Path.Combine(Path.GetTempPath(), "pdm-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_work);
        AppPaths.DataRootOverride = Path.Combine(_work, "appdata");
        AppPaths.EnsureDirectories();
        Log.Init(AppPaths.LogDir);
        _srv = new TestServer();
        var hostExe = args.FirstOrDefault(a => a.EndsWith("PDM.NativeHost.exe", StringComparison.OrdinalIgnoreCase)) is { } host ? Path.GetFullPath(host) : null;
        // "--part=2/4": every fourth test starting with the second, so the suite can run as four processes at once.
        if (args.FirstOrDefault(a => a.StartsWith("--part=", StringComparison.Ordinal)) is { } part)
        {
            var numbers = part["--part=".Length..].Split('/').Select(int.Parse).ToArray();
            (_part, _parts) = (numbers[0] - 1, numbers[1]);
        }
        _only = args.FirstOrDefault(a => a.StartsWith("--only=", StringComparison.Ordinal))?["--only=".Length..] ?? ""; // tests with this in their name; "--only=!text": all others

        var sw = Stopwatch.StartNew();
        if (args.FirstOrDefault(a => a.StartsWith("--browser=", StringComparison.Ordinal)) is { } browser)
        {
            var app = args.FirstOrDefault(a => a.StartsWith("--app=", StringComparison.Ordinal))?["--app=".Length..];
            var published = args.FirstOrDefault(a => a.StartsWith("--published=", StringComparison.Ordinal))?["--published=".Length..];
            await (app != null ? RunAppTestsAsync(browser["--browser=".Length..], app, published) : RunBrowserTestsAsync(browser["--browser=".Length..], hostExe));
            return Finish(sw);
        }
        if (args.FirstOrDefault(a => a.StartsWith("--soak=", StringComparison.Ordinal)) is { } soak)
        {
            var numbers = soak["--soak=".Length..].Split('@').Select(int.Parse).ToArray();
            await TestSoak(numbers[0], numbers.Length > 1 ? numbers[1] : 50_000); // not through RunAsync: that gives a test three minutes
            Console.WriteLine("PASS  no growing memory, threads or handles");
            return Finish(sw);
        }
        // ---- unit ----
        Run("FileNames: path traversal, reserved names, bidi, length", TestSanitize);
        Run("FileNames: Content-Disposition (filename*, UTF-8, quotes)", TestContentDisposition);
        Run("FileNames: CombineInside rejects escape", TestCombineInside);
        Run("FileNames: MakeUnique", TestMakeUnique);
        Run("DPAPI round trip", TestDpapi);
        Run("Bridge: rejects unknown origin", TestBridgeOrigin);
        Run("Bridge: only http(s) links, caps sizes", TestBridgeValidation);
        Run("Bridge: video message", TestBridgeVideo);
        Run("Firefox: bridge accepts our add-on ID, update request; host manifests (Chromium only chrome-extension://, Firefox allowed_extensions)", TestFirefoxBridge);
        Run("Firefox: add-on manifest matches the Chromium one (ID, permissions, scripts, event page)", TestFirefoxManifestFile);
        Run("Languages: app (en, tr, de, fr, it) and extension have every string with the same placeholders", TestTranslations);
        Run("yt-dlp: arguments are safe (--ignore-config, '--' before URL)", TestYtDlpArgs);
        Run("yt-dlp: mp4 prefers H.264/AAC and avoids AV1", TestYtDlpFormat);
        Run("Video: the same video added twice gets two temp folders (no shared parts, no deleting each other's)", TestVideoTempPerJob);
        Run("yt-dlp: info JSON parsing", TestYtDlpInfo);
        Run("ToolManager: checksum list parsing", TestFindHash);
        Run("Cookies: container domain rules", TestCookieContainer);
        Run("Cookies: Netscape cookies.txt for yt-dlp", TestNetscapeCookies);
        Run("Updater: release parsing, versions, checksum", TestUpdater);
        Run("Video: direct-stream plan from yt-dlp JSON (multi-connection path)", TestDirectPlan);
        Run("Video: which answers of yt-dlp its own downloader can take over", TestReusableAnswer);
        Run("Video: yt-dlp's messages → reasons PDM can translate", TestVideoErrors);
        Run("Video: which of the streams found by the browser belongs to the video", TestFoundMedia);
        Run("Batch pattern: [001-003], [a-c], several ranges, descending, cap", TestBatchPattern);
        Run("Auto retry: only transient errors are retried", TestTransientErrors);
        Run("Disk space: free bytes, room check, disk-full error code", TestDiskSpace);
        Run("Security: more dangerous types warned, addresses in tool errors redacted, DLL load policy on", TestSecurityHelpers);
        Run("Settings: old file (no version) → category folders on, scheduler moved into the main queue", TestSettingsMigration);
        Run("Queues: old 'inQueue' lists load into the main queue; queue ids round-trip", TestQueueIds);
        Run("Archives: zip extracts into a new folder; '..' entry refused and nothing left behind", TestZipExtract);
        Run("History: totals per day, survives reload, clear", TestHistory);
        await RunAsync("List: written in the background, the caller does not wait for the disk, the newest state wins; file in use → tries again, then says no", TestListSaver);
        Run("Export/import: .json round trip, links found in text, only http(s), no duplicates", TestListTransfer);
        await RunAsync("Log: written in the background, in order, without secrets; the caller never waits for the file", TestLog);
        await RunAsync("The window's thread: waits neither for the history to be read nor, with the settings, for a long list; how long it kept others waiting is known", TestWindowThread);
        Run("Proxy: address parsing (host:port, http, socks5; bad ones refused)", TestProxyParse);
        Run("Grabber: links from HTML (relative, <base>, entities, no javascript:/#)", TestExtractLinks);
        Run("Convert: FFmpeg stream info and codec choice (copy what fits, H.264/AAC otherwise)", TestConvertPlan);

        // ---- engine (local HTTP server) ----
        await RunAsync("1 Parallel download 24 MB, 8 connections, SHA-256", TestParallel);
        await RunAsync("1b Drives without gaps in files (exFAT): connections stay close together, hash OK", TestClosePieces);
        await RunAsync("2 Server without Range → single connection fallback", TestNoRange);
        await RunAsync("2b Bounded requests (1 MB pieces, YouTube style) → OK, hash OK", TestBoundedRequests);
        await RunAsync("2c Bounded requests + connection drops → retries, hash OK", TestBoundedWithDrops);
        await RunAsync("3 Pause + resume (new engine instance) continues, hash OK", TestPauseResume);
        await RunAsync("3b Resume after server file changed → restarts from zero", TestChangedOnResume);
        await RunAsync("3c Resume when the server dropped its ETag (same size, new bytes) → restarts, no mix", TestEtagGoneOnResume);
        await RunAsync("3d A web page in place of the file: says so, saves nothing, keeps what is there", TestPageInstead);
        await RunAsync("3f The unfinished file has become shorter → starts over, SHA-256; one that still holds all it had goes on", TestShortened);
        await RunAsync("3g The disk does not take what was written → says so, no progress that may not be there, then goes on, SHA-256", TestDiskFails);
        await RunAsync("3e The disk is busy, or a virus scanner has the finished file open → it gets its name all the same, a little later", TestFileInUse);
        await RunAsync("7a Connection drops → retries, hash OK", TestDrops);
        await RunAsync("7b 429 + Retry-After → waits and succeeds", Test429);
        await RunAsync("7c 404 → fails with HTTP 404", Test404);
        await RunAsync("7d 403 → fails with HTTP 403", Test403);
        await RunAsync("7e While it waits to try again the list says so, and stops saying it when data arrives again", TestRetryText);
        await RunAsync("Unknown size (chunked) → OK", TestChunked);
        await RunAsync("Redirect → follows, uses final URL", TestRedirect);
        await RunAsync("Cookies sent only to their own host across redirects", TestCookiesScoped);
        await RunAsync("Cookies and page addresses with letters like ş or é: sent as browsers do", TestUnusualHeaders);
        await RunAsync("Speed limit 1 MB/s is respected", TestSpeedLimit);
        await RunAsync("Speed limits: a download's own low limit does not use up the shared limit of the others", TestSharedLimitNotWasted);
        await RunAsync("Speed limits: two downloads together stay under the one shared limit", TestSharedLimitTotal);
        await RunAsync("Probe: name from Content-Disposition (UTF-8), size", TestProbe);
        await RunAsync("Manager: add → complete → renamed, Mark-of-the-Web, saved list", TestManagerEndToEnd);
        await RunAsync("Manager: expected SHA-256 mismatch → error", TestManagerHashMismatch);
        await RunAsync("Manager: cancel/remove deletes partial file", TestManagerRemove);
        await RunAsync("List: another download of the same name does not touch the progress of a paused one", TestSameName);
        await RunAsync("List: twelve downloads at once that the server calls the same → twelve files, SHA-256", TestSameServerName);
        await RunAsync("List: a crash right after a download had to start over → no old progress for the new file, SHA-256", TestCrashAfterStartingOver);
        await RunAsync("List: 500 links with 10,000 records → never more at once than allowed, all there, the window's thread stays free", TestManyLinks);
        await RunAsync("Queue: a download waits for the browser → not finished, the after-queue action does not come yet", Relayed(TestQueueWaitsForBrowser));
        await RunAsync("List: from before 1.2.41 → a half-finished download goes on, another of the same name does not take its file", TestOldList);
        await RunAsync("List: Windows shuts down while a half-finished download is connecting → its progress is saved", TestSaveWhileConnecting);
        await RunAsync("List: Windows shuts down while the disk is busy → PDM is not in its way, the saved progress is what is on the disk", TestSaveOnBusyDisk);
        await RunAsync("List: PDM is ended while the disk is busy → it does not wait for ever, only progress that is on the disk is saved", TestExitOnBusyDisk);
        await RunAsync("Browser hand-over: it did not wait for the answer → PDM leaves the download to it", TestHandOverTooLate);
        await RunAsync("Browser hand-over: PDM begins only when the browser has confirmed; no → the browser's; silence → nobody knows; older extension", TestHandOverConfirmed);
        await RunAsync("List: writing into the file fails → a disk error, not a network error: stops at once, goes on later, SHA-256", TestWritingFails);
        await RunAsync("Speed limit: 24 connections at 50 MB/s and 8 at 1 MB/s get it in useful portions, not in crumbs, and all of it", TestLimiterPortions);
        await RunAsync("Video: the disk fails → no second try with yt-dlp's own downloader", TestVideoDiskFails);
        await RunAsync("List: a running download is removed and PDM ends at once, on a busy disk → nothing is left in the folder", TestRemoveThenExit);
        await RunAsync("List: a big file is called finished on the disk at once, also after a slow save", TestBigFileSavedAtOnce);
        await RunAsync("Queues: a queue with 1-at-a-time runs its downloads one after another, then reports finished", TestQueueOneAtATime);
        await RunAsync("Queues: stopping a queue is not \"finished\" (no sleep/shutdown), and no auto retry restarts it", TestQueueStopIsNotFinished);
        await RunAsync("Site grabber: a page whose body stops is given up after the stall limit, not held for the whole timeout", TestGrabberBodyStall);
        Run("Review follow-ups: huge RAR part number, raw cookie values", TestReviewSmallFixes);
        await RunAsync("Engine: a server that never sends response headers is given up after the header timeout", TestHeaderTimeout);
        await RunAsync("Browser hand-over: the download is saved to disk before PDM answers ok; not its own duplicate", TestPendingHandOver);
        await RunAsync("Archives: .tar.gz extracts with the system tar", TestTarExtract);
        await RunAsync("Proxy: downloads go through the custom proxy (and its login)", TestProxyRouting);
        await RunAsync("Site login: 401 without login; Basic login only for its own host, also through the browser", TestSiteLogin);
        await RunAsync("Grabber: depth, same site, file types, file behind a page-like link", TestGrabber);
        await RunAsync("Convert: webm (VP9/Opus) → MP4 (H.264/AAC) and → MP3 with FFmpeg", TestConvert);
        await RunAsync("yt-dlp cookies: YouTube without cookies first; login sites with them; the other choice on failure", TestYtDlpCookieChoice);
        await RunAsync("Video: no useless second run, HLS pieces in parallel, the stream the browser found when a page fails", TestVideoRecovery);
        await RunAsync("Engine: a server that serves only two connections → fewer are used; one that never answers → network error", TestFewConnectionsAllowed);
        await RunAsync("Connecting: several addresses of a server are tried side by side, the first that answers is used", TestConnector);
        await RunAsync("Connecting: a dead IPv6 address (localhost) costs a quarter of a second once, then nothing", TestConnectLocalhost);
        await RunAsync("Browser route: requests and answers arrive unchanged, flow control, cancel, browser closed", TestRelaySession);
        await RunAsync("Browser route: garbage or too much data from the browser's side", TestRelayGarbage);
        await RunAsync("Browser route: which browser a job may use; those not needed are let go", TestRelayHub);
        Run("Browser route: who may connect, which browser a link came from, PDM's answer", TestRelayBridge);
        await RunAsync("Browser route: a site only the browser can reach → downloaded through it, SHA-256, cookies per host", Relayed(TestRelayDownload));
        await RunAsync("Browser route: used only when PDM's own connection cannot get the file and the browser can", Relayed(TestRelayRules));
        await RunAsync("Browser route: extension reloaded → goes on; browser closed → says so and continues later", Relayed(TestRelayBrowserLeaves));
        await RunAsync("Browser route: the list asks for the browser, waits for it, goes on when it is back, lets it go; the setting", Relayed(TestRelayManager));
        await RunAsync("Browser route: chosen for one download, before, during and after it; setting changed while one waits", Relayed(TestRelayChoice));
        await RunAsync("Browser route: link check and site grabber", Relayed(TestRelayWindows));
        await RunAsync("Browser route: local proxy for yt-dlp (http, https, POST, chunked; password needed)", Relayed(TestRelayProxy));
        await RunAsync("Browser route: videos of a blocked site and videos refused for this address", Relayed(TestRelayVideo));
        await RunAsync("Tool job: no child processes, limit reads back, closing it ends the tool", TestToolJob);
        await RunAsync("Gentle mode: lower priority without a memory cap", TestGentleMode);
        await RunAsync("Unpacking and converting: PDM counts as busy and gentle until the last one ends; its tools are gentle, too", TestFileWork);
        await RunAsync("Browser helper: replaced although a browser is running the old one, which goes on; the same one is left alone", TestHelperReplaced);
        await RunAsync("IPC: named pipe round trip (current-user only)", TestPipe);
        if (hostExe != null && File.Exists(hostExe))
        {
            await RunAsync("4 Native host exe: extension message → pipe → reply", () => TestNativeHost(hostExe));
            await RunAsync("4b Native host exe: rejects bad origin argument", () => TestNativeHostBadOrigin(hostExe));
            await RunAsync("4c Native host exe: Firefox (manifest path + our add-on ID) accepted, other add-ons refused", () => TestNativeHostFirefox(hostExe));
            await RunAsync("4d Native host exe: after the user closed PDM an automatic capture is not answered by starting it again", () => TestNativeHostClosedByUser(hostExe));
            await RunAsync("4e Native host exe: connects the browser's fetching with PDM; ends with either side", Relayed(() => TestNativeHostRelay(hostExe)));
        }
        else
        {
            Skip("Native host exe tests", "pass the path to PDM.NativeHost.exe as an argument");
        }

        return Finish(sw);
    }

    private static int Finish(Stopwatch sw)
    {
        _srv.Dispose();
        try { Directory.Delete(_work, true); } catch { }
        Console.WriteLine();
        foreach (var r in Report) Console.WriteLine(r);
        Console.WriteLine($"\n{_pass} passed, {_fail} failed, {_skip} skipped (not run here) in {sw.Elapsed.TotalSeconds:F1}s");
        return _fail == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ harness

    private static int _part, _parts = 1, _number;

    private static string _only = "";

    private static bool IsOurs(string name) => _number++ % _parts == _part
        && (_only.StartsWith('!') ? !name.Contains(_only[1..], StringComparison.OrdinalIgnoreCase) : name.Contains(_only, StringComparison.OrdinalIgnoreCase));

    private static void Run(string name, Action test)
    {
        if (!IsOurs(name)) return;
        try { test(); Pass(name); }
        catch (SkippedException skip) { Skip(name, skip.Message); }
        catch (Exception ex) { Fail(name, ex); }
    }

    private static async Task RunAsync(string name, Func<Task> test)
    {
        if (!IsOurs(name)) return;
        _srv.ResetCounters();
        var sw = Stopwatch.StartNew();
        try
        {
            await test().WaitAsync(TimeSpan.FromMinutes(3));
            Pass($"{name} ({sw.Elapsed.TotalSeconds:F1}s)");
        }
        catch (SkippedException skip) { Skip(name, skip.Message); }
        catch (Exception ex) { Fail(name, ex); }
    }

    /// <summary>A test that could not run here (needs Windows, or a tool that is not installed). Counted apart: it is
    /// not a pass, and what it would have checked is still unchecked.</summary>
    private sealed class SkippedException(string reason) : Exception(reason);
    private static int _skip;

    /// <summary>A measured value shown under the next result.</summary>
    private static void Note(string text) => Report.Add("      " + text);
    private static void Pass(string name) { _pass++; Report.Add("PASS  " + name); Console.Write('.'); }
    private static void Skip(string name, string reason) { _skip++; Report.Add($"SKIP  {name}\n      {reason}"); Console.Write('s'); }
    private static void Fail(string name, Exception ex)
    {
        _fail++;
        Report.Add($"FAIL  {name}\n      {ex.GetType().Name}: {ex.Message}");
        if (ex.GetType() != typeof(Exception)) foreach (var line in (ex.StackTrace ?? "").Split('\n').Take(5)) Report.Add("      " + line.Trim()); // not from a check in the test
        // What PDM itself wrote down shortly before usually explains it.
        Log.Flush();
        try { foreach (var line in Directory.GetFiles(AppPaths.LogDir, "*.log").SelectMany(File.ReadLines).TakeLast(25)) Report.Add("      log: " + line); } catch (IOException) { }
        Console.Write('F');
    }

    private static void Assert(bool cond, string message) { if (!cond) throw new Exception(message); }
    private static void Eq<T>(T expected, T actual, string what) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: expected '{expected}', got '{actual}'"); }

    // ------------------------------------------------------------------ unit tests

    private static void TestSanitize()
    {
        Eq("passwd", FileNames.Sanitize("../../etc/passwd"), "traversal");
        Eq("evil.exe", FileNames.Sanitize("C:\\Windows\\evil.exe"), "abs path");
        Eq("_CON.txt", FileNames.Sanitize("CON.txt"), "reserved");
        Eq("_nul", FileNames.Sanitize("nul"), "reserved lower");
        Eq("invoicefdp.exe", FileNames.Sanitize("invoice\u202Efdp.exe"), "bidi override removed");
        Eq("a_b_c_.txt", FileNames.Sanitize("a<b>c?.txt"), "invalid chars");
        Eq("file", FileNames.Sanitize("file. . ."), "trailing dots");
        Eq("hidden", FileNames.Sanitize(".hidden"), "leading dot");
        Eq("download", FileNames.Sanitize("   "), "empty");
        Eq("download", FileNames.Sanitize(".."), "dotdot");
        var longName = new string('a', 400) + ".zip";
        var s = FileNames.Sanitize(longName);
        Assert(s.Length <= FileNames.MaxLength && s.EndsWith(".zip"), "long name keeps extension");
        Eq("café résumé.pdf", FileNames.Sanitize("café résumé.pdf"), "unicode kept");
    }

    private static void TestContentDisposition()
    {
        Eq("über straße.bin", FileNames.FromContentDisposition("attachment; filename=\"x.bin\"; filename*=UTF-8''%C3%BCber%20stra%C3%9Fe.bin"), "filename*");
        Eq("report.pdf", FileNames.FromContentDisposition("attachment; filename=\"report.pdf\""), "quoted");
        Eq("my file.zip", FileNames.FromContentDisposition("attachment; filename=my%20file.zip"), "percent");
        var raw = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes("déjà vu.docx"));
        Eq("déjà vu.docx", FileNames.FromContentDisposition($"attachment; filename=\"{raw}\""), "raw utf8");
        Eq(null, FileNames.FromContentDisposition("inline"), "none");
    }

    private static void TestCombineInside()
    {
        var root = Path.Combine(_work, "root");
        Assert(FileNames.CombineInside(root, "a.txt").StartsWith(root), "inside");
        var threw = false;
        try { FileNames.CombineInside(root, "..\\x.txt"); } catch (InvalidOperationException) { threw = true; }
        Assert(threw, "escape must throw");
    }

    private static void TestMakeUnique()
    {
        var dir = Path.Combine(_work, "uniq");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.zip"), "x");
        File.WriteAllText(Path.Combine(dir, "a (1).zip"), "x");
        Eq("a (2).zip", FileNames.MakeUnique(dir, "a.zip"), "unique");
        Eq("b.zip", FileNames.MakeUnique(dir, "b.zip"), "free");
        // Finished files that come at the same moment, from many threads: each gets a name, none is overwritten.
        var files = Enumerable.Range(0, 40).Select(i => Path.Combine(dir, $"finished{i}.tmp")).ToList();
        foreach (var f in files) File.WriteAllText(f, f);
        // (Only Windows gives a file a free name in one step; elsewhere .NET looks first and then renames.)
        var threads = OperatingSystem.IsWindows() ? 8 : 1;
        var moved = files.AsParallel().WithDegreeOfParallelism(threads).Select(f => (Was: f, Is: FileNames.MoveUnique(f, dir, "a.zip"))).ToList();
        Assert(moved.All(m => File.ReadAllText(m.Is) == m.Was), "every file is where MoveUnique says");
        Eq("x", File.ReadAllText(Path.Combine(dir, "a.zip")), "the one that was there first");
    }

    private static void TestDpapi()
    {
        var p = Dpapi.Protect("session=secret");
        Assert(!p.Contains("secret"), "ciphertext must not contain plaintext");
        Eq("session=secret", Dpapi.Unprotect(p), "round trip");
        Eq(null, Dpapi.Unprotect("bm90LWRwYXBp"), "garbage → null");
    }

    private static readonly string[] Allowed = [ExtensionInfo.Origin];

    private static byte[] Wrap(string origin, string msg) => Encoding.UTF8.GetBytes($"{{\"origin\":\"{origin}\",\"msg\":{msg}}}");

    private static void TestBridgeOrigin()
    {
        var threw = false;
        try { BridgeProtocol.Parse(Wrap("chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/", "{\"type\":\"ping\"}"), Allowed); }
        catch (BridgeException e) { threw = e.Code == "origin"; }
        Assert(threw, "foreign origin must be rejected");
        Assert(BridgeProtocol.Parse(Wrap(ExtensionInfo.Origin, "{\"type\":\"ping\"}"), Allowed) is PingMessage, "own origin ok");
    }

    private static void TestFirefoxBridge()
    {
        string[] allowed = [ExtensionInfo.Origin, ExtensionInfo.FirefoxId];
        Assert(BridgeProtocol.Parse(Wrap(ExtensionInfo.FirefoxId, "{\"type\":\"ping\"}"), allowed) is PingMessage, "Firefox add-on accepted");
        var threw = false;
        try { BridgeProtocol.Parse(Wrap("someone-else@example.com", "{\"type\":\"ping\"}"), allowed); }
        catch (BridgeException e) { threw = e.Code == "origin"; }
        Assert(threw, "another Firefox add-on is rejected");
        Assert(BridgeProtocol.Parse(Wrap(ExtensionInfo.FirefoxId, "{\"type\":\"updateExtension\"}"), allowed) is UpdateExtensionMessage { Firefox: true }, "update request from Firefox");
        Assert(BridgeProtocol.Parse(Wrap(ExtensionInfo.Origin, "{\"type\":\"updateExtension\"}"), allowed) is UpdateExtensionMessage { Firefox: false }, "update request from Chromium");

        using var chromium = JsonDocument.Parse(NativeHostRegistration.ChromiumManifest(allowed, @"C:\h\PDM.NativeHost.exe"));
        var origins = chromium.RootElement.GetProperty("allowed_origins").EnumerateArray().Select(e => e.GetString()).ToList();
        Eq(ExtensionInfo.Origin, string.Join("|", origins), "Chromium manifest lists only chrome-extension:// origins");
        Assert(!chromium.RootElement.TryGetProperty("allowed_extensions", out _), "no Firefox key in the Chromium manifest");
        using var ff = JsonDocument.Parse(NativeHostRegistration.FirefoxManifest(@"C:\h\PDM.NativeHost.exe"));
        Eq(ExtensionInfo.FirefoxId, ff.RootElement.GetProperty("allowed_extensions")[0].GetString(), "Firefox allowed_extensions");
        Eq(1, ff.RootElement.GetProperty("allowed_extensions").GetArrayLength(), "only our add-on");
        Assert(!ff.RootElement.TryGetProperty("allowed_origins", out _), "no allowed_origins in the Firefox manifest");
        Eq("stdio", ff.RootElement.GetProperty("type").GetString(), "type");
        Eq(AppPaths.NativeHostName, ff.RootElement.GetProperty("name").GetString(), "name");
    }

    /// <summary>The repository folder (tests run from bin\…); null when the sources are not around.</summary>
    private static string? RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "extension", "firefox", "manifest.json"))) return d.FullName;
        return null;
    }

    private static void TestTranslations()
    {
        var root = RepoRoot() ?? throw new Exception("repository not found");
        string Src(string file) => File.ReadAllText(Path.Combine(root, "src", "PDM", file));
        const string lit = "\"((?:[^\"\\\\]|\\\\.)*)\"";
        static string Holes(string text) => string.Join(",", Regex.Matches(text, @"\{\d[^}]*\}").Select(m => m.Value).Order(StringComparer.Ordinal));
        // Loc.cs: ["Key"] = ("Turkish", "English")
        var main = Regex.Matches(Src("Loc.cs"), @"\[""(\w+)""\]\s*=\s*\(\s*" + lit + @"\s*,\s*" + lit + @"\s*\)", RegexOptions.Singleline)
            .ToDictionary(m => m.Groups[1].Value, m => (Tr: m.Groups[2].Value, En: m.Groups[3].Value));
        Assert(main.Count > 300, "Loc.cs strings found: " + main.Count);
        foreach (var (k, v) in main) Eq(Holes(v.En), Holes(v.Tr), "tr placeholders " + k);
        foreach (var file in new[] { "LocDe.cs", "LocFr.cs", "LocIt.cs" })
        {
            var other = Regex.Matches(Src(file), @"\[""(\w+)""\]\s*=\s*" + lit + ",").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
            Eq("", string.Join(",", main.Keys.Except(other.Keys)), file + " missing keys");
            Eq("", string.Join(",", other.Keys.Except(main.Keys)), file + " unknown keys");
            foreach (var (k, v) in other) Eq(Holes(main[k].En), Holes(v), file + " placeholders " + k);
        }
        // Extension: every _locales/<lang>/messages.json has the English keys and the same $A$/$B$.
        var dir = Path.Combine(root, "extension", "opera", "_locales");
        using var enDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "en", "messages.json")));
        foreach (var lang in new[] { "tr", "de", "fr", "it" })
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, lang, "messages.json")));
            foreach (var e in enDoc.RootElement.EnumerateObject())
            {
                Assert(doc.RootElement.TryGetProperty(e.Name, out var t), $"{lang}: {e.Name} missing");
                var en = e.Value.GetProperty("message").GetString()!;
                var tr = t.GetProperty("message").GetString()!;
                foreach (var ph in new[] { "$A$", "$B$" }) Eq(en.Contains(ph), tr.Contains(ph), $"{lang}: {e.Name} {ph}");
            }
        }
    }

    private static void TestVideoTempPerJob()
    {
        var o = new VideoOptions { Format = YtDlpRunner.FormatFor(1080) };
        const string url = "https://www.youtube.com/watch?v=aqz-KE-bpKQ";
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        Assert(YtDlpRunner.JobTempDir(url, o, a) != YtDlpRunner.JobTempDir(url, o, b), "two jobs, two folders");
        Eq(YtDlpRunner.JobTempDir(url, o, a), YtDlpRunner.JobTempDir(url, o, a), "stable for one job (resume)");
        // An old shared folder (before job ids) is taken over by exactly one job; the other starts in its own folder.
        var legacy = YtDlpRunner.LegacyJobTempDir(url, o);
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "pdm-state.json"), "{}");
        YtDlpRunner.AdoptLegacyTempDir(url, o, a);
        YtDlpRunner.AdoptLegacyTempDir(url, o, b);
        Assert(!Directory.Exists(legacy), "old folder taken over");
        Assert(File.Exists(Path.Combine(YtDlpRunner.JobTempDir(url, o, a), "pdm-state.json")), "first job keeps the progress");
        Assert(!Directory.Exists(YtDlpRunner.JobTempDir(url, o, b)), "second job does not share it");
        Directory.Delete(YtDlpRunner.JobTempDir(url, o, a), true);
    }

    private static void TestFirefoxManifestFile()
    {
        var root = RepoRoot() ?? throw new Exception("repository not found");
        using var ff = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "extension", "firefox", "manifest.json")));
        using var cr = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "extension", "opera", "manifest.json")));
        var f = ff.RootElement;
        var c = cr.RootElement;
        Eq(ExtensionInfo.FirefoxId, f.GetProperty("browser_specific_settings").GetProperty("gecko").GetProperty("id").GetString(), "gecko id = host's Firefox ID");
        Eq("background.js", f.GetProperty("background").GetProperty("scripts")[0].GetString(), "event page script");
        Assert(!f.GetProperty("background").TryGetProperty("service_worker", out _), "no service worker (Firefox)");
        Assert(!f.TryGetProperty("key", out _), "no Chromium key");
        string Join(JsonElement e, string name) => string.Join(",", e.GetProperty(name).EnumerateArray().Select(x => x.GetString()).Order(StringComparer.Ordinal));
        // Firefox must not ask for more than it needs: downloads through the browser (relay.js) work in Chromium only, and it
        // gives open pages the new content script by itself.
        string[] chromiumOnly = ["alarms", "declarativeNetRequestWithHostAccess", "scripting"];
        Eq(string.Join(",", Join(c, "permissions").Split(',').Except(chromiumOnly)), Join(f, "permissions"), "same permissions, but for those only Chromium needs");
        Assert(chromiumOnly.All(p => Join(c, "permissions").Split(',').Contains(p)), "permissions only Chromium needs");
        Eq(Join(c, "host_permissions"), Join(f, "host_permissions"), "same host permissions");
        Eq(c.GetProperty("content_scripts").GetRawText(), f.GetProperty("content_scripts").GetRawText(), "same content scripts");
        Eq(c.GetProperty("content_security_policy").GetRawText(), f.GetProperty("content_security_policy").GetRawText(), "same CSP");
        Eq(c.GetProperty("version").GetString(), f.GetProperty("version").GetString(), "same base version");
    }

    private static void TestBridgeValidation()
    {
        var msg = """
        {"type":"download","interactive":true,"items":[
          {"url":"javascript:alert(1)"},
          {"url":"file:///C:/Windows/win.ini"},
          {"url":"https://example.com/a.zip","filename":"..\\..\\x.zip","size":123,"referrer":"javascript:x",
           "cookies":[{"name":"s","value":"v","domain":"example.com","hostOnly":true,"secure":true},{"name":"","domain":"x"}]},
          {"url":"http://example.org/b.iso"}
        ]}
        """;
        var m = (DownloadMessage)BridgeProtocol.Parse(Wrap(ExtensionInfo.Origin, msg), Allowed);
        Eq(2, m.Items.Count, "only http(s) items");
        Eq("https://example.com/a.zip", m.Items[0].Url, "url");
        Eq(null, m.Items[0].Referrer, "javascript referrer dropped");
        Eq(1, m.Items[0].Cookies!.Count, "invalid cookie dropped");
        Eq(123L, m.Items[0].SizeHint, "size");
        Assert(m.Interactive, "interactive");
        var threw = false;
        try { BridgeProtocol.Parse(Wrap(ExtensionInfo.Origin, "{\"type\":\"download\",\"items\":[{\"url\":\"ftp://x/y\"}]}"), Allowed); }
        catch (BridgeException) { threw = true; }
        Assert(threw, "no valid items → error");
        threw = false;
        try { BridgeProtocol.Parse(Encoding.UTF8.GetBytes("{not json"), Allowed); } catch (BridgeException) { threw = true; }
        Assert(threw, "bad json");
    }

    private static void TestBridgeVideo()
    {
        var v = (VideoMessage)BridgeProtocol.Parse(Wrap(ExtensionInfo.Origin,
            "{\"type\":\"video\",\"pageUrl\":\"https://www.youtube.com/watch?v=abc\",\"title\":\"T\",\"media\":[{\"url\":\"https://cdn/x.mp4\",\"mime\":\"video/mp4\",\"size\":10},{\"url\":\"data:x\"}]}"), Allowed);
        Eq("T", v.Title, "title");
        Eq(1, v.Media.Count, "media filtered");
        Assert(v.Referrer == null, "no referrer");
        var embed = (VideoMessage)BridgeProtocol.Parse(Wrap(ExtensionInfo.Origin,
            "{\"type\":\"video\",\"pageUrl\":\"https://player.example/embed/1\",\"referrer\":\"https://blog.example/post\"}"), Allowed);
        Eq("https://blog.example/post", embed.Referrer, "referrer of an embedded player");
        var bad = (VideoMessage)BridgeProtocol.Parse(Wrap(ExtensionInfo.Origin,
            "{\"type\":\"video\",\"pageUrl\":\"https://player.example/embed/1\",\"referrer\":\"javascript:alert(1)\"}"), Allowed);
        Assert(bad.Referrer == null, "non-http referrer dropped");
        Assert(!v.FromFeed && !v.Media[0].Clicked, "flags off by default");
        var feed = (VideoMessage)BridgeProtocol.Parse(Wrap(ExtensionInfo.Origin,
            "{\"type\":\"video\",\"pageUrl\":\"https://x.com/a/status/1\",\"feed\":true,\"media\":[{\"url\":\"https://cdn/x.mp4\",\"clicked\":true}]}"), Allowed);
        Assert(feed.FromFeed && feed.Media[0].Clicked, "feed and clicked video");
    }

    private static void TestNetscapeCookies()
    {
        var text = Cookies.ToNetscape([
            new CookieData { Name = "sid", Value = "v1", Domain = "www.instagram.com", Path = "/", HostOnly = true, Secure = true },
            new CookieData { Name = "auth", Value = "v2", Domain = ".x.com", Path = "/" },
            new CookieData { Name = "bad", Value = "a\tb", Domain = "x.com" },
            new CookieData { Name = "evil\nline", Value = "v", Domain = "x.com" },
        ], DateTimeOffset.FromUnixTimeSeconds(1900000000));
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Eq("# Netscape HTTP Cookie File", lines[0], "header");
        Eq("www.instagram.com\tFALSE\t/\tTRUE\t1900000000\tsid\tv1", lines[1], "host-only cookie");
        Eq(".x.com\tTRUE\t/\tFALSE\t1900000000\tauth\tv2", lines[2], "domain cookie");
        Eq(3, lines.Length, "cookies with tabs or line breaks are left out");
    }

    private static void TestDirectPlan()
    {
        const string two = """
            {"_type":"video","title":"T: x","filename":"C:\\Downloads\\T： x 1080p.webm","requested_formats":[
             {"url":"https://rr1.googlevideo.com/videoplayback?a=1","protocol":"https","ext":"mp4","filesize":1000,"vcodec":"avc1.640028","acodec":"none",
              "http_headers":{"User-Agent":"UA/1","Referer":"https://www.youtube.com/"},"downloader_options":{"http_chunk_size":10485760}},
             {"url":"https://rr1.googlevideo.com/videoplayback?a=2","protocol":"https","ext":"m4a","filesize_approx":200,"vcodec":"none","acodec":"mp4a.40.2"}]}
            """;
        var plan = YtDlpRunner.ParseDirectPlan(two, "mp4")!;
        Eq(2, plan.Streams.Count, "two streams");
        Eq("T： x 1080p.mp4", plan.FileName, "file name from yt-dlp, container extension");
        Assert(plan.Streams[0].HasVideo && !plan.Streams[0].HasAudio && plan.Streams[1].HasAudio, "video + audio");
        Eq(10485760L, plan.Streams[0].ChunkSize, "YouTube chunk size kept");
        Eq("UA/1", plan.Streams[0].UserAgent, "headers kept");
        Eq(200L, plan.Streams[1].Size, "approx size used");
        Assert(YtDlpRunner.ParseDirectPlan(two.Replace("\"protocol\":\"https\",\"ext\":\"mp4\"", "\"protocol\":\"m3u8_native\",\"ext\":\"mp4\""), "mp4") == null, "HLS stays with yt-dlp");
        Assert(YtDlpRunner.ParseDirectPlan(two.Replace("https://rr1.googlevideo.com/videoplayback?a=1", "file:///C:/x"), "mp4") == null, "only http(s) URLs");
        Assert(YtDlpRunner.ParseDirectPlan("{\"_type\":\"playlist\",\"entries\":[]}", "mp4") == null, "playlists stay with yt-dlp");
        Assert(YtDlpRunner.ParseDirectPlan("{\"is_live\":true,\"url\":\"https://x/y.mp4\",\"protocol\":\"https\"}", "mp4") == null, "live streams stay with yt-dlp");
        var single = YtDlpRunner.ParseDirectPlan("{\"title\":\"Clip\",\"url\":\"https://cdn.example/clip.mp4\",\"protocol\":\"https\",\"ext\":\"mp4\",\"vcodec\":\"avc1\",\"acodec\":\"mp4a\"}", "mkv")!;
        Eq(1, single.Streams.Count, "progressive: one stream");
        Eq("Clip.mp4", single.FileName, "single stream keeps its own extension");
    }

    private static void TestReusableAnswer()
    {
        const string hls = """{"_type":"video","webpage_url":"https://a.example/v","formats":[],"protocol":"m3u8_native","url":"https://a.example/x.m3u8"}""";
        Eq((true, true), YtDlpRunner.DescribeInfo(hls), "HLS: reusable, in pieces");
        Eq((false, true), YtDlpRunner.DescribeInfo(hls.Replace("\"_type\"", "\"is_live\":true,\"_type\"")), "live: its addresses go stale");
        Eq((false, false), YtDlpRunner.DescribeInfo("""{"_type":"playlist","entries":[]}"""), "playlist: its entries are not taken from the file");
        Eq((true, true), YtDlpRunner.DescribeInfo(hls.Replace("\"m3u8_native\"", "\"https\",\"requested_formats\":[{\"protocol\":\"https\"},{\"protocol\":\"http_dash_segments\"}]")), "DASH picture or sound");
    }

    private static void TestVideoErrors()
    {
        // Messages of the real yt-dlp (2026.12.12), from its source.
        foreach (var (code, message) in new[]
        {
            ("network", "ERROR: [generic] Unable to download webpage: [Errno 11001] getaddrinfo failed (caused by TransportError('[Errno 11001] getaddrinfo failed'))"),
            ("network", "ERROR: [vimeo] 1: Unable to download JSON metadata: [WinError 10054] Varolan bir bağlantı uzaktaki bir ana bilgisayar tarafından zorla kapatıldı (caused by TransportError(...))"),
            ("network", "ERROR: unable to download video data: [WinError 10060] Bağlanılan uygun olarak belli bir süre içinde yanıt vermediğinden bir bağlantı kurulamadı"),
            ("network", "ERROR: [generic] Unable to download webpage: [SSL: CERTIFICATE_VERIFY_FAILED] certificate verify failed: Hostname mismatch (_ssl.c:1007) (caused by CertificateVerifyError(...))"),
            ("network", "ERROR: [generic] Unable to download webpage: The read operation timed out (caused by TransportError('The read operation timed out'))"),
            (VideoErrors.Geo, "ERROR: [site] 1: This video is not available from your location due to geo restriction"),
            (VideoErrors.Geo, "ERROR: [youtube] abc: Video unavailable. The uploader has not made this video available in your country"),
            (VideoErrors.Geo, "ERROR: [site] 1: Unable to download webpage: HTTP Error 451: Unavailable For Legal Reasons (caused by <HTTPError 451: Unavailable For Legal Reasons>)"),
            ("unknown:drm", "ERROR: [site] 1: This video is DRM protected"),
            (VideoErrors.Login, "ERROR: [youtube] abc: Sign in to confirm you’re not a bot. Use --cookies-from-browser or --cookies for the authentication."),
            (VideoErrors.Login, "ERROR: [Instagram] abc: Requested content is not available, rate-limit reached or login required. Use --cookies, --cookies-from-browser, --username and --password"),
            (VideoErrors.Login, "ERROR: [site] 1: This video is only available for registered users. Use --cookies"),
            (VideoErrors.Refused, "ERROR: [generic] Got HTTP Error 403 caused by Cloudflare anti-bot challenge; try again with  --extractor-args \"generic:impersonate\""),
            (VideoErrors.Refused, "ERROR: unable to download video data: HTTP Error 403: Forbidden"),
            (VideoErrors.Gone, "ERROR: [generic] Unable to download webpage: HTTP Error 404: Not Found (caused by <HTTPError 404: Not Found>)"),
            (VideoErrors.Gone, "ERROR: [youtube] abc: Video unavailable. This video has been removed by the uploader"),
            ("http:429", "ERROR: [site] 1: Unable to download webpage: HTTP Error 429: Too Many Requests (caused by <HTTPError 429: Too Many Requests>)"),
            ("http:503", "ERROR: [site] 1: Unable to download webpage: HTTP Error 503: Service Unavailable"),
            (VideoErrors.Unsupported, "ERROR: Unsupported URL: https://example.org/page"),
            (VideoErrors.Unsupported, "ERROR: [generic] page: No video formats found!; please report this issue on  https://github.com/yt-dlp/yt-dlp/issues?q= , filling out the appropriate issue template."),
            (VideoErrors.Unsupported, "ERROR: [twitter] 1: No video could be found in this tweet"),
            ("unknown:[youtube] abc: Requested format is not available. Use --list-formats for a list of available formats", "ERROR: [youtube] abc: Requested format is not available. Use --list-formats for a list of available formats"),
            ("unknown:[site] 1: An odd thing happened", "ERROR: [site] 1: An odd thing happened; please report this issue on  https://github.com/yt-dlp/yt-dlp/issues?q= , filling out the appropriate issue template. Confirm you are on the latest version using  yt-dlp -U"),
        })
            Eq(code, VideoErrors.Read(message).ErrorCode, message);

        bool Again(string message) => VideoErrors.WorthAnotherTry(VideoErrors.Read(message));
        Assert(Again("ERROR: Unsupported URL: https://a.example") && Again("ERROR: HTTP Error 403: Forbidden") && Again("ERROR: login required") && Again("ERROR: something new"), "another way to ask may help");
        Assert(!Again("ERROR: timed out") && !Again("ERROR: This video is DRM protected") && !Again("ERROR: not available in your country"), "nothing else to try");
        Assert(!VideoErrors.WorthAnotherTry(DownloadOutcome.Done) && !VideoErrors.WorthAnotherTry(DownloadOutcome.Stopped) && !VideoErrors.WorthAnotherTry(DownloadOutcome.Fail(DownloadErrorKind.DiskFull)), "finished, stopped, disk full");
        Assert(DownloadManager.IsTransientError(VideoErrors.Read("ERROR: timed out").ErrorCode) && DownloadManager.IsTransientError(VideoErrors.Read("ERROR: HTTP Error 503: x").ErrorCode), "retried automatically");
        Assert(!VideoErrors.ForLog("ERROR: Unsupported URL: https://a.example/p?token=secret").Contains("secret"), "log without queries");
    }

    private static void TestFoundMedia()
    {
        static VideoMessage Page(bool feed, params MediaLink[] media) => new("https://a.example/v", null, [.. media], null, null, null, feed);
        var ad = new MediaLink("https://ads.example/spot.mp4", "video/mp4", 5_000_000, null);
        var master = new MediaLink("https://cdn.example/hls/master.m3u8?t=1", null, -1, null);
        var quality = new MediaLink("https://cdn.example/hls/720.m3u8", "application/vnd.apple.mpegurl", -1, null);
        var clicked = new MediaLink("https://cdn.example/clip.mp4", "video/mp4", -1, null, Clicked: true);
        Eq(clicked.Url, FoundMedia.StreamFor(Page(false, master, clicked)), "the clicked video's own file");
        Eq(clicked.Url, FoundMedia.StreamFor(Page(true, master, clicked)), "in a feed too");
        Eq(master.Url, FoundMedia.StreamFor(Page(false, ad, master, quality)), "else the first playlist: the list of all qualities");
        Eq(null, FoundMedia.StreamFor(Page(true, ad, master)), "feed: could be the neighbour's");
        Eq(null, FoundMedia.StreamFor(Page(false, ad)), "a file nobody clicked is a guess");
        Assert(FoundMedia.IsPlaylist("https://a.example/x", "application/dash+xml") && FoundMedia.IsPlaylist("https://a.example/m.MPD?x=1") && !FoundMedia.IsPlaylist("https://a.example/v.mp4", "video/mp4"), "playlist by type or name");
    }

    private static void TestUpdater()
    {
        Assert(PDM.Core.Update.UpdateClient.IsNewer("1.1.12", "1.0.0"), "1.1.12 > 1.0.0");
        Assert(PDM.Core.Update.UpdateClient.IsNewer("v1.1.12", "1.1.9"), "numeric, not text, comparison");
        Assert(!PDM.Core.Update.UpdateClient.IsNewer("1.1.9", "1.1.12"), "older is not newer");
        Assert(!PDM.Core.Update.UpdateClient.IsNewer("garbage", "1.0.0"), "bad version ignored");
        const string api = "https://api.github.com/repos/Maetorn/pdm-download-manager/releases/assets/";
        var json = "{\"tag_name\":\"v1.1.20\",\"draft\":false,\"body\":\"notes\",\"assets\":[" +
                   "{\"name\":\"PDM.exe\",\"url\":\"" + api + "1\",\"size\":75000000}," +
                   "{\"name\":\"PDM.exe.sha256\",\"url\":\"" + api + "2\",\"size\":75}]}";
        var info = PDM.Core.Update.UpdateClient.ParseRelease(json)!;
        Eq("1.1.20", info.Version, "version from tag");
        Eq(api + "1", info.ExeAssetUrl, "exe asset");
        Eq(api + "2", info.ShaAssetUrl, "sha asset");
        Eq(75000000L, info.Size, "size");
        var foreign = json.Replace(api + "1", "https://evil.example/PDM.exe");
        Assert(PDM.Core.Update.UpdateClient.ParseRelease(foreign) == null, "asset outside this repository's API is refused");
        Assert(PDM.Core.Update.UpdateClient.ParseRelease(json.Replace("\"draft\":false", "\"draft\":true")) == null, "drafts ignored");
        Assert(PDM.Core.Update.UpdateClient.ParseRelease("{\"tag_name\":\"v1.1.20\",\"assets\":[]}") == null, "no assets → no update");
        var hash = new string('a', 64);
        Eq(hash, PDM.Core.Update.UpdateClient.ParseSha256(hash.ToUpperInvariant() + "  PDM.exe\n"), "sha256sum format");
        Assert(PDM.Core.Update.UpdateClient.ParseSha256("not a hash") == null, "bad checksum refused");
        Assert(!string.IsNullOrEmpty(AppPaths.Version) && Version.TryParse(AppPaths.Version, out _), "AppPaths.Version is a version: " + AppPaths.Version);
    }

    private static void TestYtDlpFormat()
    {
        var mp4 = YtDlpRunner.FormatFor(1080, "mp4").Split('/');
        Assert(mp4[0].Contains("[height<=1080]") && mp4[0].Contains("[vcodec^=avc]") && mp4[0].Contains("[acodec^=mp4a]"), "first choice H.264 + AAC: " + mp4[0]);
        Assert(mp4.Take(mp4.Length - 3).All(p => !p.Contains("av01") || p.Contains("!^=av01")), "AV1 only as a last resort");
        var uhd = YtDlpRunner.FormatFor(2160, "mp4");
        Assert(!uhd.Contains("vcodec^=avc"), "above 1080p no H.264 restriction (sites only have VP9/AV1 there)");
        Assert(uhd.StartsWith("bv*[height<=2160][vcodec!^=av01]"), "4K: non-AV1 first: " + uhd);
        Eq("bv*[height<=720]+ba/b[height<=720]/bv*+ba/b", YtDlpRunner.FormatFor(720, "mkv"), "mkv takes the best streams");
        Assert(YtDlpRunner.FormatFor(null, "mp4").EndsWith("bv*+ba/b"), "always ends with a catch-all");
    }

    private static void TestYtDlpArgs()
    {
        var tools = new ToolManager(Path.Combine(_work, "tools"));
        var r = new YtDlpRunner(tools, "https://www.youtube.com/watch?v=x&list=y", "C:\\Downloads", new VideoOptions { Format = YtDlpRunner.FormatFor(1080) }, "https://www.youtube.com/");
        var a = r.BuildArguments();
        Eq("--ignore-config", a[0], "ignore config first");
        Eq("--", a[^2], "-- before URL");
        Eq("https://www.youtube.com/watch?v=x&list=y", a[^1], "url last");
        Assert(a.Contains("--no-playlist"), "no playlist by default");
        Eq(YtDlpRunner.FormatFor(1080), a[a.IndexOf("-f") + 1], "format passed after -f");
        Assert(!a.Contains("--exec"), "no exec");
        // --print would make yt-dlp quiet (no progress); the final path goes to a file instead.
        Assert(!a.Contains("--print") && a.Contains("--print-to-file"), "path via --print-to-file, progress stays on");
        Assert(a[a.IndexOf("-o") + 1].Contains("%(height& {}p|)s"), "quality in the file name, so two qualities do not collide");
        var audio = new YtDlpRunner(tools, "https://www.youtube.com/watch?v=x", "C:\\Downloads", new VideoOptions { AudioOnly = true }, null).BuildArguments();
        Assert(!audio[audio.IndexOf("-o") + 1].Contains("height"), "no quality suffix for audio");
        var other = new YtDlpRunner(tools, "https://www.youtube.com/watch?v=x", "C:\\Downloads", new VideoOptions { Format = YtDlpRunner.FormatFor(720) }, null).BuildArguments();
        Assert(a[a.IndexOf("--paths") + 1] != other[other.IndexOf("--paths") + 1], "each quality has its own temp folder");
        Assert(!a.Contains("--js-runtimes"), "no Deno installed → yt-dlp's own default");

        // With Deno installed it is handed to yt-dlp by full path, before the "--" that ends the options.
        var withDenoDir = Path.Combine(_work, "tools-deno");
        Directory.CreateDirectory(withDenoDir);
        File.WriteAllText(Path.Combine(withDenoDir, "deno.exe"), "");
        var d = new YtDlpRunner(new ToolManager(withDenoDir), "https://www.youtube.com/watch?v=x", "C:\\Downloads", new VideoOptions(), null).BuildArguments();
        var i = d.IndexOf("--js-runtimes");
        Assert(i > 0 && i < d.IndexOf("--"), "js runtime before --");
        Eq("deno:" + Path.Combine(withDenoDir, "deno.exe"), d[i + 1], "deno path");
    }

    private static void TestYtDlpInfo()
    {
        var json = """
        {"title":"Test video","duration":61.5,"extractor_key":"Youtube","formats":[
          {"format_id":"140","vcodec":"none","acodec":"mp4a.40.2","filesize":1000},
          {"format_id":"137","vcodec":"avc1","acodec":"none","height":1080,"filesize":50000},
          {"format_id":"136","vcodec":"avc1","acodec":"none","height":720,"filesize_approx":20000.5},
          {"format_id":"313","vcodec":"vp9","acodec":"none","height":2160},
          {"format_id":"sb0","vcodec":"none","acodec":"none"}]}
        """;
        var info = YtDlpRunner.ParseInfo(json);
        Eq("Test video", info.Title, "title");
        Eq("2160,1080,720", string.Join(",", info.Heights), "heights desc");
        Eq(51000L, info.ApproxSizes[1080], "size incl. audio");
        Assert(info.HasAudio, "audio");
    }

    private static void TestBatchPattern()
    {
        Assert(!BatchPattern.HasPattern("https://a/b.zip"), "no pattern");
        Assert(BatchPattern.HasPattern("https://a/[1-3].zip"), "has pattern");
        Eq("https://a/img001.jpg|https://a/img002.jpg|https://a/img003.jpg",
            string.Join("|", BatchPattern.Expand("https://a/img[001-003].jpg")), "zero padded");
        Eq("x8x|x9x|x10x", string.Join("|", BatchPattern.Expand("x[8-10]x")), "no padding");
        Eq("pa|pb|pc", string.Join("|", BatchPattern.Expand("p[a-c]")), "letters");
        Eq("3|2|1", string.Join("|", BatchPattern.Expand("[3-1]")), "descending");
        Eq("a1|a2|b1|b2", string.Join("|", BatchPattern.Expand("[a-b][1-2]")), "two ranges");
        Eq(5, BatchPattern.Expand("f[1-1000]", max: 5).Count, "capped");
        Eq("[x]", string.Join("|", BatchPattern.Expand("[x]")), "not a range");
    }

    private static void TestTransientErrors()
    {
        foreach (var code in new[] { "network", "http:429", "http:503", "http:504" })
            Assert(DownloadManager.IsTransientError(code), code);
        foreach (var code in new[] { "http:404", "http:403", "disk", "hash", null, "" })
            Assert(!DownloadManager.IsTransientError(code), code ?? "null");
    }

    private static void TestDiskSpace()
    {
        var free = DiskSpace.FreeBytes(_work);
        Assert(free > 0, "free bytes known for temp folder");
        Assert(DiskSpace.HasRoomFor(_work, 1024), "1 KB fits");
        Assert(DiskSpace.HasRoomFor(_work, 0), "unknown size fits");
        Assert(!DiskSpace.HasRoomFor(_work, free), "free space minus reserve does not");
        Eq(0x70, DiskSpace.NotEnoughSpace().HResult & 0xFFFF, "ERROR_DISK_FULL code (engine reports it as disk full)");
    }

    private static void TestSettingsMigration()
    {
        var json = """{"useCategoryFolders": false, "schedulerEnabled": true, "schedulerStartAt": "2030-01-01T02:00:00", "postQueueAction": "Sleep"}""";
        var s = JsonSerializer.Deserialize(json, PdmJson.Default.AppSettings)!;
        s.Normalize();
        Assert(s.UseCategoryFolders, "category folders turned on");
        Eq(QueueInfo.MainId, s.Queues[0].Id, "main queue first");
        Assert(s.Queues[0].ScheduleEnabled, "schedule moved");
        Eq(new DateTime(2030, 1, 1, 2, 0, 0), s.Queues[0].StartAt, "start time moved");
        Eq(PostQueueAction.Sleep, s.Queues[0].PostAction, "post action moved");
        var written = JsonSerializer.Serialize(s, PdmJson.Default.AppSettings);
        Assert(!written.Contains("schedulerEnabled") && !written.Contains("schedulerStartAt") && !written.Contains("postQueueAction"), "old scheduler fields not written again");
        // Once migrated, a user's choice to turn category folders off sticks.
        var again = JsonSerializer.Deserialize(written.Replace("\"useCategoryFolders\": true", "\"useCategoryFolders\": false"), PdmJson.Default.AppSettings)!;
        again.Normalize();
        Assert(!again.UseCategoryFolders, "category folders stay off after migration");
        Eq(1, again.Queues.Count, "no second main queue");
        // A fresh settings object gets the main queue too.
        var fresh = new AppSettings();
        fresh.Normalize();
        Eq(1, fresh.Queues.Count, "fresh: main queue");
        Assert(fresh.Queues[0].RunsOn(DayOfWeek.Sunday), "no days = every day");
    }

    private static void TestQueueIds()
    {
        var old = JsonSerializer.Deserialize("""[{"url":"https://a/1","inQueue":true},{"url":"https://a/2","inQueue":false}]""", PdmJson.Default.ListDownloadItem)!;
        Eq(QueueInfo.MainId, old[0].QueueId, "old inQueue → main");
        Eq(null, old[1].QueueId, "not queued");
        var item = new DownloadItem { Url = "https://a/3", QueueId = "q1" };
        var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(new List<DownloadItem> { item }, PdmJson.Default.ListDownloadItem), PdmJson.Default.ListDownloadItem)!;
        Eq("q1", back[0].QueueId, "queue id round trip");
        Assert(back[0].InQueue, "in a queue");
        back[0].InQueue = false;
        Eq(null, back[0].QueueId, "removed from queue");
    }

    private static void TestZipExtract()
    {
        var dir = Path.Combine(_work, "zip");
        Directory.CreateDirectory(dir);
        var zip = Path.Combine(dir, "paket.zip");
        using (var z = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(z.CreateEntry("a.txt").Open())) w.Write("hello");
            using (var w = new StreamWriter(z.CreateEntry("sub/b.txt").Open())) w.Write("world");
            z.CreateEntry("empty/");
        }
        Assert(Archives.IsArchive("paket.zip") && Archives.IsArchive("x.tar.gz") && Archives.IsArchive("x.part1.rar") && !Archives.IsArchive("x.part2.rar") && !Archives.IsArchive("x.exe"), "IsArchive");
        var folder = Archives.ExtractAsync(zip).GetAwaiter().GetResult();
        Eq(Path.Combine(dir, "paket"), folder, "target folder");
        Eq("hello", File.ReadAllText(Path.Combine(folder, "a.txt")), "a.txt");
        Eq("world", File.ReadAllText(Path.Combine(folder, "sub", "b.txt")), "sub/b.txt");
        Assert(Directory.Exists(Path.Combine(folder, "empty")), "empty folder");
        Eq(Path.Combine(dir, "paket (1)"), Archives.TargetFolder(zip), "second extraction gets a new folder");

        var evil = Path.Combine(dir, "evil.zip");
        using (var z = System.IO.Compression.ZipFile.Open(evil, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(z.CreateEntry("ok.txt").Open())) w.Write("ok");
            using (var w = new StreamWriter(z.CreateEntry("../escaped.txt").Open())) w.Write("bad");
        }
        var threw = false;
        try { Archives.ExtractAsync(evil).GetAwaiter().GetResult(); } catch (InvalidDataException) { threw = true; }
        Assert(threw, "'..' entry refused");
        Assert(!File.Exists(Path.Combine(dir, "escaped.txt")) && !File.Exists(Path.Combine(_work, "escaped.txt")), "nothing written outside");
        Assert(!Directory.Exists(Path.Combine(dir, "evil")), "half-made folder removed");
    }

    private static async Task TestTarExtract()
    {
        if (!File.Exists(Archives.TarPath)) { throw new SkippedException("no tar at " + Archives.TarPath); }
        var dir = Path.Combine(_work, "tar");
        var src = Path.Combine(dir, "src");
        Directory.CreateDirectory(Path.Combine(src, "inner"));
        File.WriteAllText(Path.Combine(src, "inner", "c.txt"), "tarred");
        var tgz = Path.Combine(dir, "arsiv.tar.gz");
        using (var fs = File.Create(tgz))
        using (var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionLevel.Fastest))
            System.Formats.Tar.TarFile.CreateFromDirectory(src, gz, includeBaseDirectory: false);
        var folder = await Archives.ExtractAsync(tgz);
        Eq(Path.Combine(dir, "arsiv"), folder, "target folder (.tar.gz stripped)");
        Eq("tarred", File.ReadAllText(Path.Combine(folder, "inner", "c.txt")), "content");
    }

    private static void TestHistory()
    {
        var h = new History();
        h.Clear(entries: true, stats: true);
        var at = new DateTime(2026, 10, 27, 12, 0, 0);
        h.Record(new DownloadItem { Url = "https://a/1.zip", FileName = "1.zip", Folder = "C:\\d", TotalBytes = 1000, CompletedAt = at });
        h.Record(new DownloadItem { Url = "https://a/2.zip", FileName = "2.zip", Folder = "C:\\d", TotalBytes = 500, CompletedAt = at.AddDays(-1) });
        var snap = h.Snapshot();
        Eq(2, snap.TotalFiles, "files");
        Eq(1500L, snap.TotalBytes, "bytes");
        Eq(1000L, snap.Days["2026-10-27"].Bytes, "per day");
        Eq("2.zip", snap.Entries[0].FileName, "newest first");
        h.Flush();
        var loaded = new History().Snapshot();
        Eq(2, loaded.Entries.Count, "reloaded entries");
        Eq(1500L, loaded.TotalBytes, "reloaded totals");
        h.Clear(entries: true, stats: false);
        Eq(0, h.Snapshot().Entries.Count, "cleared list");
        Eq(1500L, h.Snapshot().TotalBytes, "totals kept");
        h.Flush();
    }

    private static void TestListTransfer()
    {
        var items = new List<DownloadItem>
        {
            new() { Url = "https://a/file.zip", FileName = "file.zip", Referrer = "https://a/" },
            new() { Url = "https://www.youtube.com/watch?v=x", FileName = "Video", Kind = DownloadKind.Video, Video = new VideoOptions { Format = "bv*+ba/b", Container = "mp4" } },
        };
        var parsed = ListTransfer.Parse(ListTransfer.ToJson(items));
        Eq(2, parsed.Count, "json entries");
        Eq("file.zip", parsed[0].FileName, "name");
        Eq(DownloadKind.Video, parsed[1].Kind, "kind");
        Eq("mp4", parsed[1].Video?.Container, "video options");
        Eq("https://a/file.zip\r\nhttps://www.youtube.com/watch?v=x\r\n", ListTransfer.ToText(items), "text export");

        var text = "Notlar:\nhttps://x.com/a.zip, ve (https://x.com/b.pdf).\nftp://x.com/c\njavascript:alert(1)\nhttps://x.com/a.zip\n";
        var links = ListTransfer.Parse(text).Select(e => e.Url).ToList();
        Eq("https://x.com/a.zip|https://x.com/b.pdf", string.Join("|", links), "links from text");

        var bad = ListTransfer.Parse("""[{"url":"file:///C:/x"},{"url":"https://ok/1","fileName":"../../evil.exe","referrer":"javascript:x"}]""");
        Eq(1, bad.Count, "only http(s)");
        Eq("evil.exe", bad[0].FileName, "name sanitized");
        Eq(null, bad[0].Referrer, "bad referrer dropped");
    }

    private static void TestProxyParse()
    {
        Eq("http://127.0.0.1:8080/", NetConfig.ParseProxy("127.0.0.1:8080")?.ToString(), "host:port");
        Eq("http://proxy.local:3128/", NetConfig.ParseProxy(" http://proxy.local:3128 ")?.ToString(), "http url");
        Eq("socks5://127.0.0.1:1080/", NetConfig.ParseProxy("socks5://127.0.0.1:1080")?.ToString().TrimEnd('/') + "/", "socks5");
        foreach (var bad in new[] { "", "proxy.local", "http://proxy.local", "ftp://x:21", "http://u:p@x:8080", "http://x:8080/path", "x:99999", "javascript:alert(1)" })
            Assert(NetConfig.ParseProxy(bad) == null, "refused: " + bad);
        Eq("example.com", NetConfig.NormalizeHost(" https://Example.com/path "), "host from url");
        Eq("example.com", NetConfig.NormalizeHost(".example.com"), "leading dot");
    }

    private static void TestExtractLinks()
    {
        var page = new Uri("https://site.test/dir/index.html");
        var html = """
            <a href="a.zip">1</a><A HREF='/b.pdf'>2</A><a href=c.mp3>3</a><a href="#x">4</a><a href="javascript:void(0)">5</a>
            <a href="get?id=1&amp;n=2">6</a><img src="//cdn.test/i.jpg"><a href="mailto:x@y">7</a><a href="d.zip#frag">8</a>
            """;
        var links = SiteGrabber.ExtractLinks(html, page).Select(u => u.AbsoluteUri).ToList();
        Eq("https://site.test/dir/a.zip|https://site.test/b.pdf|https://site.test/dir/c.mp3|https://site.test/dir/get?id=1&n=2|https://cdn.test/i.jpg|https://site.test/dir/d.zip",
            string.Join("|", links), "links");
        var withBase = SiteGrabber.ExtractLinks("""<base href="https://files.test/x/"><a href="e.zip">e</a>""", page).Select(u => u.AbsoluteUri).ToList();
        Eq("https://files.test/x/e.zip", string.Join("|", withBase), "base href");
    }

    private static void TestConvertPlan()
    {
        const string webm = """
            Input #0, matroska,webm, from 'x.webm':
              Duration: 00:01:02.50, start: 0.000000, bitrate: 900 kb/s
              Stream #0:0(eng): Video: vp9 (Profile 0), yuv420p(tv), 1920x1080, 25 fps
              Stream #0:1(eng): Audio: opus, 48000 Hz, stereo, fltp (default)
            """;
        var info = MediaConverter.ParseInfo(webm);
        Eq("vp9", info.Video, "video codec");
        Eq("opus", info.Audio, "audio codec");
        Eq(TimeSpan.FromSeconds(62.5), info.Duration, "duration");
        var mp4 = string.Join(" ", MediaConverter.CodecArguments(info, ConvertTarget.Mp4)!);
        Assert(mp4.Contains("-c:v libx264") && mp4.Contains("-c:a aac") && mp4.Contains("+faststart"), "vp9/opus → h264/aac: " + mp4);
        var mp3 = string.Join(" ", MediaConverter.CodecArguments(info, ConvertTarget.Mp3)!);
        Assert(mp3.Contains("-vn") && mp3.Contains("libmp3lame"), "→ mp3: " + mp3);

        var h264 = MediaConverter.ParseInfo("  Stream #0:0[0x1](und): Video: h264 (High) (avc1 / 0x31637661), yuv420p\n  Stream #0:1[0x2](und): Audio: aac (LC) (mp4a / 0x6134706D), 44100 Hz");
        var copy = string.Join(" ", MediaConverter.CodecArguments(h264, ConvertTarget.Mp4)!);
        Assert(copy.Contains("-c:v copy") && copy.Contains("-c:a copy"), "h264/aac copied: " + copy);

        var song = MediaConverter.ParseInfo("  Stream #0:0: Audio: mp3, 44100 Hz, stereo\n  Stream #0:1: Video: mjpeg (Baseline), yuvj420p, 500x500, 90k tbr (attached pic)");
        Eq(null, song.Video, "cover picture is not a video");
        Assert(MediaConverter.CodecArguments(song, ConvertTarget.Mp4) == null, "no mp4 from a song");
        Assert(string.Join(" ", MediaConverter.CodecArguments(song, ConvertTarget.Mp3)!).Contains("-c:a copy"), "mp3 stays mp3 (copied)");
    }

    private static void TestSecurityHelpers()
    {
        foreach (var n in new[] { "a.msc", "b.chm", "c.library-ms", "d.settingcontent-ms", "invoice.pdf.lnk", "x.appinstaller", "y.xll", "z.EXE" })
            Assert(FileCategories.IsExecutable(n), "warned: " + n);
        foreach (var n in new[] { "a.pdf", "b.zip", "c.mp4", "d.txt" })
            Assert(!FileCategories.IsExecutable(n), "not warned: " + n);
        var err = "ERROR: Unable to download https://cdn.example.com/v.mp4?token=SECRET123&sig=abc (caused by https://x.com/a?k=SECRET456)";
        var red = FileNames.RedactUrlsIn(err);
        Assert(!red.Contains("SECRET") && red.Contains("https://cdn.example.com/v.mp4?…") && red.StartsWith("ERROR: Unable", StringComparison.Ordinal), "redacted: " + red);
        if (OperatingSystem.IsWindows())
        {
            var flags = Hardening.ImageLoadFlags();
            Eq(Hardening.NoRemoteImages | Hardening.NoLowMandatoryLabelImages | Hardening.PreferSystem32Images, flags & 7, "image load policy in force");
        }
    }

    private static async Task TestToolJob()
    {
        if (!OperatingSystem.IsWindows()) { throw new SkippedException("job objects: Windows only"); }
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        // cmd waits for input, so the job is in place before it tries to start whoami.exe.
        async Task<int> RunCmd(bool contained)
        {
            var psi = new ProcessStartInfo(cmd, "/q") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            using var job = contained ? ToolJob.Contain(p, singleProcess: true) : null;
            if (contained)
            {
                Assert(job != null, "job created");
                Assert(job!.Holds(p, out var limit), "process is in the job");
                Eq(1u, limit, "one process at most");
            }
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            await p.StandardInput.WriteLineAsync(Path.Combine(Environment.SystemDirectory, "whoami.exe"));
            await p.StandardInput.WriteLineAsync("exit %errorlevel%");
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            return p.ExitCode;
        }
        Eq(0, await RunCmd(contained: false), "without the job whoami runs");
        Assert(await RunCmd(contained: true) != 0, "inside the job no other program can start");

        // Closing the job ends the tool (and anything it started).
        var ping = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 60 127.0.0.1") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!;
        _ = ping.StandardOutput.ReadToEndAsync();
        var j = ToolJob.Contain(ping, singleProcess: false)!;
        j.Dispose();
        await ping.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert(ping.HasExited, "tool ended with its job");
    }

    private static void TestFindHash()
    {
        var sums = "aaaa  x\n" + new string('b', 64) + "  yt-dlp.exe\n" + new string('c', 64) + " *yt-dlp_x86.exe\n";
        Eq(new string('b', 64), ToolManager.FindHash(sums, "yt-dlp.exe"), "exact name");
        Eq(null, ToolManager.FindHash(sums, "missing.exe"), "missing");
        // Deno's Windows checksum file as published for v2.9.8 (PowerShell Get-FileHash | Format-List, CRLF).
        var deno = "\r\nAlgorithm : SHA256\r\nHash      : CBA84B26E0DF5AE7F74FC66B86A95B866872A86292EBD84FA1E959927EDD93BF\r\n" +
                   "Path      : C:\\a\\deno\\deno\\target\\release\\deno-x86_64-pc-windows-msvc.zip\r\n\r\n";
        Eq("cba84b26e0df5ae7f74fc66b86a95b866872a86292ebd84fa1e959927edd93bf", ToolManager.FindHash(deno, "deno-x86_64-pc-windows-msvc.zip"), "Deno PowerShell format");
        Eq(null, ToolManager.FindHash(deno, "denort-x86_64-pc-windows-msvc.zip"), "hash of another file is refused");
        Eq("2.9.8", ToolManager.ParseDenoVersion("deno 2.9.8 (stable, release, x86_64-pc-windows-msvc)\nv8 14.2\ntypescript 5.9.2\n"), "deno --version");
        Eq(null, ToolManager.ParseDenoVersion("something else"), "not deno");
    }

    private static void TestCookieContainer()
    {
        var c = Cookies.Build([new CookieData { Name = "a", Value = "1", Domain = "example.com", HostOnly = true, Path = "/" },
                               new CookieData { Name = "b", Value = "x,y;z", Domain = ".example.com", Path = "/" }])!;
        var h1 = c.GetCookieHeader(new Uri("https://example.com/f"));
        var h2 = c.GetCookieHeader(new Uri("https://cdn.example.com/f"));
        var h3 = c.GetCookieHeader(new Uri("https://evil.com/f"));
        Assert(h1.Contains("a=1") && h1.Contains("b="), "host gets both: " + h1);
        Assert(!h2.Contains("a=1") && h2.Contains("b="), "subdomain gets only domain cookie: " + h2);
        Eq("", h3, "other site gets nothing");
    }

    // ------------------------------------------------------------------ engine tests

    private static async Task<(DownloadOutcome outcome, string path, HttpDownloader dl)> Download(string url, int connections = 8,
        DownloadJob? job = null, Func<HttpDownloader, Task>? during = null, CancellationToken ct = default, SpeedLimiter? limiter = null, long maxRequestBytes = 0,
        SpeedLimiter? ownLimiter = null, long closePieces = 0)
    {
        var path = Path.Combine(_work, Guid.NewGuid().ToString("N") + ".bin");
        job ??= new DownloadJob { Url = new Uri(url) };
        var options = new EngineOptions { Connections = connections, MaxRetries = 8, RetryDelayScale = 0.05, StallTimeout = TimeSpan.FromSeconds(10), MaxRequestBytes = maxRequestBytes };
        if (closePieces > 0) (options.KeepWritesClose, options.ClosePieceBytes) = (true, closePieces);
        var dl = new HttpDownloader(job, options, new[] { ownLimiter, limiter }.OfType<SpeedLimiter>().ToArray());
        dl.ResolveTempPath = _ => path;
        var run = dl.RunAsync(ct);
        if (during != null) await during(dl);
        var outcome = await run;
        return (outcome, job.TempPath ?? path, dl);
    }

    private static string Sha(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static async Task TestParallel()
    {
        // "slow" paces the server (64 KB per 20 ms per connection), so the transfers really overlap even on a
        // very fast machine; unpaced, 8 MB pieces over loopback can finish before the next connection starts.
        const long size = 24L * 1024 * 1024 + 12345;
        var maxWorkers = 0;
        var (o, path, dl) = await Download($"{_srv.Base}/file/{size}?mode=slow", 8, during: async d =>
        {
            for (var i = 0; i < 100 && maxWorkers < 8; i++) { maxWorkers = Math.Max(maxWorkers, d.ActiveWorkers); await Task.Delay(20); }
        });
        Assert(o.Completed, "completed: " + o);
        Eq(size, new FileInfo(path).Length, "size");
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
        // Sampling the client can miss the peak on a fast machine (64 MB over loopback takes ~1 s), so the server's
        // own count of simultaneous transfers counts too.
        Assert(Math.Max(maxWorkers, _srv.MaxConcurrent) >= 4, $"used parallel connections (client max {maxWorkers}, server max {_srv.MaxConcurrent})");
        // On loopback the server can push several MB into socket buffers before a shortened segment's
        // connection is closed; those bytes count as "served" but are discarded. Real links waste far less.
        Assert(_srv.BytesServed < size * 1.15, $"no large re-download ({_srv.BytesServed})");
        Assert((File.GetAttributes(path) & FileAttributes.SparseFile) == 0, "not left as a sparse file");
    }

    private static async Task TestClosePieces()
    {
        const long size = 24L * 1024 * 1024 + 999, piece = 1024 * 1024;
        long widest = 0;
        var workers = 0;
        var (o, path, _) = await Download($"{_srv.Base}/file/{size}?mode=slow", 4, closePieces: piece, during: async d =>
        {
            while (d.TotalBytes < 0 || d.Downloaded < size)
            {
                // Distance between the first missing byte and the furthest byte written.
                var parts = d.SnapshotSegments();
                var missing = parts.Where(p => p.Position <= p.End).Select(p => p.Position).DefaultIfEmpty(size).Min();
                var furthest = parts.Where(p => p.Position > p.Start).Select(p => p.Position).DefaultIfEmpty(0).Max();
                widest = Math.Max(widest, furthest - missing);
                workers = Math.Max(workers, d.ActiveWorkers);
                await Task.Delay(5);
            }
        });
        Assert(o.Completed, "completed: " + o);
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
        Assert(workers >= 3, $"several connections ({workers})");
        Assert(widest <= 8 * piece, $"connections stay close together: up to {widest / 1024} KB apart (spread over the file it would be {size / 1024 * 3 / 4} KB)");
    }

    private static async Task TestRetryText()
    {
        const long size = 24L * 1024 * 1024; // about two seconds at this pace: long enough for the list to be refreshed
        var seen = new List<string>();
        var (mgr, item) = await ManagerDownload($"{_srv.Base}/file/{size}?mode=r429,slow", during: (m, i) => _ = Task.Run(async () =>
        {
            for (var t = 0; t < 400 && i.Status != DownloadStatus.Completed; t++)
            {
                var now = i.StatusDetail ?? (i.DownloadedBytes > 0 ? "data" : "");
                lock (seen) if (now.Length > 0 && (seen.Count == 0 || seen[^1] != now)) seen.Add(now);
                await Task.Delay(20);
            }
        }));
        Eq(DownloadStatus.Completed, item.Status, "status");
        lock (seen) Eq("retry,data", string.Join(",", seen), "what the list showed");
        mgr.Dispose();
    }

    private static async Task TestBoundedRequests()
    {
        const long size = 9L * 1024 * 1024 + 777;
        var (o, path, _) = await Download($"{_srv.Base}/file/{size}", 4, maxRequestBytes: 1024 * 1024);
        Assert(o.Completed, "completed: " + o);
        Eq(size, new FileInfo(path).Length, "size");
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
        Assert(_srv.Requests >= 10, $"asked in pieces ({_srv.Requests} requests)");
        Assert(_srv.BytesServed < size * 1.15, $"no large re-download ({_srv.BytesServed})");
    }

    private static async Task TestBoundedWithDrops()
    {
        const long size = 6L * 1024 * 1024;
        var (o, path, _) = await Download($"{_srv.Base}/file/{size}?mode=drop", 4, maxRequestBytes: 512 * 1024);
        Assert(o.Completed, "completed: " + o);
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
    }

    private static async Task TestNoRange()
    {
        const long size = 5_000_000;
        var (o, path, dl) = await Download($"{_srv.Base}/file/{size}?mode=norange", 8);
        Assert(o.Completed, "completed: " + o);
        Assert(!dl.SupportsRanges, "no ranges detected");
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
    }

    private static async Task TestPauseResume()
    {
        const long size = 30L * 1024 * 1024;
        var url = $"{_srv.Base}/file/{size}?mode=slow";
        var job = new DownloadJob { Url = new Uri(url) };
        using var cts = new CancellationTokenSource();
        var trace = new StringBuilder();
        var sw0 = Stopwatch.StartNew();
        var (o1, path, dl1) = await Download(url, 6, job, async d =>
        {
            while (d.Downloaded < size / 3) { trace.Append($"{sw0.ElapsedMilliseconds}:{d.Downloaded / 1024}K/{d.ActiveWorkers} "); await Task.Delay(20); }
            cts.Cancel();
            trace.Append($"cancel@{sw0.ElapsedMilliseconds} ");
        }, cts.Token);
        Assert(o1.Cancelled, "first run cancelled: " + o1 + " trace: " + (trace.Length > 600 ? trace.ToString()[^600..] : trace));
        Assert(dl1.Downloaded < size, "paused before end");
        await Task.Delay(800); // let the server notice the closed sockets
        _srv.ResetCounters();

        var job2 = new DownloadJob
        {
            Url = new Uri(url), TempPath = path, TotalBytes = job.TotalBytes, SupportsRanges = job.SupportsRanges,
            ETag = job.ETag, LastModified = job.LastModified, FinalUrl = job.FinalUrl, Segments = dl1.SnapshotSegments(),
        };
        var already = job2.Segments.Sum(s => s.Position - s.Start);
        Assert(already > 0, "progress saved");
        var (o2, path2, _) = await Download(url, 6, job2);
        Assert(o2.Completed, "resumed run completed: " + o2);
        Eq(path, path2, "same file");
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256 after resume");
        WentOn(dl1.SnapshotSegments());
    }

    /// <summary>
    /// Nothing the server was asked for since its counters were reset begins in what was there already. (The number of bytes it sent
    /// says less: it counts what still waits in the network's buffers, too.)
    /// </summary>
    private static void WentOn(IReadOnlyCollection<SegmentState> had)
    {
        Assert(had.Sum(s => s.Position - s.Start) > 0 && !_srv.Ranges.IsEmpty, "something was there, the rest was asked for");
        foreach (var (from, _) in _srv.Ranges)
            if (had.FirstOrDefault(s => from >= s.Start && from < s.Position) is { } there)
                throw new Exception($"asked again for bytes from {from:N0} on, but {there.Start:N0} to {there.Position:N0} were there");
    }

    private static async Task TestChangedOnResume()
    {
        const long size = 8L * 1024 * 1024;
        // State that claims an older version (different ETag) of the file was half downloaded.
        var path = Path.Combine(_work, "changed.bin");
        File.WriteAllBytes(path, new byte[size]);
        var job = new DownloadJob
        {
            Url = new Uri($"{_srv.Base}/file/{size}?mode=etag2"), TempPath = path, TotalBytes = size, SupportsRanges = true, ETag = "\"v1\"",
            Segments = [new SegmentState { Start = 0, End = size - 1, Position = size / 2 }],
        };
        var (o, p, _) = await Download(job.Url.AbsoluteUri, 4, job);
        Assert(o.Completed, "completed: " + o);
        Eq(TestServer.ExpectedSha(size, 2), Sha(p), "new content, not a mix");
    }

    private static async Task TestHandOverConfirmed()
    {
        BridgeMessage Parse(string json) => BridgeProtocol.Parse(Wrap(ExtensionInfo.Origin, json), Allowed);
        var id = Guid.NewGuid().ToString();
        const string items = "\"items\":[{\"url\":\"https://a.example/1.zip\"}]";
        Eq(id, ((DownloadMessage)Parse($"{{\"type\":\"download\",\"confirm\":\"{id}\",{items}}}")).Confirm, "id");
        Eq(null, ((DownloadMessage)Parse($"{{\"type\":\"download\",{items}}}")).Confirm, "older extension");
        Eq(null, ((DownloadMessage)Parse($"{{\"type\":\"download\",\"interactive\":true,\"confirm\":\"{id}\",{items}}}")).Confirm, "nothing to stop in the browser");
        Eq(new HandedOverMessage(id, true), Parse($"{{\"type\":\"handedOver\",\"id\":\"{id}\",\"taken\":true}}"), "taken");
        Eq(new HandedOverMessage(id, false), Parse($"{{\"type\":\"handedOver\",\"id\":\"{id}\",\"taken\":\"yes\"}}"), "only a real true counts");
        try { Parse("{\"type\":\"handedOver\",\"id\":\"x\",\"taken\":true}"); throw new Exception("bad id accepted"); } catch (BridgeException) { }

        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var handOvers = new HandOvers { Patience = TimeSpan.FromSeconds(1) };
        // says: what the extension confirms, if anything. early: before PDM has even noticed that its answer got there.
        async Task<(bool Settled, bool? How)> RunAsync(string? name, bool takes, bool? says, bool early = false)
        {
            using var client = new System.Net.Sockets.TcpClient();
            var accept = listener.AcceptTcpClientAsync();
            await client.ConnectAsync((System.Net.IPEndPoint)listener.LocalEndpoint);
            using var server = await accept;
            var (settled, how) = (false, (bool?)null);
            var run = handOvers.RunAsync(server.GetStream(), name, () =>
            {
                if (early) Assert(handOvers.Confirm(name!, says!.Value), "early");
                return Task.FromResult((BridgeProtocol.Ok(1, confirm: name != null), takes));
            }, r => { (settled, how) = (true, r); return Task.CompletedTask; }, CancellationToken.None);
            using var answer = JsonDocument.Parse((await PipeFraming.ReadAsync(client.GetStream(), CancellationToken.None))!);
            Eq(name != null, answer.RootElement.TryGetProperty("confirm", out _), "PDM asks for it");
            client.Close(); // the helper closes after the answer; the confirmation comes over a connection of its own
            if (says is { } s && !early)
            {
                await Task.Delay(200);
                Assert(!settled, "PDM waits for the confirmation");
                Assert(!handOvers.Confirm(Guid.NewGuid().ToString(), true), "a stranger's");
                Assert(handOvers.Confirm(name!, s), "somebody waits for it");
            }
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            if (name != null) Assert(!handOvers.Confirm(name, true), "over");
            return (settled, how);
        }
        Eq((true, (bool?)true), await RunAsync(id, true, true), "let go");
        Eq((true, (bool?)true), await RunAsync(id, true, true, early: true), "let go, at once");
        Eq((true, (bool?)false), await RunAsync(id, true, false), "goes on itself");
        Eq((true, (bool?)null), await RunAsync(id, true, null), "silence");
        Eq((true, (bool?)true), await RunAsync(null, true, null), "older extension: the answer counts");
        Eq((false, (bool?)null), await RunAsync(id, false, null), "PDM did not take it");
    }

    private static async Task TestHandOverTooLate()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        foreach (var waits in new[] { true, false })
        {
            // Stands for the pipe: closing one end is noticed at the other in the same way.
            using var client = new System.Net.Sockets.TcpClient();
            var accept = listener.AcceptTcpClientAsync();
            await client.ConnectAsync((System.Net.IPEndPoint)listener.LocalEndpoint);
            using var server = await accept;
            var saved = new TaskCompletionSource<byte[]>();
            bool? delivered = null;
            var handOver = PipeServer.HandOverAsync(server.GetStream(), () => saved.Task, d => { delivered = d; return Task.CompletedTask; }, CancellationToken.None);
            var clock = Stopwatch.StartNew();
            if (!waits) client.Close();
            await Task.Delay(300);
            Eq(null, delivered, "nothing is decided before the list is saved");
            saved.SetResult(BridgeProtocol.Ok(1));
            if (waits)
            {
                using var answer = JsonDocument.Parse((await PipeFraming.ReadAsync(client.GetStream(), CancellationToken.None))!);
                Assert(answer.RootElement.GetProperty("ok").GetBoolean(), "ok");
                client.Close();
            }
            await handOver.WaitAsync(TimeSpan.FromSeconds(10));
            Eq((bool?)waits, delivered, "delivered");
            Assert(clock.Elapsed.TotalSeconds < 4, "ends when the other side has gone");
        }
    }

    private static async Task TestVideoDiskFails()
    {
        var dir = FakeYtDlp.Install(Path.Combine(_work, "fake-disk"));
        var (url, options, job) = ($"{_srv.Base}/file/3000000/film.mp4", new VideoOptions { Format = YtDlpRunner.FormatFor(720) }, Guid.NewGuid());
        // A folder where the file has to go: it can be neither deleted nor opened.
        var temp = YtDlpRunner.JobTempDir(url, options, job);
        var part = Directory.CreateDirectory(Path.Combine(temp, "part0.mp4"));
        File.WriteAllText(Path.Combine(part.FullName, "x"), "");
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(_work, "video-disk")).FullName;
            var runner = new YtDlpRunner(new ToolManager(dir), url, folder, options, null) { JobId = job, Engine = new EngineOptions { Connections = 2 } };
            var outcome = await runner.RunAsync(CancellationToken.None);
            Eq(DownloadErrorKind.FileSystem, outcome.Error, "error: " + outcome);
            Eq("N J", string.Join(",", FakeYtDlp.Calls(dir)), "yt-dlp only said what there is");
        }
        finally { Directory.Delete(temp, recursive: true); }
    }

    private static async Task TestShortened()
    {
        const long size = 16L * 1024 * 1024;
        using var list = new TestList("shortened");
        async Task ContinueAsync(string name, Func<DownloadItem, long> length, bool goesOn)
        {
            var item = await list.AddHalfAsync($"{_srv.Base}/file/{size}/{name}?mode=slow", size / 4);
            Assert(item.DownloadedBytes < size, "not finished yet");
            var had = item.Segments;
            using (var file = File.OpenWrite(item.PartFile!)) file.SetLength(length(item));
            _srv.ResetCounters();
            list.Do(m => m.Resume(item));
            await list.Reaches(item, DownloadStatus.Completed);
            if (goesOn) WentOn(had);
            Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256 of " + name);
        }
        static long Filled(DownloadItem item) => item.Segments.Where(s => s.Position > s.Start).Max(s => s.Position);
        await ContinueAsync("cut.bin", item => Filled(item) - 1, goesOn: false);
        await ContinueAsync("empty.bin", _ => 0, goesOn: false);
        await ContinueAsync("enough.bin", Filled, goesOn: true);
        Eq(0, list.PartialFiles.Length, "nothing left over");
    }

    private static async Task TestDiskFails()
    {
        const long size = 24L * 1024 * 1024;
        var fails = false;
        using var list = new TestList("disk-fails", whileFlushing: () => { if (Volatile.Read(ref fails)) throw new IOException("the disk is gone"); });
        static long Progress(DownloadItem item) => item.Segments.Sum(s => s.Position - s.Start);
        var item = list.Add($"{_srv.Base}/file/{size}?mode=slow");
        Assert(await Until(() => item.DownloadedBytes > size / 8, 20), "it runs");
        list.Do(m => m.SaveNow());
        var sure = Progress(item);
        Assert(sure > 0, "some of it is surely there");

        Volatile.Write(ref fails, true);
        Assert(await Until(() => item.DownloadedBytes > sure + size / 8, 20), "goes on");
        list.Do(m => m.SaveNow());
        Eq(sure, Progress(Store.LoadDownloads().Single(i => i.Id == item.Id)), "in the list on the disk");
        Assert(await Until(() => item.Status == DownloadStatus.Error, 20), "it stops: " + item.Status);
        Eq("fs", item.Error, "error");
        Eq(sure, Progress(item), "only what is surely there, although the disk took the rest at the end");
        Eq(sure, item.DownloadedBytes, "what the list shows");

        Volatile.Write(ref fails, false);
        var had = item.Segments;
        _srv.ResetCounters();
        list.Do(m => m.Resume(item));
        await list.Reaches(item, DownloadStatus.Completed);
        WentOn(had);
        Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
    }

    private static async Task TestFileInUse()
    {
        // The last byte arrives while PDM is forcing the file to a busy disk. Windows would keep the file open until that has ended.
        const long size = 6L * 1024 * 1024;
        using ManualResetEventSlim writing = new(), written = new();
        var path = Path.Combine(_work, "busy disk.bin");
        var options = new EngineOptions { Connections = 4, WhileFlushing = () => { writing.Set(); written.Wait(20_000); } };
        var dl = new HttpDownloader(new DownloadJob { Url = new Uri($"{_srv.Base}/file/{size}?mode=slow") }, options) { ResolveTempPath = _ => path };
        var run = dl.RunAsync(CancellationToken.None);
        Assert(await Until(() => dl.Downloaded > size / 4, 20), "it runs");
        var checkpoint = Task.Run(() => dl.Checkpoint());
        Assert(writing.Wait(10_000), "a checkpoint");
        Assert(await Until(() => dl.Downloaded == size, 20), "all there");
        await Task.Delay(500);
        Assert(!run.IsCompleted, "not done while the file is still open");
        written.Set();
        Assert((await run).Completed, "completed");
        File.Move(path, path + ".done");
        Eq(TestServer.ExpectedSha(size), Sha(path + ".done"), "sha256");
        await checkpoint;

        // Something else has it open for some seconds. (Only Windows refuses a new name then.)
        using var list = new TestList("in use");
        var item = list.Add($"{_srv.Base}/file/{size}/scanned.zip?mode=slow");
        Assert(await Until(() => list.PartialFiles.Length > 0, 20), "it runs, too"); // not its progress: that is shown twice a second, and the file may be complete by then
        using (new FileStream(list.PartialFiles[0], FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Assert(await Until(() => item.Status is not (DownloadStatus.Connecting or DownloadStatus.Downloading), 20), "loaded");
            await Task.Delay(2500);
            if (OperatingSystem.IsWindows()) Eq(DownloadStatus.Processing, item.Status, "it waits: " + item.Error);
        }
        await list.Reaches(item, DownloadStatus.Completed, 20);
        Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256 of the second");
        Eq(0, list.PartialFiles.Length, "nothing left over");

        // A folder PDM may not write to: that will not change, so no long wait before the error.
        if (!OperatingSystem.IsWindows()) return;
        var closed = Directory.CreateDirectory(Path.Combine(_work, "closed"));
        var (rules, no) = (closed.GetAccessControl(), new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.Write, AccessControlType.Deny));
        rules.AddAccessRule(no);
        closed.SetAccessControl(rules);
        var clock = Stopwatch.StartNew();
        try
        {
            FileNames.MoveUnique(item.FullPath, closed.FullName, "a.zip");
            throw new Exception("moved into the closed folder");
        }
        catch (UnauthorizedAccessException) { Assert(clock.Elapsed.TotalSeconds < 10, $"the error came after {clock.Elapsed.TotalSeconds:F1} s"); }
        finally
        {
            rules.RemoveAccessRule(no);
            closed.SetAccessControl(rules);
        }
        Assert(File.Exists(item.FullPath), "the file is still there");
    }

    /// <summary>A login, an expired link or a notice of the provider comes with status 200, as if it were the file.</summary>
    private static async Task TestPageInstead()
    {
        async Task<string?> Get(string path, string? type = null)
        {
            var (outcome, file, _) = await Download("", 4, new DownloadJob { Url = new Uri(_srv.Base + path), ExpectedType = type });
            Assert(outcome.Completed == File.Exists(file), "saved only when it is the file");
            return outcome.Completed ? new FileInfo(file).Length.ToString() : outcome.ErrorCode;
        }
        Eq("page", await Get("/file/200000?mode=vpnpage", "application/zip"), "the browser saw a file");
        Eq("page", await Get("/file/200000/setup.zip?mode=vpnpage"), "the address is that of a file");
        Eq("9", await Get("/file/200000?mode=vpnpage"), "nothing says that it is wrong");
        Eq("9", await Get("/file/200000/setup.zip?mode=vpnpage", "text/html"), "the browser saw a page, too");
        Eq("200000", await Get("/file/200000/setup.zip?mode=html,name"), "a file offered for saving, whatever the server calls it");
        Eq("page", await Get("/file/200000/setup.zip?mode=html"), "without that nobody can tell");

        // The link expires in the middle: what is there stays, and goes on with a new link.
        const long size = 8L * 1024 * 1024;
        var job = new DownloadJob { Url = new Uri($"{_srv.Base}/file/{size}?mode=drop,expires") };
        var (o, path, dl) = await Download("", 4, job);
        Eq("page", o.ErrorCode, "expired: " + o);
        var there = dl.SnapshotSegments();
        var had = there.Sum(s => s.Position - s.Start);
        Assert(had is > 0 and < size && File.Exists(path), $"{had} bytes are there");
        DownloadJob Again(string final, string url) => new()
        {
            Url = new Uri(_srv.Base + url), FinalUrl = new Uri(_srv.Base + final), ExpectedType = "application/octet-stream", TempPath = path,
            TotalBytes = size, SupportsRanges = true, ETag = job.ETag, Segments = there.Select(s => new SegmentState { Start = s.Start, End = s.End, Position = s.Position }).ToList(),
        };
        var stamp = File.GetLastWriteTimeUtc(path);
        (o, _, dl) = await Download("", 4, Again($"/file/{size}?mode=drop,expires", $"/file/{size}?mode=drop,expires"));
        Eq("page", o.ErrorCode, "still expired: " + o);
        Eq(stamp, File.GetLastWriteTimeUtc(path), "nothing was written");
        // The address behind the redirect has expired, the original one is fine.
        (o, var last, _) = await Download("", 4, Again($"/file/{size}?mode=drop,expires", $"/file/{size}"));
        Assert(o.Completed, "asked the original address: " + o);
        Eq(path, last, "goes on in the same file, without starting over");
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
    }

    private static async Task TestEtagGoneOnResume()
    {
        const long size = 8L * 1024 * 1024;
        // Half downloaded while the server said ETag "v1"; now it sends other bytes of the same size and no ETag.
        var path = Path.Combine(_work, "etag-gone.bin");
        File.WriteAllBytes(path, new byte[size]);
        var job = new DownloadJob
        {
            Url = new Uri($"{_srv.Base}/file/{size}?mode=noetag"), TempPath = path, TotalBytes = size, SupportsRanges = true, ETag = "\"v1\"",
            Segments = [new SegmentState { Start = 0, End = size - 1, Position = size / 2 }],
        };
        var (o, p, _) = await Download(job.Url.AbsoluteUri, 4, job);
        Assert(o.Completed, "completed: " + o);
        Eq(TestServer.ExpectedSha(size, 2), Sha(p), "new content, not a mix");
    }

    private static async Task TestDrops()
    {
        const long size = 12L * 1024 * 1024;
        var (o, path, _) = await Download($"{_srv.Base}/file/{size}?mode=drop", 4);
        Assert(o.Completed, "completed: " + o);
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
    }

    private static async Task Test429()
    {
        const long size = 3L * 1024 * 1024;
        var (o, path, _) = await Download($"{_srv.Base}/file/{size}?mode=r429", 4);
        Assert(o.Completed, "completed: " + o);
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
    }

    private static async Task Test404()
    {
        var (o, _, _) = await Download($"{_srv.Base}/missing", 4);
        Assert(!o.Completed && o.Error == DownloadErrorKind.HttpStatus && o.HttpStatus == 404, "404: " + o);
    }

    private static async Task Test403()
    {
        var (o, _, _) = await Download($"{_srv.Base}/file/1000?mode=forbidden", 4);
        Assert(!o.Completed && o.HttpStatus == 403, "403: " + o);
    }

    private static async Task TestChunked()
    {
        const long size = 2_500_000;
        var (o, path, dl) = await Download($"{_srv.Base}/file/{size}?mode=chunked", 8);
        Assert(o.Completed, "completed: " + o);
        Eq(size, dl.TotalBytes, "size learned from EOF");
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
    }

    private static async Task TestRedirect()
    {
        const long size = 4L * 1024 * 1024;
        var target = Uri.EscapeDataString($"{_srv.Base}/file/{size}");
        var job = new DownloadJob { Url = new Uri($"{_srv.Base}/redirect?to={target}") };
        var (o, path, _) = await Download(job.Url.AbsoluteUri, 4, job);
        Assert(o.Completed, "completed: " + o);
        Assert(job.FinalUrl!.AbsolutePath.StartsWith("/file/"), "final url recorded");
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
    }

    /// <summary>.NET refuses to send anything but ASCII in headers unless told how; browsers send UTF-8.</summary>
    private static async Task TestUnusualHeaders()
    {
        var job = new DownloadJob
        {
            Url = new Uri(_srv.Base + "/file/1000?mode=cookie"),
            Cookies = Cookies.Build([new CookieData { Name = "sehir", Value = "Ağrı-é", Domain = "127.0.0.1", HostOnly = true }, new CookieData { Name = "session", Value = "abc", Domain = "127.0.0.1", HostOnly = true }]),
            Referrer = "http://127.0.0.1/sayfa/ığdır?q=é",
        };
        var (o, _, _) = await Download("", 1, job);
        Assert(o.Completed, "completed: " + o);
        string Sent(string text) => Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(text)); // as the server reads it, byte by byte
        Assert(_srv.CookieLog.Last().Contains("sehir=" + Sent("Ağrı-é")), "cookie: " + _srv.CookieLog.Last());

        // A cookie the server sets on the way goes back as it came; the name in Content-Disposition is read right.
        var jar = new System.Net.CookieContainer();
        var info = await HttpDownloader.ProbeAsync(new DownloadJob { Url = new Uri(_srv.Base + "/names"), Cookies = jar }, default);
        Eq("şarkı üß.mp3", info.FileName, "name");
        await HttpDownloader.ProbeAsync(new DownloadJob { Url = new Uri(_srv.Base + "/names"), Cookies = jar }, default);
        Assert(_srv.CookieLog.Last().EndsWith("|sehir=" + Sent("Ağrı")), "cookie goes back: " + _srv.CookieLog.Last());
    }

    private static async Task TestCookiesScoped()
    {
        const long size = 1024 * 1024;
        // Cookie belongs to 127.0.0.1; the file lives on "localhost" after a redirect.
        var cookies = Cookies.Build([new CookieData { Name = "session", Value = "abc", Domain = "127.0.0.1", HostOnly = true, Path = "/" }]);
        var target = Uri.EscapeDataString($"{_srv.BaseLocalhost}/file/{size}");
        var job = new DownloadJob { Url = new Uri($"{_srv.Base}/redirect?to={target}"), Cookies = cookies };
        var (o, _, _) = await Download(job.Url.AbsoluteUri, 2, job);
        Assert(o.Completed, "completed: " + o);
        var log = _srv.CookieLog.ToList();
        Assert(log.Any(l => l.StartsWith("127.0.0.1") && l.Contains("session=abc")), "cookie sent to its host");
        Assert(!log.Any(l => l.StartsWith("localhost") && l.Contains("session")), "cookie NOT sent to other host");

        // And a cookie-protected file works when the cookie is given.
        var job2 = new DownloadJob { Url = new Uri($"{_srv.Base}/file/{size}?mode=cookie"), Cookies = cookies };
        var (o2, p2, _) = await Download(job2.Url.AbsoluteUri, 4, job2);
        Assert(o2.Completed, "cookie file: " + o2);
        Eq(TestServer.ExpectedSha(size), Sha(p2), "sha256");
    }

    private static async Task TestSpeedLimit()
    {
        const long size = 3L * 1024 * 1024;
        var limiter = new SpeedLimiter { BytesPerSecond = 1024 * 1024 };
        var sw = Stopwatch.StartNew();
        var (o, path, _) = await Download($"{_srv.Base}/file/{size}", 4, limiter: limiter);
        sw.Stop();
        Assert(o.Completed, "completed");
        Assert(sw.Elapsed.TotalSeconds >= 2.4, $"took {sw.Elapsed.TotalSeconds:F2}s, expected ≥ 2.4s");
        Assert(sw.Elapsed.TotalSeconds < 6, $"took {sw.Elapsed.TotalSeconds:F2}s, too slow");
        Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
    }

    private static async Task TestSharedLimitNotWasted()
    {
        // Shared 2 MB/s. A needs only a little of it: because of its own limit of 128 KB/s, or because its server gives no
        // more than 640 KB/s to its 8 connections. What A does not use has to reach B, so B takes 2 to 3 s for its 4 MB. (A
        // used to take whole portions of the shared limit, keep them while it waited, and lose a part when giving them back.)
        foreach (var (what, mode, connections, ownRate) in new[] { ("its own limit", "", 4, 128 * 1024), ("a slow server", "?mode=crawl", 8, 0) })
        {
            var shared = new SpeedLimiter { BytesPerSecond = 2 * 1024 * 1024 };
            var own = new SpeedLimiter { BytesPerSecond = ownRate };
            using var stopA = new CancellationTokenSource();
            var a = Download($"{_srv.Base}/file/{64L * 1024 * 1024}{mode}", connections, ct: stopA.Token, limiter: shared, ownLimiter: own);
            await Task.Delay(300);
            const long size = 4L * 1024 * 1024;
            var sw = Stopwatch.StartNew();
            var (o, path, _) = await Download($"{_srv.Base}/file/{size}", 4, limiter: shared);
            sw.Stop();
            stopA.Cancel();
            try { await a; } catch { }
            Assert(o.Completed, "completed");
            Eq(TestServer.ExpectedSha(size), Sha(path), "sha256");
            Note($"beside a download held back by {what}: 4 MB in {sw.Elapsed.TotalSeconds:F2} s");
            Assert(sw.Elapsed.TotalSeconds < 3.5, $"B took {sw.Elapsed.TotalSeconds:F2}s for 4 MB under a 2 MB/s shared limit beside a download held back by {what}");
        }
    }

    private static async Task TestSharedLimitTotal()
    {
        // 6 MB in total through one 2 MB/s limiter: the pair must take about 3 s, not 1.5 s (a limit that is applied per
        // download or leaks would let the sum exceed it).
        var shared = new SpeedLimiter { BytesPerSecond = 2 * 1024 * 1024 };
        const long size = 3L * 1024 * 1024;
        var sw = Stopwatch.StartNew();
        var a = Download($"{_srv.Base}/file/{size}", 4, limiter: shared);
        var b = Download($"{_srv.Base}/file/{size + 1}", 4, limiter: shared);
        await Task.WhenAll(a, b);
        sw.Stop();
        Assert(a.Result.outcome.Completed && b.Result.outcome.Completed, "both completed");
        Assert(sw.Elapsed.TotalSeconds >= 2.4, $"6 MB took {sw.Elapsed.TotalSeconds:F2}s under a 2 MB/s shared limit: the sum exceeded the limit");
        Assert(sw.Elapsed.TotalSeconds < 6, $"took {sw.Elapsed.TotalSeconds:F2}s, too slow");
    }

    private static async Task TestProbe()
    {
        var info = await HttpDownloader.ProbeAsync(new DownloadJob { Url = new Uri($"{_srv.Base}/file/777777?mode=name") }, CancellationToken.None);
        Eq("naïve café üß.bin", info.FileName, "name");
        Eq(777777L, info.TotalBytes, "size");
        Assert(info.SupportsRanges, "ranges");
    }

    /// <summary>One thread running posted work in order, like the app's Dispatcher (thread-pool posts could run out of order).</summary>
    private sealed class TestContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback, object?)> _queue = new();
        public TimeSpan Busy, Longest;

        public TestContext()
        {
            var thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (d, state) in _queue.GetConsumingEnumerable())
                {
                    var began = Stopwatch.GetTimestamp();
                    try { d(state); }
                    catch (Exception ex) { Console.Error.WriteLine("Posted work failed: " + ex); }
                    var took = Stopwatch.GetElapsedTime(began);
                    Busy += took;
                    if (took > Longest) Longest = took;
                }
            }) { IsBackground = true, Name = "TestContext" };
            thread.Start();
        }

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        /// <summary>Runs something on this thread and waits for it.</summary>
        public T Do<T>(Func<T> act)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(_ => { try { done.SetResult(act()); } catch (Exception ex) { done.SetException(ex); } }, null);
            return done.Task.WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
        }

        public void Do(Action act) => Do(() => { act(); return 0; });
    }

    private static async Task<(DownloadManager, DownloadItem)> ManagerDownload(string url, string? expectedSha = null, Action<DownloadManager, DownloadItem>? during = null)
    {
        var folder = Path.Combine(_work, "dl-" + Guid.NewGuid().ToString("N")[..6]);
        var settings = new AppSettings { DownloadFolder = folder, ScanWithAttachmentServices = true };
        var ui = new TestContext();
        var mgr = new DownloadManager(settings, ui);
        mgr.EngineOptionsOverride = () => new EngineOptions { Connections = 4, RetryDelayScale = 0.05 };
        var done = new TaskCompletionSource();
        mgr.Completed += _ => done.TrySetResult();
        mgr.Failed += _ => done.TrySetResult();
        var item = ui.Do(() => mgr.Add(new AddRequest { Url = url, ExpectedSha256 = expectedSha, Referrer = "https://example.com/page" }));
        during?.Invoke(mgr, item);
        await done.Task.WaitAsync(TimeSpan.FromMinutes(1));
        await Task.Delay(300);
        await ui.Do(mgr.SaveAtOnce);
        return (mgr, item);
    }

    private static async Task TestManagerEndToEnd()
    {
        const long size = 6L * 1024 * 1024;
        var (mgr, item) = await ManagerDownload($"{_srv.Base}/file/{size}?mode=name");
        Eq(DownloadStatus.Completed, item.Status, "status (error=" + item.Error + ")");
        Eq("naïve café üß.bin", item.FileName, "server name used");
        Eq(Path.Combine(mgr.Settings.DownloadFolder, "Programs"), item.Folder, "IDM-style category folder (.bin → Programs)");
        Assert(File.Exists(item.FullPath), "final file exists");
        Eq(0, Directory.GetFiles(item.Folder, "*.pdmdl").Length, "partial files left over");
        Eq(null, item.PartFile, "partial file");
        Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
        Assert((File.GetAttributes(item.FullPath) & FileAttributes.SparseFile) == 0, "an ordinary file, not a sparse one (Windows does not mount sparse .iso files)");
        // Attachment Services treats 127.0.0.1 as the local intranet and may not add a mark; write check is done separately.
        var marked = AttachmentScanner.HasZoneIdentifier(item.FullPath);
        var probe = Path.Combine(_work, "motw.txt");
        File.WriteAllText(probe, "x");
        AttachmentScanner.WriteZoneIdentifier(probe, "https://example.com/a.exe", "https://example.com/");
        Assert(AttachmentScanner.HasZoneIdentifier(probe), "Zone.Identifier written");
        var reloaded = Store.LoadDownloads();
        Assert(reloaded.Any(d => d.Id == item.Id && d.Status == DownloadStatus.Completed), "persisted");
        Assert(item.ProtectedCookies == null, "no cookies kept after completion");
        Report.Add($"      (MOTW on 127.0.0.1 download: {(marked ? "yes" : "no — loopback is not an internet zone, expected")})");
        mgr.Dispose();
    }

    private static async Task TestManagerHashMismatch()
    {
        var (mgr, item) = await ManagerDownload($"{_srv.Base}/file/100000", new string('0', 64));
        Eq(DownloadStatus.Error, item.Status, "status");
        Eq("hash", item.Error, "error code");
        mgr.Dispose();
    }

    private static async Task TestManagerRemove()
    {
        var folder = Path.Combine(_work, "rm");
        var ui = new TestContext();
        var mgr = new DownloadManager(new AppSettings { DownloadFolder = folder }, ui);
        var item = ui.Do(() => mgr.Add(new AddRequest { Url = $"{_srv.Base}/file/{40L * 1024 * 1024}?mode=slow" }));
        for (var i = 0; i < 200 && item.DownloadedBytes < 1024 * 1024; i++) await Task.Delay(25);
        var temp = item.PartFile;
        Assert(File.Exists(temp), "partial file exists while running");
        ui.Do(() => mgr.Remove(item, deleteFile: true));
        for (var i = 0; i < 100 && File.Exists(temp); i++) await Task.Delay(50);
        Assert(!File.Exists(temp), "partial file deleted");
        mgr.Dispose();
    }

    private static async Task TestQueueOneAtATime()
    {
        var folder = Path.Combine(_work, "queue");
        var settings = new AppSettings { DownloadFolder = folder, MaxConcurrentDownloads = 3 };
        settings.Normalize();
        settings.Queues.Add(new QueueInfo { Id = "q1", Name = "Night", MaxConcurrent = 1 });
        var ui = new TestContext();
        var mgr = new DownloadManager(settings, ui);
        mgr.EngineOptionsOverride = () => new EngineOptions { Connections = 2, RetryDelayScale = 0.05 };
        var finished = new List<string>();
        mgr.QueueFinished += id => { lock (finished) finished.Add(id); };
        var items = ui.Do(() => Enumerable.Range(0, 3).Select(i => mgr.Add(new AddRequest { Url = $"{_srv.Base}/file/{3L * 1024 * 1024 + i}?mode=slow", StartNow = false, QueueId = "q1" })).ToList());
        Assert(items.All(i => i.QueueId == "q1" && i.Status == DownloadStatus.Paused), "added paused to q1");
        ui.Do(() => mgr.StartQueue("q1"));
        var maxActive = 0;
        for (var t = 0; t < 1200 && !items.All(i => i.Status is DownloadStatus.Completed or DownloadStatus.Error); t++)
        {
            maxActive = Math.Max(maxActive, items.Count(i => i.IsActive));
            await Task.Delay(25);
        }
        Assert(items.All(i => i.Status == DownloadStatus.Completed), "all completed: " + string.Join(",", items.Select(i => i.Status + ":" + i.Error)));
        Eq(1, maxActive, "at most one at a time");
        await Task.Delay(300);
        lock (finished) Eq("q1", string.Join(",", finished), "queue finished reported once");
        Eq(3, mgr.History.Snapshot().Entries.Count(e => e.Url.Contains("mode=slow") && e.Folder.StartsWith(folder)), "recorded in history");
        mgr.Dispose();
    }

    private static async Task TestQueueStopIsNotFinished()
    {
        var settings = new AppSettings { DownloadFolder = Path.Combine(_work, "queue-stop"), MaxConcurrentDownloads = 3, AutoRetry = true };
        settings.Normalize();
        settings.Queues.Add(new QueueInfo { Id = "q2", Name = "Stop", MaxConcurrent = 1 });
        var ui = new TestContext();
        var mgr = new DownloadManager(settings, ui);
        mgr.EngineOptionsOverride = () => new EngineOptions { Connections = 2, RetryDelayScale = 0.05 };
        var finished = new List<string>();
        mgr.QueueFinished += id => { lock (finished) finished.Add(id); };
        DownloadItem Add(long size) => ui.Do(() => mgr.Add(new AddRequest { Url = $"{_srv.Base}/file/{size}?mode=slow", StartNow = false, QueueId = "q2" }));
        var item = Add(24L * 1024 * 1024);
        var waiting = Add(1024L * 1024);
        ui.Do(() => mgr.StartQueue("q2"));
        for (var t = 0; t < 400 && item.DownloadedBytes < 256 * 1024; t++) await Task.Delay(25);
        Assert(item.IsActive, "first job running: " + item.Status);
        ui.Do(() =>
        {
            waiting.Status = DownloadStatus.Error; // as if it had failed with a network error and waits for its retry
            waiting.RetryAt = DateTime.Now.AddSeconds(1);
            mgr.StopQueue("q2");
        });
        for (var t = 0; t < 200 && item.IsActive; t++) await Task.Delay(25);
        Eq(DownloadStatus.Paused, item.Status, "stopped job paused");
        Eq(null, waiting.RetryAt, "retry cancelled by the stop");
        await Task.Delay(1500);
        lock (finished) Eq("", string.Join(",", finished), "no 'queue finished' after a stop");
        Assert(!item.IsActive && !waiting.IsActive, "nothing started again");
        mgr.Dispose();
    }

    private static async Task TestPendingHandOver()
    {
        var settings = new AppSettings { DownloadFolder = Path.Combine(_work, "pending") };
        settings.Normalize();
        var ui = new TestContext();
        var mgr = new DownloadManager(settings, ui);
        var url = $"{_srv.Base}/file/{1024 * 1024}?mode=pending";
        var pending = ui.Do(() => mgr.AddPending([new AddRequest { Url = url, Cookies = [] }]).Single());
        Eq(DownloadStatus.Paused, pending.Status, "waits for the user");
        Eq(null, pending.QueueId, "in no queue (Start queue does not start it)");
        // What the browser waits for before it drops its own copy. Then it is on disk: a new manager (PDM restarted or
        // crashed) still has it.
        Assert(await ui.Do(mgr.SaveAtOnce).WaitAsync(TimeSpan.FromSeconds(10)), "written");
        var again = new DownloadManager(settings, new TestContext());
        again.Load();
        Assert(again.Items.Any(i => i.Id == pending.Id), "saved before the answer");
        again.Dispose();
        Eq(null, ui.Do(() => mgr.FindDuplicate(url, [pending])), "the add window does not call it a duplicate of itself");
        Eq(pending, ui.Do(() => mgr.FindDuplicate(url)), "others do see it");
        mgr.Dispose();
    }

    private static async Task TestListSaver()
    {
        var saver = new BackgroundSaver<List<DownloadItem>>("list", Store.SaveDownloads);
        List<DownloadItem> List(int n) => [new DownloadItem { Url = "https://example.com/" + n }];
        var sw = Stopwatch.StartNew();
        Task<bool> last = Task.FromResult(false);
        for (var i = 1; i <= 200; i++) last = saver.Save(List(i));
        Assert(sw.ElapsedMilliseconds < 1000, $"200 saves asked for in {sw.ElapsedMilliseconds} ms");
        Assert(await last.WaitAsync(TimeSpan.FromSeconds(20)), "written");
        Eq("https://example.com/200", Store.LoadDownloads().Single().Url, "the newest state is on the disk");

        // Something else has the file open for a moment (Windows then lets nobody replace it; elsewhere: a folder in its place).
        IDisposable Block()
        {
            if (OperatingSystem.IsWindows()) return new FileStream(Store.DownloadsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            File.Move(Store.DownloadsPath, Store.DownloadsPath + ".aside");
            Directory.CreateDirectory(Path.Combine(Store.DownloadsPath, "x"));
            return new Unblock();
        }
        var block = Block();
        var saved = saver.Save(List(201));
        await Task.Delay(300);
        Assert(!saved.IsCompleted, "tries again");
        block.Dispose();
        Assert(await saved.WaitAsync(TimeSpan.FromSeconds(20)), "written as soon as it is free");
        Eq("https://example.com/201", Store.LoadDownloads().Single().Url, "on the disk");
        // For longer: says so, and works again afterwards.
        using (Block()) Assert(!await saver.Save(List(202)).WaitAsync(TimeSpan.FromSeconds(20)), "not written, and says so");
        Assert(await saver.Save(List(203)).WaitAsync(TimeSpan.FromSeconds(20)), "written again");
        Eq("https://example.com/203", Store.LoadDownloads().Single().Url, "on the disk");

        // The same when PDM starts and reads it: not the copy, which only knows what was there before.
        var held = new FileStream(Store.DownloadsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var read = Task.Run(Store.LoadDownloads);
        await Task.Delay(300);
        held.Dispose();
        Eq("https://example.com/203", (await read.WaitAsync(TimeSpan.FromSeconds(20))).Single().Url, "read as soon as it is free");
    }

    private static async Task TestWindowThread()
    {
        // The first download that ends has the history read. Something else has the file open, for longer than a window may take.
        static DownloadItem Ended(string name) => new() { Url = "https://example.com/" + name, FileName = name, TotalBytes = 1 };
        var before = new History();
        before.Clear(entries: true, stats: true);
        before.Record(Ended("first"));
        before.Flush();
        var history = new History();
        Task<HistoryData> reading;
        using (new FileStream(History.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var clock = Stopwatch.StartNew();
            history.Record(Ended("second"));
            reading = Task.Run(history.Snapshot);
            await Task.Delay(300);
            Assert(!reading.IsCompleted, "the file is waited for");
            clock.Restart();
            history.Record(Ended("third"));
            Assert(clock.ElapsedMilliseconds < 100, $"the window's thread waited {clock.ElapsedMilliseconds} ms for the history");
        }
        await reading.WaitAsync(TimeSpan.FromSeconds(20));
        Eq("third second first", string.Join(' ', history.Snapshot().Entries.Select(e => e.FileName)), "nothing is lost");
        Eq(3L, history.Snapshot().TotalBytes, "totals");
        history.Clear(entries: true, stats: true);
        history.Flush();

        // The user changes a setting while a long list is being written.
        var many = OldRecords(100_000);
        var settings = new AppSettings { DownloadFolder = Path.Combine(_work, "window") };
        settings.Normalize();
        var list = Task.Run(() => Store.SaveDownloads(many));
        Assert(await Until(() => File.Exists(Store.DownloadsPath + ".tmp"), 20), "it is being written");
        Store.SaveSettings(settings);
        Assert(!list.IsCompleted, "the settings waited for the list");
        await list;
        Eq(many.Count, Store.LoadDownloads().Count, "the list");
        Store.SaveDownloads([]);
        File.Delete(Store.SettingsPath);

        // The window's thread is busy with something else while a download runs.
        var ui = new TestContext();
        using var mgr = new DownloadManager(settings, ui) { EngineOptionsOverride = () => new EngineOptions { Connections = 2 } };
        var item = ui.Do(() => mgr.Add(new AddRequest { Url = $"{_srv.Base}/file/3000000/busy.bin?mode=crawl" }));
        Assert(await Until(() => ui.Do(() => item.DownloadedBytes) > 0, 20), "it runs");
        ui.Do(() => mgr.LongestWait = TimeSpan.Zero);
        ui.Do(() => Thread.Sleep(1500));
        Assert(await Until(() => ui.Do(() => mgr.LongestWait) > TimeSpan.FromMilliseconds(900), 5), $"noticed: {ui.Do(() => mgr.LongestWait).TotalMilliseconds} ms");
        ui.Do(() => mgr.Remove(item, deleteFile: false));
    }

    private sealed class Unblock : IDisposable
    {
        public void Dispose()
        {
            Directory.Delete(Store.DownloadsPath, recursive: true);
            File.Move(Store.DownloadsPath + ".aside", Store.DownloadsPath);
        }
    }

    private static async Task TestHeaderTimeout()
    {
        var old = HttpDownloader.HeaderTimeout;
        HttpDownloader.HeaderTimeout = TimeSpan.FromMilliseconds(700);
        try
        {
            var sw = Stopwatch.StartNew();
            var failure = await Assert2Throws<TimeoutException>(() => HttpDownloader.ProbeAsync(new DownloadJob { Url = new Uri($"{_srv.Base}/file/1024?mode=hang") }, CancellationToken.None));
            sw.Stop();
            Assert(failure, "probe ends with a TimeoutException");
            Assert(sw.Elapsed.TotalSeconds < 5, $"gave up after {sw.Elapsed.TotalSeconds:F1}s");
            // A user cancel is still a cancel, not a timeout.
            using var cts = new CancellationTokenSource(300);
            var cancelled = await Assert2Throws<OperationCanceledException>(() => HttpDownloader.ProbeAsync(new DownloadJob { Url = new Uri($"{_srv.Base}/file/1024?mode=hang") }, cts.Token));
            Assert(cancelled, "user cancel stays a cancel");
        }
        finally { HttpDownloader.HeaderTimeout = old; }
    }

    private static async Task<bool> Assert2Throws<T>(Func<Task> act) where T : Exception
    {
        try { await act(); return false; }
        catch (T) { return true; }
    }

    private static async Task TestGrabberBodyStall()
    {
        var (stall, total) = (SiteGrabber.BodyStall, SiteGrabber.BodyTotal);
        SiteGrabber.BodyStall = TimeSpan.FromMilliseconds(800);
        SiteGrabber.BodyTotal = TimeSpan.FromSeconds(5);
        try
        {
            var sw = Stopwatch.StartNew();
            var found = await new SiteGrabber().RunAsync(new GrabberOptions { StartUrl = _srv.Base + "/stall.html", Depth = 1 }, CancellationToken.None);
            sw.Stop();
            Assert(sw.Elapsed.TotalSeconds < 6, $"gave up after {sw.Elapsed.TotalSeconds:F1}s (limit 0.8 s of silence)");
            Eq(0, found.Count, "nothing found on a page that never arrived");
        }
        finally { (SiteGrabber.BodyStall, SiteGrabber.BodyTotal) = (stall, total); }
    }

    private static void TestReviewSmallFixes()
    {
        // 18: a hostile, absurdly long part number must not throw.
        Assert(!Archives.IsArchive("x.part999999999999999999999.rar"), "huge part number: not volume 1, no exception");
        Assert(Archives.IsArchive("x.part1.rar") && Archives.IsArchive("x.part01.rar"), "volume 1 is opened");
        Assert(!Archives.IsArchive("x.part2.rar"), "volume 2 is not opened on its own");
        // 17: a raw value with commas keeps its characters (inner quotes included).
        var raw = "{\"x\":1,\"y\":2}";
        var jar = Cookies.Build([new CookieData { Name = "session", Value = raw, Domain = "example.org", HostOnly = true }])!;
        var header = jar.GetCookieHeader(new Uri("https://example.org/"));
        Assert(header.Contains(raw, StringComparison.Ordinal), "cookie header keeps the value: " + header);
        Eq("plain", Cookies.EscapeValue("plain"), "plain value untouched");
        Eq("\"a,b\"", Cookies.EscapeValue("a,b"), "value with comma wrapped");
        Eq("\"a,b\"", Cookies.EscapeValue("\"a,b\""), "already wrapped value untouched");
    }

    private static async Task TestProxyRouting()
    {
        var settings = new AppSettings { ProxyMode = ProxyMode.Custom, ProxyAddress = $"127.0.0.1:{_srv.Port}" };
        NetConfig.BypassLocal = false;
        try
        {
            NetConfig.Configure(settings);
            Eq($"http://127.0.0.1:{_srv.Port}", NetConfig.ToolEnvironment()["HTTPS_PROXY"], "yt-dlp proxy environment");
            const long size = 1024 * 1024;
            var (mgr, item) = await ManagerDownload($"{_srv.Base}/file/{size}");
            Eq(DownloadStatus.Completed, item.Status, "status (error=" + item.Error + ")");
            Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
            Assert(_srv.ProxyRequests > 0, "requests went through the proxy");
            mgr.Dispose();

            if (!OperatingSystem.IsWindows()) { throw new SkippedException("proxy login part needs DPAPI: Windows only"); }
            _srv.RequireProxyLogin = true;
            var (m2, failed) = await ManagerDownload($"{_srv.Base}/file/{size}");
            Eq("http:407", failed.Error, "no proxy login → 407");
            m2.Dispose();
            settings.ProxyUser = "proxy";
            settings.ProtectedProxyPassword = Dpapi.Protect("secret");
            NetConfig.Configure(settings);
            Eq($"http://proxy:secret@127.0.0.1:{_srv.Port}", NetConfig.ToolEnvironment()["HTTP_PROXY"], "login in the environment, not the command line");
            var (m3, ok) = await ManagerDownload($"{_srv.Base}/file/{size}");
            Eq(DownloadStatus.Completed, ok.Status, "with proxy login (error=" + ok.Error + ")");
            m3.Dispose();
        }
        finally
        {
            _srv.RequireProxyLogin = false;
            NetConfig.BypassLocal = true;
            NetConfig.Configure(new AppSettings());
        }
    }

    private static async Task TestSiteLogin()
    {
        if (!OperatingSystem.IsWindows()) { throw new SkippedException("site logins need DPAPI: Windows only"); }
        const long size = 300_000;
        try
        {
            var (m1, noLogin) = await ManagerDownload($"{_srv.Base}/auth/{size}");
            Eq("http:401", noLogin.Error, "no login → 401");
            m1.Dispose();

            var settings = new AppSettings();
            settings.Logins.Add(new SiteLogin { Host = "other.test", User = "user", ProtectedPassword = Dpapi.Protect("pass") });
            NetConfig.Configure(settings);
            _srv.AuthLog.Clear();
            var (m2, wrongHost) = await ManagerDownload($"{_srv.Base}/auth/{size}");
            Eq("http:401", wrongHost.Error, "login for another site is not used");
            Assert(_srv.AuthLog.All(a => a.Length == 0), "no password sent to this host");
            m2.Dispose();

            settings.Logins.Add(new SiteLogin { Host = "127.0.0.1", User = "user", ProtectedPassword = Dpapi.Protect("pass") });
            NetConfig.Configure(settings);
            var (m3, ok) = await ManagerDownload($"{_srv.Base}/auth/{size}");
            Eq(DownloadStatus.Completed, ok.Status, "with login (error=" + ok.Error + ")");
            Eq(TestServer.ExpectedSha(size), Sha(ok.FullPath), "sha256");
            m3.Dispose();

            // Through the browser PDM answers the site's question itself, by the same rules.
            var hub = new RelayHub();
            using var browser = FakeBrowser.Connect(hub, _srv);
            settings.Logins.Add(new SiteLogin { Host = "login.test", User = "user", ProtectedPassword = Dpapi.Protect("pass") });
            NetConfig.Configure(settings);
            async Task<string> Ask(string url)
            {
                _srv.AuthLog.Clear();
                var (o, _, _) = await Download("", 1, new DownloadJob { Url = new Uri(url), Route = new RelayRoute(hub, FakeBrowser.Opera, always: true) });
                return (o.Completed ? "ok" : o.ErrorCode) + ": " + string.Join(",", _srv.AuthLog.Select(a => a.Length > 0 ? "login" : "none"));
            }
            Eq("ok: none,login", await Ask($"https://login.test/auth/{size}"), "sent when the site asks");
            Eq("http:401: none", await Ask($"http://login.test/auth/{size}"), "never readable on the way");
            Eq("http:401: none", await Ask($"https://third.test/auth/{size}"), "not to another site");
            Eq("http:401: none,login,none", await Ask($"https://login.test/auth/redirect?to=https://third.test/auth/{size}"), "not to the site a redirect leads to");
        }
        finally { NetConfig.Configure(new AppSettings()); }
    }

    private static async Task TestGrabber()
    {
        async Task<string> Grab(int depth, params string[] types)
        {
            var files = await new SiteGrabber().RunAsync(new GrabberOptions { StartUrl = _srv.Base + "/site/index.html", Depth = depth, Extensions = types.ToList() }, CancellationToken.None);
            return string.Join("|", files.Select(f => f.Url.Replace(_srv.Base, "")).Order(StringComparer.Ordinal));
        }
        Eq("/files/a.zip|/files/pic.jpg", await Grab(0), "depth 0: start page only, css skipped");
        Eq("/dl.php?id=7&x=1|/files/a.zip|/files/b.pdf|/files/pic.jpg", await Grab(1), "depth 1 (+ a file behind dl.php)");
        Eq("/dl.php?id=7&x=1|/files/a.zip", await Grab(1, "zip"), "only zip (dl.php answers d.zip)");
        Eq("/dl.php?id=7&x=1|/files/a.zip|/files/c.zip", await Grab(2, ".zip"), "depth 2 reaches page3 (<base href>)");
        var found = await new SiteGrabber().RunAsync(new GrabberOptions { StartUrl = _srv.Base + "/site/index.html", Depth = 1 }, CancellationToken.None);
        Eq(_srv.Base + "/site/page2.html", found.Single(f => f.Url.EndsWith("b.pdf")).FoundOn, "page a file was found on");
    }

    private static async Task TestConvert()
    {
        var ffmpeg = new[] { "/usr/bin/ffmpeg", "/usr/local/bin/ffmpeg" }.FirstOrDefault(File.Exists);
        if (ffmpeg == null) { throw new SkippedException("no FFmpeg on this machine: conversion end-to-end skipped"); }
        var toolDir = Path.Combine(_work, "tools-conv");
        Directory.CreateDirectory(toolDir);
        File.CreateSymbolicLink(Path.Combine(toolDir, "ffmpeg.exe"), ffmpeg);
        var dir = Path.Combine(_work, "conv");
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "klip.webm");
        var make = Process.Start(new ProcessStartInfo(ffmpeg, ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=duration=3:size=320x240:rate=25",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=3", "-c:v", "libvpx-vp9", "-deadline", "realtime", "-c:a", "libopus", "-shortest", input]) { RedirectStandardError = true })!;
        await make.WaitForExitAsync();
        Assert(File.Exists(input), "test webm made");

        var conv = new MediaConverter(new ToolManager(toolDir));
        var progress = 0.0;
        conv.Progress = p => progress = Math.Max(progress, p);
        var mp4 = await conv.ConvertAsync(input, ConvertTarget.Mp4, CancellationToken.None);
        Eq(Path.Combine(dir, "klip.mp4"), mp4, "mp4 next to the input");
        var info = await conv.ProbeAsync(mp4, CancellationToken.None);
        Eq("h264", info.Video, "mp4 video");
        Eq("aac", info.Audio, "mp4 audio");
        Assert(info.Duration is { TotalSeconds: > 2.5 and < 3.5 }, "duration kept: " + info.Duration);
        Eq(1.0, progress, "progress reached 100 %");
        var mp3 = await conv.ConvertAsync(input, ConvertTarget.Mp3, CancellationToken.None);
        var a = await conv.ProbeAsync(mp3, CancellationToken.None);
        Eq("mp3", a.Audio, "mp3 audio");
        Eq(null, a.Video, "mp3 has no video");
        Assert(!Directory.EnumerateFiles(dir, "*.pdmconv*").Any(), "no temporary files left");
        var again = await conv.ConvertAsync(input, ConvertTarget.Mp4, CancellationToken.None);
        Eq(Path.Combine(dir, "klip (1).mp4"), again, "existing file is not overwritten");
    }

    /// <summary>A stand-in yt-dlp (a script, so not on Windows) that fails like YouTube does when given cookies
    /// (signed-in clients need a JavaScript runtime) and like Instagram does without them.</summary>
    private static async Task TestYtDlpCookieChoice()
    {
        var dir = FakeYtDlp.Install(Path.Combine(_work, "fake-ytdlp"));
        var tools = new ToolManager(dir);
        var cookies = new List<CookieData> { new() { Name = "SAPISID", Value = "x", Domain = ".youtube.com", Path = "/" } };
        string Calls() => string.Join(",", FakeYtDlp.Calls(dir));

        async Task<(DownloadOutcome, string)> Download(string url)
        {
            var folder = Path.Combine(_work, "fake-out-" + Guid.NewGuid().ToString("N")[..6]);
            var runner = new YtDlpRunner(tools, url, folder, new VideoOptions { Format = YtDlpRunner.FormatFor(720) }, null) { BrowserCookies = cookies };
            var outcome = await runner.RunAsync(CancellationToken.None);
            return (outcome, Calls());
        }

        var (yt, ytCalls) = await Download("https://www.youtube.com/watch?v=abc");
        Assert(yt.Completed, "YouTube completed: " + yt.Detail);
        Eq("N D", ytCalls, "YouTube: one run, no cookies");

        var (age, ageCalls) = await Download("https://www.youtube.com/watch?v=age");
        Assert(age.Completed, "age-limited completed: " + age.Detail);
        Eq("N D,C D", ageCalls, "YouTube age limit: plain first, then with cookies");

        var (ig, igCalls) = await Download("https://www.instagram.com/p/abc/");
        Assert(ig.Completed, "Instagram completed: " + ig.Detail);
        Eq("C D", igCalls, "login site: cookies first");

        Assert(!YtDlpRunner.CookiesFirst("https://youtu.be/abc") && !YtDlpRunner.CookiesFirst("https://m.youtube.com/watch?v=1") && YtDlpRunner.CookiesFirst("https://x.com/a/status/1"), "CookiesFirst");

        // Review finding 13: two videos that end up with the same file name in one folder. The second job must get its
        // own file ("video (1).mp4") instead of taking the first one's file as its result, and the first stays untouched.
        var sharedFolder = Path.Combine(_work, "fake-same-name");
        Directory.CreateDirectory(sharedFolder);
        File.WriteAllText(Path.Combine(sharedFolder, "video.mp4"), "someone else's file");
        var first = new YtDlpRunner(tools, "https://www.instagram.com/p/one/", sharedFolder, new VideoOptions { Format = YtDlpRunner.FormatFor(720) }, null) { BrowserCookies = cookies, JobId = Guid.NewGuid() };
        var second = new YtDlpRunner(tools, "https://www.instagram.com/p/two/", sharedFolder, new VideoOptions { Format = YtDlpRunner.FormatFor(720) }, null) { BrowserCookies = cookies, JobId = Guid.NewGuid() };
        Assert((await first.RunAsync(CancellationToken.None)).Completed && (await second.RunAsync(CancellationToken.None)).Completed, "both completed");
        Eq("someone else's file", File.ReadAllText(Path.Combine(sharedFolder, "video.mp4")), "an existing file is never replaced");
        Eq(Path.Combine(sharedFolder, "video (1).mp4"), first.OutputPath, "first job: its own file");
        Eq(Path.Combine(sharedFolder, "video (2).mp4"), second.OutputPath, "second job: its own file, not the first one's");
        Eq(1000L, new FileInfo(second.OutputPath!).Length, "second file has the second job's content");
        Assert(!Directory.Exists(YtDlpRunner.JobTempDir("https://www.instagram.com/p/two/", new VideoOptions { Format = YtDlpRunner.FormatFor(720) }, second.JobId)), "job folder cleaned up");

        // Info query ("Get qualities"): the same choice, and the other one when the first fails.
        Calls();
        var info = await YtDlpRunner.GetInfoAsync(tools, "https://www.youtube.com/watch?v=abc", false, CancellationToken.None, cookies);
        Eq("video", info.Title, "youtube info");
        Eq("N J", Calls(), "youtube info without cookies");
        var withLogin = await YtDlpRunner.GetInfoAsync(tools, "https://www.instagram.com/p/abc/", false, CancellationToken.None, cookies);
        Eq("video", withLogin.Title, "instagram info");
        Eq("C J", Calls(), "instagram info with cookies");
    }

    private static async Task TestVideoRecovery()
    {
        var dir = FakeYtDlp.Install(Path.Combine(_work, "fake-recovery"));
        var tools = new ToolManager(dir);
        var folder = Path.Combine(_work, "recovered");
        List<FakeYtDlp.Call> calls = [];
        List<string> names = [];
        string Calls() => string.Join(",", calls);
        async Task<DownloadOutcome> Get(string page, string? stream = null, string? title = null, bool own = false, long limit = 0, Guid job = default)
        {
            names = [];
            var runner = new YtDlpRunner(tools, page, folder, new VideoOptions { Format = YtDlpRunner.FormatFor(720), StreamUrl = stream, Title = title, OwnTitle = own }, "https://top.example/")
            {
                BrowserCookies = [new() { Name = "sid", Value = "x", Domain = ".unknown.example", Path = "/" }],
                Engine = new EngineOptions { Connections = 8, MaxRetries = 1 }, UserAgent = "Browser/9", RateLimitBytes = limit,
                JobId = job == default ? Guid.NewGuid() : job, FileNameChanged = names.Add,
            };
            var outcome = await runner.RunAsync(CancellationToken.None);
            calls = FakeYtDlp.Calls(dir);
            if (outcome.Completed) Assert(File.Exists(runner.OutputPath), "file is there: " + runner.OutputPath);
            return outcome;
        }

        // No connection, or not for this country: asking again (other cookies, own downloader, found stream) only costs time.
        Eq("network", (await Get("https://down.example/v", "https://cdn.example/a.m3u8")).ErrorCode, "no connection");
        Eq("C J", Calls(), "no connection: asked once, PDM's automatic retry does the rest");
        Eq(VideoErrors.Geo, (await Get("https://geo.example/v", "https://cdn.example/a.m3u8")).ErrorCode, "not in this country");
        Eq("C J", Calls(), "country block: asked once");
        Eq(VideoErrors.Unsupported, (await Get("https://unknown.example/watch")).ErrorCode, "a page yt-dlp does not know");
        Eq("C J,N J", Calls(), "unknown page: both cookie choices, no second run for its own downloader");

        // HLS: the answer of the first run is used for the download, pieces are fetched in parallel.
        Assert((await Get("https://hls.example/v")).Completed, "HLS video");
        Eq("C J,C D", Calls(), "HLS: two runs");
        Eq("8", calls[1].After("--concurrent-fragments"), "pieces at once");
        Assert(calls[1].After("--load-info-json") is { } info && !File.Exists(info) && !calls[1].Args.Contains("https://hls.example/v"), "the page is not read twice; its answer is deleted afterwards");
        Eq("https://top.example/", calls[1].After("--referer"), "top page as referer");
        Assert(!calls[0].Args.Contains("--user-agent"), "pages: yt-dlp's own browser name");
        Assert((await Get("https://hls.example/v", limit: 100_000)).Completed && calls[1].After("--concurrent-fragments") == null && calls[1].After("--limit-rate") == "100000", "with a speed limit one piece at a time");

        // The page does not work, but the browser has found the stream.
        Assert((await Get("https://unknown.example/watch", "https://cdn.example/live/master.m3u8", "AC/DC $HOME %(id)s ~ 100%")).Completed, "found stream");
        Eq("C J,C J,C D", Calls(), "page, then the stream");
        Eq("https://cdn.example/live/master.m3u8", calls[1].Args[^1], "the stream's address");
        Eq("https://unknown.example/watch", calls[1].After("--referer"), "the player's page as referer");
        Eq("Origin:https://unknown.example", calls[1].After("--add-headers"), "origin as the page's player sent it");
        Eq("Browser/9", calls[2].After("--user-agent"), "the browser's name");
        Eq("AC_DC $HOME %(id)s ~ 100% 720p.mp4", names[^1], "a stream has no title: the page's is used, and yt-dlp never sees it");
        Assert(names.All(n => n == names[^1]), "the same name while downloading: " + string.Join(" | ", names));
        Assert(!calls.Any(c => c.Args.Any(a => a.Contains("$HOME"))), "title not passed on");

        // A plain file goes through PDM's own engine.
        Assert((await Get("https://unknown.example/watch", _srv.Base + "/file/300000", "clip.mp4", own: true)).Completed, "found file");
        Eq("C J,C J", Calls(), "no download by yt-dlp");
        Eq("clip.mp4", names[^1], "a typed name stays as it is");
        Eq(300000L, new FileInfo(Path.Combine(folder, "clip.mp4")).Length, "whole file");

        // Interrupted while the stream was loading: the next try goes on with it instead of asking the page again.
        var job = Guid.NewGuid();
        Eq("network", (await Get("https://unknown.example/watch", "https://down.example/a.m3u8", job: job)).ErrorCode, "the stream's server is away");
        Eq("C J,C J", Calls(), "page and stream");
        Eq("network", (await Get("https://unknown.example/watch", "https://down.example/a.m3u8", job: job)).ErrorCode, "still away");
        Eq("C J", Calls(), "only the stream");
        // A stream that does not work either: the page's reason is the one to show.
        Eq(VideoErrors.Unsupported, (await Get("https://unknown.example/watch", "https://geo.example/a.m3u8")).ErrorCode, "page's reason");

        var failure = await Throws<VideoException>(() => YtDlpRunner.GetInfoAsync(tools, "https://geo.example/v", true, CancellationToken.None));
        Eq(VideoErrors.Geo, failure.Outcome.ErrorCode, "\"Get qualities\" says why, too");
    }

    private static async Task<T> Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T ex) { return ex; }
        throw new Exception("expected " + typeof(T).Name);
    }

    private static async Task TestGentleMode()
    {
        if (!OperatingSystem.IsWindows()) { throw new SkippedException("process priorities: Windows only"); }
        var dir = Path.Combine(_work, "gentle");
        Directory.CreateDirectory(dir);
        var url = _srv.Base + "/file/800000000?mode=plain";
        var normal = await GentleBench.MeasureAsync("normal", url, dir);
        var gentle = await GentleBench.MeasureAsync("gentle", url, dir);
        // Only for the log: Windows' own background mode, which 1.2.23 used.
        var background = await GentleBench.MeasureAsync("background", url, dir);
        Note($"normal priority:          {normal}");
        Note($"gentle mode (used):       {gentle}");
        Note($"background mode (1.2.23): {background}");
        Note($"normal priority again:    {await GentleBench.MeasureAsync("normal", url, dir)}"); // slower than at first: it is the machine
        // The child keeps touching 120 MB; whoever caps the memory cannot keep it in RAM.
        Assert(gentle.WorkingSetMB >= 100, $"memory is not capped: only {gentle.WorkingSetMB} MB of the window stayed in RAM");
        Assert(gentle.PageFaults < 10 * Math.Max(normal.PageFaults, 20_000), $"no constant paging: {gentle.PageFaults} page faults against {normal.PageFaults}");
    }

    private static async Task TestFileWork()
    {
        var settings = new AppSettings { DownloadFolder = Path.Combine(_work, "file work") };
        settings.Normalize();
        Assert(settings.GentleOnPc, "on unless switched off");
        var ui = new TestContext();
        using var mgr = new DownloadManager(settings, ui);
        Assert(mgr is { IsBusy: false, HasFileWork: false } && !GentleMode.IsOn, "nothing to do");
        var archive = ui.Do(mgr.StartFileWork);
        var conversion = ui.Do(mgr.StartFileWork);
        Assert(mgr is { IsBusy: true, HasFileWork: true, ActiveCount: 0 } && GentleMode.IsOn, "both run");
        if (OperatingSystem.IsWindows())
        {
            using var tool = WaitingProgram();
            Eq(ProcessPriorityClass.BelowNormal, tool.PriorityClass, "a tool's priority");
            await EndAsync(tool);
            // As high as the threads of ordinary programs (8): the window reacts although PDM's other work steps back.
            Eq((8, 6), (BasePriority(ui.Do(GetCurrentThreadId)), BasePriority(GetCurrentThreadId())), "the window's thread, another one");
        }
        ui.Do(archive.Dispose);
        ui.Do(archive.Dispose);
        Assert(mgr.IsBusy && GentleMode.IsOn, "the conversion still runs");
        ui.Do(conversion.Dispose);
        Assert(mgr is { IsBusy: false, HasFileWork: false } && !GentleMode.IsOn, "done");
        if (OperatingSystem.IsWindows()) Eq(8, BasePriority(ui.Do(GetCurrentThreadId)), "the window's thread afterwards");
        settings.GentleOnPc = false;
        using (mgr.StartFileWork()) Assert(mgr.IsBusy && !GentleMode.IsOn, "switched off in the settings");
    }

    private static int BasePriority(uint thread)
    {
        using var me = Process.GetCurrentProcess();
        return me.Threads.Cast<ProcessThread>().First(t => t.Id == thread).BasePriority;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    /// <summary>A program that runs until <see cref="EndAsync"/>: the system's "sort", which waits for the end of its input.</summary>
    private static Process WaitingProgram(string? copy = null)
    {
        var sort = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "sort.exe") : "/usr/bin/sort";
        if (copy != null) File.Copy(sort, copy, overwrite: true);
        return Process.Start(new ProcessStartInfo(copy ?? sort) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true })!;
    }

    private static async Task EndAsync(Process program)
    {
        program.StandardInput.Close();
        await program.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task TestHelperReplaced()
    {
        string helper = NativeHostRegistration.HostExePath, old = helper + ".old";
        byte[] first = Encoding.UTF8.GetBytes("first version"), second = Encoding.UTF8.GetBytes("second version"), third = Encoding.UTF8.GetBytes("third version");
        try
        {
            Directory.CreateDirectory(AppPaths.HostDir);
            using var running = WaitingProgram(copy: helper);
            NativeHostRegistration.EnsureHostExe(new MemoryStream(first));
            Assert(File.ReadAllBytes(helper).SequenceEqual(first), "replaced");
            Assert(!running.HasExited, "the old one goes on");
            NativeHostRegistration.EnsureHostExe(new MemoryStream(second)); // once more, while the name for the old one is still taken
            Assert(File.ReadAllBytes(helper) is var now && (now.SequenceEqual(second) || OperatingSystem.IsWindows() && now.SequenceEqual(first)), "a complete helper: " + Encoding.UTF8.GetString(now));
            await EndAsync(running);
            NativeHostRegistration.EnsureHostExe(new MemoryStream(third));
            Assert(File.ReadAllBytes(helper).SequenceEqual(third), "replaced again");
            Eq(Path.GetFileName(helper), string.Join(", ", Directory.GetFiles(AppPaths.HostDir).Select(Path.GetFileName)), "nothing else stays");
            var written = File.GetLastWriteTimeUtc(helper);
            await Task.Delay(50);
            NativeHostRegistration.EnsureHostExe(new MemoryStream(third));
            Eq(written, File.GetLastWriteTimeUtc(helper), "left alone when it is the same");
        }
        finally { Directory.Delete(AppPaths.HostDir, recursive: true); }
    }

    private static async Task TestPipe()
    {
        var name = "PDM.test." + Guid.NewGuid().ToString("N");
        using var server = new PipeServer(name, (req, _, _) => Task.FromResult<byte[]?>(Encoding.UTF8.GetBytes("{\"echo\":" + req.Length + "}")));
        server.Start();
        Assert(server.Running, "server running");
        var reply = await PipeClient.SendAsync(name, Encoding.UTF8.GetBytes("{\"type\":\"ping\"}"), TimeSpan.FromSeconds(2));
        Eq("{\"echo\":15}", Encoding.UTF8.GetString(reply!), "reply");
        // A second server with the same name must not be able to take over.
        using var squatter = new PipeServer(name, (_, _, _) => Task.FromResult<byte[]?>([]));
        squatter.Start();
        Assert(!squatter.Running, "second server with same name refused");
    }

    private static Task<byte[]?> TalkToHost(string hostExe, string origin, byte[] message) =>
        TalkToHost(hostExe, [origin, "--parent-window=0"], message);

    private static async Task<byte[]?> TalkToHost(string hostExe, string[] args, byte[] message)
    {
        var psi = new ProcessStartInfo(hostExe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdin = p.StandardInput.BaseStream;
        await PipeFraming.WriteAsync(stdin, message, CancellationToken.None);
        var reply = await PipeFraming.ReadAsync(p.StandardOutput.BaseStream, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        stdin.Close();
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        return reply;
    }

    private static async Task TestNativeHost(string hostExe)
    {
        // The host talks to the real per-user pipe name, so run a test server under that name.
        string? seenOrigin = null;
        using var server = new PipeServer(AppPaths.PipeName, (req, _, _) =>
        {
            var msg = BridgeProtocol.Parse(req, Allowed);
            using var doc = JsonDocument.Parse(req);
            seenOrigin = doc.RootElement.GetProperty("origin").GetString();
            return Task.FromResult<byte[]?>(msg is DownloadMessage d ? BridgeProtocol.Ok(d.Items.Count) : BridgeProtocol.Ok());
        });
        server.Start();
        if (!server.Running) throw new Exception("PDM app seems to be running (pipe name taken) — close it to run this test");
        var reply = await TalkToHost(hostExe, ExtensionInfo.Origin, Encoding.UTF8.GetBytes("{\"type\":\"download\",\"items\":[{\"url\":\"https://example.com/a.zip\"}]}"));
        using var r = JsonDocument.Parse(reply!);
        Assert(r.RootElement.GetProperty("ok").GetBoolean(), "ok");
        Eq(1, r.RootElement.GetProperty("accepted").GetInt32(), "accepted");
        Eq(ExtensionInfo.Origin, seenOrigin, "origin forwarded by host");
    }

    private static async Task TestNativeHostFirefox(string hostExe)
    {
        string? seenOrigin = null;
        using var server = new PipeServer(AppPaths.PipeName, (req, _, _) =>
        {
            using var doc = JsonDocument.Parse(req);
            seenOrigin = doc.RootElement.GetProperty("origin").GetString();
            return Task.FromResult<byte[]?>(BridgeProtocol.Parse(req, [ExtensionInfo.Origin, ExtensionInfo.FirefoxId]) is PingMessage ? BridgeProtocol.Ok() : BridgeProtocol.Error("type"));
        });
        server.Start();
        if (!server.Running) throw new Exception("PDM app seems to be running (pipe name taken) — close it to run this test");
        // Firefox starts the host with the path of its manifest and the calling add-on's ID.
        var reply = await TalkToHost(hostExe, [@"C:\x\com.pdm.host.firefox.json", ExtensionInfo.FirefoxId], Encoding.UTF8.GetBytes("{\"type\":\"ping\"}"));
        using var r = JsonDocument.Parse(reply!);
        Assert(r.RootElement.GetProperty("ok").GetBoolean(), "ok");
        Eq(ExtensionInfo.FirefoxId, seenOrigin, "Firefox add-on ID forwarded as origin");

        var psi = new ProcessStartInfo(hostExe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
        psi.ArgumentList.Add(@"C:\x\com.pdm.host.firefox.json");
        psi.ArgumentList.Add("someone-else@example.com");
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Eq(2, p.ExitCode, "another add-on is refused");
    }

    private static async Task TestNativeHostClosedByUser(string hostExe)
    {
        // No PDM is listening (a test server that is stopped again at once proves the pipe name is free).
        using (var probe = new PipeServer(AppPaths.PipeName, (_, _, _) => Task.FromResult<byte[]?>(BridgeProtocol.Ok())))
        {
            probe.Start();
            if (!probe.Running) throw new Exception("PDM app seems to be running (pipe name taken) — close it to run this test");
        }
        var flag = Path.Combine(Path.GetDirectoryName(hostExe)!, "closed-by-user.flag");
        File.WriteAllText(flag, "test");
        try
        {
            var capture = await TalkToHost(hostExe, ExtensionInfo.Origin, Encoding.UTF8.GetBytes("{\"type\":\"download\",\"source\":\"capture\",\"items\":[{\"url\":\"https://example.com/a.zip\"}]}"));
            using var c = JsonDocument.Parse(capture!);
            Eq("closed-by-user", c.RootElement.GetProperty("error").GetString(), "capture: PDM is not started again, the browser keeps the download");
            var ping = await TalkToHost(hostExe, ExtensionInfo.Origin, Encoding.UTF8.GetBytes("{\"type\":\"ping\"}"));
            using var p = JsonDocument.Parse(ping!);
            Eq("closed-by-user", p.RootElement.GetProperty("error").GetString(), "ping says why");
        }
        finally { File.Delete(flag); }
    }

    private static async Task TestNativeHostBadOrigin(string hostExe)
    {
        var psi = new ProcessStartInfo(hostExe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
        psi.ArgumentList.Add("chrome-extension://not-an-id/");
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Eq(2, p.ExitCode, "exit code for bad origin");
    }
}
