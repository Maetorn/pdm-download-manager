using System.Diagnostics;
using System.Text.RegularExpressions;
using PDM.Core;
using PDM.Core.Engine;
using PDM.Core.Models;

namespace PDM.Tests;

/// <summary>What the download list must never do: lose progress, mix up files, start too much, report too early.</summary>
internal static partial class Program
{
    /// <summary>A download list with its own thread, as in the app. <see cref="Do(Action{DownloadManager})"/> is a click in one of its windows.</summary>
    private sealed class TestList : IDisposable
    {
        private readonly TestContext _context = new();
        public DownloadManager Manager { get; }
        public string Folder => Manager.Settings.DownloadFolder;

        public TestList(string folder, int atOnce = 3, int connections = 4, Action? whileFlushing = null, Action? beforeWriting = null)
        {
            var settings = new AppSettings { DownloadFolder = Path.Combine(_work, folder), MaxConcurrentDownloads = atOnce, ProxyMode = ProxyMode.None, AutoRetry = false };
            settings.Normalize();
            settings.UseCategoryFolders = false; // everything in one folder
            Manager = new DownloadManager(settings, _context) { EngineOptionsOverride = () => new EngineOptions { Connections = connections, RetryDelayScale = 0.05, WhileFlushing = whileFlushing, BeforeWriting = beforeWriting } };
        }

        public T Do<T>(Func<DownloadManager, T> act) => _context.Do(() => act(Manager));
        public void Do(Action<DownloadManager> act) => _context.Do(() => act(Manager));

        public DownloadItem Add(string url, bool start = true) => Do(m => m.Add(new AddRequest { Url = url, StartNow = start, Folder = Folder }));

        /// <summary>Downloads until a part of the file is there, then pauses.</summary>
        public async Task<DownloadItem> AddHalfAsync(string url, long bytes)
        {
            var item = Add(url);
            Assert(await Until(() => item.DownloadedBytes >= bytes, 30), $"some of it is there: {item.Status} {item.Error} {item.DownloadedBytes}");
            Do(m => m.Pause(item));
            await Reaches(item, DownloadStatus.Paused);
            Eq(item.Segments.Sum(s => s.Position - s.Start), item.DownloadedBytes, "what the list shows is what is there");
            return item;
        }

        public async Task Reaches(DownloadItem item, DownloadStatus status, double seconds = 60) =>
            Assert(await Until(() => item.Status == status || item.Status == DownloadStatus.Error, seconds) && item.Status == status, $"{item.FileName} {status}: {item.Status} {item.Error}");

        /// <summary>How long the list's thread was busy since the last reset, in all and at most without a pause.</summary>
        public (TimeSpan Busy, TimeSpan Longest) Load() => (_context.Busy, _context.Longest);

        public void ResetLoad()
        {
            _context.Do(() => { }); // what was asked for before has been counted by then
            _context.Do(() => (_context.Busy, _context.Longest) = (default, default));
        }

        public string[] PartialFiles => Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*.pdmdl") : [];

        public void Dispose()
        {
            Do(m => m.PauseAll());
            Do(m => m.SaveAtOnce()).Wait(20_000); // nothing writes the list any more when the next test begins
            Manager.Dispose();
        }
    }

    private static async Task TestSameName()
    {
        const long size = 24L * 1024 * 1024;
        using var list = new TestList("same-name");
        string Url(string site, string mode = "slow") => $"{_srv.Base}/file/{size}/{site}/setup.exe?mode={mode}";
        var first = await list.AddHalfAsync(Url("a"), size / 4);
        var kept = first.DownloadedBytes;
        Assert(kept < size, "not finished yet");

        // Another file of the same name for later, then removed from the list again.
        var later = list.Add(Url("b"), start: false);
        list.Do(m => m.Remove(later, deleteFile: false));
        Eq(1, list.PartialFiles.Length, "partial files after another download of the same name was removed");

        // Another one of the same name, downloaded.
        var second = list.Add(Url("c", "etag2"));
        await list.Reaches(second, DownloadStatus.Completed);
        Eq(TestServer.ExpectedSha(size, 2), Sha(second.FullPath), "sha256 of the second");
        Eq(1, list.PartialFiles.Length, "partial files after another download of the same name was started");

        // One that is finished and whose file is gone, downloaded again.
        File.Delete(second.FullPath);
        list.Do(m => m.Restart([second]));
        Assert(await Until(() => second.Status != DownloadStatus.Completed || second.DownloadedBytes == 0, 5), "starts again");
        await list.Reaches(second, DownloadStatus.Completed);
        Eq(1, list.PartialFiles.Length, "partial files after a finished download of the same name was downloaded again");

        _srv.ResetCounters();
        var had = first.Segments;
        list.Do(m => m.Resume(first));
        await list.Reaches(first, DownloadStatus.Completed);
        WentOn(had);
        Eq(TestServer.ExpectedSha(size), Sha(first.FullPath), "sha256 of the first");
        Assert(first.FullPath != second.FullPath, "two files");
        Eq(0, list.PartialFiles.Length, "nothing left over");
    }

    private static async Task TestSameServerName()
    {
        using var list = new TestList("same-server-name", atOnce: 12, connections: 2);
        var items = list.Do(m => Enumerable.Range(0, 12).Select(i => m.Add(new AddRequest { Url = $"{_srv.Base}/file/{2_000_000 + i}/{i}?mode=name" })).ToList());
        Assert(await Until(() => items.All(i => i.FileName.StartsWith("na", StringComparison.Ordinal)), 20), "names from the server");
        Eq(items.Count, items.Select(i => i.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count(), "different names in the list from the start");
        foreach (var item in items) await list.Reaches(item, DownloadStatus.Completed);
        for (var i = 0; i < items.Count; i++) Eq(TestServer.ExpectedSha(2_000_000 + i), Sha(items[i].FullPath), "sha256 of " + items[i].FileName);
        Eq(items.Count, items.Select(i => i.FullPath).Distinct(StringComparer.OrdinalIgnoreCase).Count(), "different names");
        Eq(0, list.PartialFiles.Length, "nothing left over");
    }

    /// <summary>What a list looks like after years.</summary>
    private static List<DownloadItem> OldRecords(int count) => Enumerable.Range(0, count).Select(i => new DownloadItem
    {
        Url = $"https://example.com/archive/{i}/some-longer-file-name-{i}.zip", FinalUrl = $"https://cdn.example.com/a/{i}/some-longer-file-name-{i}.zip?token={i:x32}",
        PageUrl = "https://example.com/archive/index.html", Referrer = "https://example.com/archive/index.html", FileName = $"some-longer-file-name-{i}.zip",
        Folder = @"C:\Users\somebody\Downloads\Compressed", TotalBytes = 1_000_000 + i, DownloadedBytes = 1_000_000 + i, Status = DownloadStatus.Completed,
        ContentType = "application/zip", ETag = "\"v1\"", CreatedAt = DateTime.Now.AddHours(-i), CompletedAt = DateTime.Now.AddHours(-i), QueueOrder = count - i,
    }).ToList();

    /// <summary>500 links at once with 10,000 finished downloads in the list: what a click on "Download" for all of them means.</summary>
    private static async Task TestManyLinks()
    {
        const int records = 10_000, links = 500, atOnce = 3;
        using var list = new TestList("many", atOnce);
        list.Do(m => { foreach (var item in OldRecords(records)) m.Items.Add(item); });
        var requests = Enumerable.Range(0, links).Select(i => new AddRequest { Url = $"{_srv.Base}/file/{20_000 + i}/{i}/part{i}.bin" }).ToList();

        // The browser hands them over; the window compares them with the list; the user presses "Download".
        var (handOver, saved, compare, download) = list.Do(m =>
        {
            var clock = Stopwatch.StartNew();
            var pending = m.AddPending(requests);
            var saved = m.SaveAtOnce();
            var handOver = clock.Elapsed;
            clock.Restart();
            var known = m.Duplicates(pending);
            Assert(requests.All(r => known(r.Url) == null) && known(m.Items[^1].Url) == m.Items[^1], "which are in the list already");
            var compare = clock.Elapsed;
            clock.Restart();
            foreach (var r in requests) r.Folder = list.Folder;
            m.AddAll(requests);
            m.Remove(pending, deleteFiles: false);
            return (handOver, saved, compare, clock.Elapsed);
        });
        Assert(await saved.WaitAsync(TimeSpan.FromSeconds(20)), "saved");
        Eq(records + links, list.Manager.Items.Count, "in the list");
        var items = list.Do(m => m.Items.Take(links).ToList());
        var most = 0;
        list.ResetLoad();
        var run = Stopwatch.StartNew();
        for (; run.Elapsed.TotalSeconds < 100 && !items.All(i => i.Status == DownloadStatus.Completed); await Task.Delay(5)) most = Math.Max(most, list.Do(m => items.Count(i => i.IsActive)));
        Assert(items.All(i => i.Status == DownloadStatus.Completed), "all there: " + string.Join(", ", items.GroupBy(i => i.Status + " " + i.Error).Select(g => $"{g.Count()} {g.Key}")));
        var (busy, longest) = list.Load();
        Note($"hand-over {handOver.TotalMilliseconds:F0} ms, comparing with the list {compare.TotalMilliseconds:F0} ms, \"Download\" {download.TotalMilliseconds:F0} ms; " +
             $"then {run.Elapsed.TotalSeconds:F1} s for {links} files: the window's thread was busy for {busy.TotalMilliseconds:F0} ms, at most {longest.TotalMilliseconds:F0} ms at a time");
        Log.Flush();
        Note(Steps("part"));
        Eq(atOnce, most, "at the same time in the list");
        Assert(_srv.MaxConcurrent <= atOnce + 2, $"at the same time on the server: {_srv.MaxConcurrent}"); // it may still be busy with the end of one when the next begins
        Assert(handOver.TotalMilliseconds < 1000 && compare.TotalMilliseconds < 500 && download.TotalMilliseconds < 1000, "quick enough for a window");
        for (var i = 0; i < links; i += 50) Eq(TestServer.ExpectedSha(20_000 + i), Sha(Path.Combine(list.Folder, $"part{i}.bin")), "sha256");
        Eq(0, list.PartialFiles.Length, "nothing left over");
        await list.Do(m => m.SaveAtOnce());
        Eq(records + links, Store.LoadDownloads().Count, "saved");

        // "Download again" for ten of them, and all others out of the list.
        var again = items.Take(10).ToList();
        most = 0;
        list.Do(m => { m.Restart(again); most = m.ActiveCount; });
        Eq(atOnce, most, "at the same time after \"Download again\"");
        foreach (var item in again) await list.Reaches(item, DownloadStatus.Completed);
        var clear = Stopwatch.StartNew();
        list.Do(m => m.Remove(m.Items.Except(again).ToList(), deleteFiles: false));
        Note($"taking {records + links - 10:N0} out of the list: {clear.ElapsedMilliseconds} ms");
        Eq(10, list.Manager.Items.Count, "left");
    }

    private static async Task TestQueueWaitsForBrowser()
    {
        using var list = new TestList("waits-for-browser", atOnce: 2);
        var finished = 0;
        list.Manager.QueueFinished += _ => finished++;
        var relayed = list.Do(m => m.Add(new AddRequest { Url = "http://blocked.test/file/300000", BrowserId = FakeBrowser.Opera, ViaBrowser = true, StartNow = false }));
        var last = list.Add($"{_srv.Base}/file/{24L * 1024 * 1024}?mode=slow", start: false);
        list.Do(m => m.StartQueue());
        Assert(await Until(() => DownloadManager.WaitsForBrowser(relayed), 30), "waits for its browser: " + relayed.Status + " " + relayed.Error);
        await list.Reaches(last, DownloadStatus.Completed);
        // Tried again without the browser: now the one that waits is also the last one that ends.
        list.Do(m => m.StartQueue());
        Assert(relayed.IsActive && await Until(() => DownloadManager.WaitsForBrowser(relayed), 30), "waits again: " + relayed.Status + " " + relayed.Error);
        await Task.Delay(300);
        Eq(0, finished, "\"queue finished\" while a download waits for the browser");
        using var opera = FakeBrowser.Connect(list.Manager.Browsers, _srv);
        await list.Reaches(relayed, DownloadStatus.Completed);
        Assert(await Until(() => finished > 0), "finished when the browser is back");
        await Task.Delay(300);
        Eq(1, finished, "\"queue finished\"");
    }

    /// <summary>Lists from before 1.2.41 do not say which unfinished file is whose.</summary>
    private static async Task TestOldList()
    {
        const long size = 24L * 1024 * 1024;
        DownloadItem half, never;
        using (var before = new TestList("old-list"))
        {
            half = await before.AddHalfAsync($"{_srv.Base}/file/{size}/old/setup.exe?mode=slow", size / 4);
            never = before.Add($"{_srv.Base}/file/{size}/new/setup.exe?mode=slow", start: false);
            Eq(half.FullPath, never.FullPath, "both are called the same");
            await before.Do(m => m.ShutdownAsync());
            File.Move(before.PartialFiles.Single(), half.FullPath + ".pdmdl");
        }
        var json = File.ReadAllText(Store.DownloadsPath);
        var old = Regex.Replace(json, @"\s*""partFile"":\s*""[^""]*"",", "", RegexOptions.IgnoreCase);
        Assert(old.Length < json.Length, "the list names the unfinished file");
        File.WriteAllText(Store.DownloadsPath, old);

        using var list = new TestList("old-list");
        list.Do(m => m.Load());
        list.Do(m => m.Remove(m.Items.Single(i => i.Id == never.Id), deleteFile: true));
        Eq(1, list.PartialFiles.Length, "partial files after the other one was removed");
        var again = list.Manager.Items.Single();
        _srv.ResetCounters();
        list.Do(m => m.Resume(again));
        await list.Reaches(again, DownloadStatus.Completed);
        WentOn(half.Segments);
        Eq(TestServer.ExpectedSha(size), Sha(again.FullPath), "sha256");
        Eq(0, list.PartialFiles.Length, "nothing left over");
    }

    /// <summary>Windows shuts down while a download that has got far already is just connecting again.</summary>
    private static async Task TestSaveWhileConnecting()
    {
        const long size = 24L * 1024 * 1024;
        using var list = new TestList("save-connecting");
        var item = await list.AddHalfAsync($"{_srv.Base}/file/{size}?mode=slow", size / 4);
        var kept = item.DownloadedBytes;
        list.Do(m => m.RefreshUrl(item, $"{_srv.Base}/file/{size}?mode=hang"));
        Assert(await Until(() => item.Status == DownloadStatus.Connecting), "connecting: " + item.Status);
        list.Do(m => m.SaveNow());
        var saved = Store.LoadDownloads().Single(i => i.Id == item.Id);
        Eq(kept, saved.Segments.Sum(s => s.Position - s.Start), "saved progress");
        Assert(File.Exists(saved.PartFile), "and its file");
    }

    /// <summary>Windows shuts down while the disk has so much to write that a partial file would take many seconds.</summary>
    private static async Task TestSaveOnBusyDisk()
    {
        const long size = 24L * 1024 * 1024;
        using var written = new ManualResetEventSlim(true);
        using var list = new TestList("save-busy", whileFlushing: () => written.Wait(20_000));
        static long Progress(DownloadItem item) => item.Segments.Sum(s => s.Position - s.Start);
        var item = list.Add($"{_srv.Base}/file/{size}?mode=slow");
        Assert(await Until(() => item.DownloadedBytes > size / 8, 20), "it runs");
        list.Do(m => m.SaveNow());
        var before = Progress(Store.LoadDownloads().Single(i => i.Id == item.Id));
        Assert(before > size / 16, $"progress saved: {before}");

        written.Reset();
        Assert(await Until(() => item.DownloadedBytes > before + size / 8, 20), "goes on");
        var clock = Stopwatch.StartNew();
        list.Do(m => m.SaveNow());
        Assert(clock.Elapsed.TotalSeconds < 10, $"Windows waited {clock.Elapsed.TotalSeconds:F1} s");
        Eq(before, Progress(Store.LoadDownloads().Single(i => i.Id == item.Id)), "the progress that is surely on the disk");
        written.Set();
        await list.Reaches(item, DownloadStatus.Completed);
        Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
    }

    private static async Task TestWritingFails()
    {
        const long size = 24L * 1024 * 1024;
        var fails = false;
        using var list = new TestList("writing-fails", beforeWriting: () => { if (Volatile.Read(ref fails)) throw new IOException("the disk is gone"); });
        list.Do(m => m.Settings.AutoRetry = true);
        var item = list.Add($"{_srv.Base}/file/{size}?mode=slow");
        Assert(await Until(() => item.DownloadedBytes > size / 8, 20), "it runs");
        _srv.ResetCounters();
        Volatile.Write(ref fails, true);
        Assert(await Until(() => item.Status == DownloadStatus.Error, 20), "it stops: " + item.Status);
        Eq("fs", item.Error, "error");
        Eq(null, item.RetryAt, "no automatic retry");
        Eq(0, _srv.Ranges.Count(), "asked the server again");
        Assert(item.DownloadedBytes > size / 8, "what was there before stays");

        Volatile.Write(ref fails, false);
        var had = item.Segments;
        list.Do(m => m.Resume(item));
        await list.Reaches(item, DownloadStatus.Completed);
        WentOn(had);
        Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
    }

    /// <summary>Every portion costs a read from the network, so thousands of tiny ones keep the PC busy at any speed.</summary>
    private static async Task TestLimiterPortions()
    {
        foreach (var (connections, rate) in new[] { (24, 50_000_000L), (8, 1_000_000L) })
        {
            var limiter = new SpeedLimiter { BytesPerSecond = rate };
            using var me = Process.GetCurrentProcess();
            var (cpu, clock) = (me.TotalProcessorTime, Stopwatch.StartNew());
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            long bytes = 0, portions = 0;
            await Task.WhenAll(Enumerable.Range(0, connections).Select(_ => Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        Interlocked.Add(ref bytes, await limiter.AcquireAsync(1_000_000, stop.Token));
                        Interlocked.Increment(ref portions);
                    }
                }
                catch (OperationCanceledException) { }
            })));
            var seconds = clock.Elapsed.TotalSeconds;
            Note($"{connections} connections, {rate / 1e6:F0} MB/s: {bytes / seconds / 1e6:F2} MB/s in {portions / seconds:F0} portions a second of {bytes / (double)portions:F0} bytes, {(me.TotalProcessorTime - cpu) / clock.Elapsed:P0} of a core");
            Assert(bytes / seconds > rate * 0.9 && bytes / seconds < rate * 1.15, "the limit is reached and kept");
            Assert(portions / seconds < 5000 && bytes / portions >= 1000, "crumbs");
        }
    }

    /// <summary>Not part of the suite: "--soak=30" downloads for 30 minutes at 50 MB/s ("--soak=30@1000": at 1 MB/s, 0: no limit) and says every minute how the process is doing.</summary>
    private static async Task TestSoak(int minutes, int limitKBps)
    {
        const long size = 3_000_000_000;
        using var list = new TestList("soak", connections: 8);
        list.Do(m => { m.Settings.SpeedLimitKBps = limitKBps; m.ApplySettings(m.Settings); });
        var (clock, begun, done, first) = (Stopwatch.StartNew(), 0, 0, (Memory: 0L, Threads: 0, Handles: 0));
        using var me = Process.GetCurrentProcess();
        for (var minute = 1; minute <= minutes; minute++)
        {
            list.ResetLoad();
            var (cpu, long0) = (me.TotalProcessorTime, clock.Elapsed);
            while (clock.Elapsed < TimeSpan.FromMinutes(minute))
            {
                foreach (var item in list.Do(m => m.Items.ToList()))
                {
                    Assert(item.Status != DownloadStatus.Error, item.FileName + ": " + item.Error);
                    if (item.Status != DownloadStatus.Completed) continue;
                    Eq(size, new FileInfo(item.FullPath).Length, "length");
                    if (done++ % 5 == 0) Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
                    File.Delete(item.FullPath);
                    list.Do(m => m.Remove(item, deleteFile: false));
                }
                while (list.Do(m => m.Items.Count) < 3) list.Add($"{_srv.Base}/file/{size}/soak{begun++}.bin");
                await Task.Delay(500);
            }
            me.Refresh();
            var now = (Memory: me.PrivateMemorySize64 / 1_000_000, Threads: me.Threads.Count, Handles: OperatingSystem.IsWindows() ? me.HandleCount : Directory.GetFiles("/proc/self/fd").Length);
            if (minute == Math.Min(3, minutes)) first = now;
            Console.WriteLine($"{minute} min: {done} files done, resident {me.WorkingSet64 / 1_000_000} MB, managed {GC.GetTotalMemory(false) / 1_000_000} MB, {now.Threads} threads, {now.Handles} handles, " +
                              $"CPU {(me.TotalProcessorTime - cpu) / (clock.Elapsed - long0) / Environment.ProcessorCount:P0} with the server, list's thread at most {list.Load().Longest.TotalMilliseconds:F0} ms at a time");
            Assert(minute <= 3 || now.Memory < first.Memory + 150 && now.Threads < first.Threads + 40 && now.Handles < first.Handles + 60, $"grows: {first} → {now}");
        }
    }

    private static async Task TestExitOnBusyDisk()
    {
        const long size = 24L * 1024 * 1024;
        static long Progress(DownloadItem item) => item.Segments.Sum(s => s.Position - s.Start);
        foreach (var savedBefore in new[] { true, false })
        {
            using var written = new ManualResetEventSlim(savedBefore);
            using var list = new TestList("exit-busy-" + savedBefore, whileFlushing: () => written.Wait(30_000));
            var item = list.Add($"{_srv.Base}/file/{size}?mode=slow");
            Assert(await Until(() => item.DownloadedBytes > size / 8, 20), "it runs");
            if (savedBefore) list.Do(m => m.SaveNow());
            var before = Progress(item);
            Eq(savedBefore, before > 0, "saved before");
            written.Reset();
            Assert(await Until(() => item.DownloadedBytes > before + size / 8, 20), "goes on");
            list.Do(m => m.SaveNow()); // the disk is busy with this
            var clock = Stopwatch.StartNew();
            await list.Do(m => m.ShutdownAsync());
            Assert(clock.Elapsed.TotalSeconds < 10, $"PDM ended after {clock.Elapsed.TotalSeconds:F1} s");
            var noted = Store.LoadDownloads().Single(i => i.Id == item.Id);
            Eq(before, Progress(noted), "the progress that is surely on the disk");
            Eq(before, noted.DownloadedBytes, "what the list shows");
            Eq(DownloadStatus.Queued, noted.Status, "goes on next time");
            written.Set();
        }
    }

    /// <summary>The user removes a running download and ends PDM at once, while the disk is busy with its file.</summary>
    private static async Task TestRemoveThenExit()
    {
        using var written = new ManualResetEventSlim();
        using var list = new TestList("remove-exit", whileFlushing: () => written.Wait(20_000));
        var item = list.Add($"{_srv.Base}/file/{24 * 1024 * 1024}?mode=slow");
        Assert(await Until(() => item.DownloadedBytes > 1_000_000, 20) && list.PartialFiles.Length == 1, "it runs");
        list.Do(m => m.SaveNow()); // gives up after 3 seconds, the writing goes on
        list.Do(m => m.Remove(item, deleteFile: false));
        var exit = list.Do(m => m.ShutdownAsync());
        await Task.Delay(500);
        Assert(!exit.IsCompleted, "PDM ends when the file is gone");
        written.Set();
        await exit;
        Eq(0, list.PartialFiles.Length, "left in the folder");
    }

    /// <summary>After a slow save PDM waits before the next one. A crash in that time must not cost a big file that is finished.</summary>
    private static async Task TestBigFileSavedAtOnce()
    {
        const long size = 100_000_000;
        using var list = new TestList("big-file");
        DirectoryInfo? there = null; // not while the list is just being written
        Assert(await Until(() => { try { there = Directory.CreateDirectory(Store.DownloadsPath + ".tmp"); } catch (IOException) { } return there != null; }, 10), "in the way");
        var clock = Stopwatch.StartNew();
        var save = list.Do(m => m.Save());
        await Task.Delay(1000);
        there!.Delete();
        Assert(await save && clock.Elapsed.TotalSeconds > 1.5, $"a slow save: {clock.Elapsed.TotalSeconds:F1} s");

        var item = list.Add($"{_srv.Base}/file/{size}/big.iso");
        await list.Reaches(item, DownloadStatus.Completed, 15);
        Assert(await Until(() => Store.LoadDownloads().SingleOrDefault(i => i.Id == item.Id)?.Status == DownloadStatus.Completed, 10), "finished in the list on the disk");
        Assert(clock.Elapsed.TotalSeconds < 18, $"too late to tell: {clock.Elapsed.TotalSeconds:F1} s");
    }

    /// <summary>Also while something else writes to it.</summary>
    private static byte[] ReadOpenFile(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>PDM or the PC crashes just after a download had to start over: what is on the disk at that moment has to fit together.</summary>
    private static async Task TestCrashAfterStartingOver()
    {
        const long size = 24L * 1024 * 1024;
        foreach (var why in new[] { "the server has another file", "the partial file was deleted" })
        {
            var folder = "crash-" + why.Split(' ')[1];
            var changed = why.Contains("server");
            string Url(string mode) => $"{_srv.Base}/file/{size}/{folder}/disk.img?mode={mode}";
            var list = new TestList(folder);
            var item = await list.AddHalfAsync(Url("slow"), size / 2);
            Eq(1, list.PartialFiles.Length, "partial files");
            if (!changed) File.Delete(list.PartialFiles[0]);
            _srv.ResetCounters();
            list.Do(m => m.RefreshUrl(item, Url(changed ? "etag2,crawl" : "crawl")));
            Assert(await Until(() => _srv.BytesServed > 100_000 && item.Status == DownloadStatus.Downloading, 20), $"{why}: loads again: {item.Status} {item.Error}");
            // The list as the timer writes it a few times a minute, and the files, at this moment …
            Assert(await list.Do(m => m.Save()).WaitAsync(TimeSpan.FromSeconds(20)), "saved");
            var disk = Directory.GetFiles(list.Folder).Append(Store.DownloadsPath).ToDictionary(f => f, ReadOpenFile);
            await list.Do(m => m.ShutdownAsync());
            list.Dispose();
            // … are what PDM finds when it starts after the crash.
            foreach (var file in Directory.GetFiles(list.Folder)) File.Delete(file);
            foreach (var (file, bytes) in disk) File.WriteAllBytes(file, bytes);
            File.WriteAllText(Store.DownloadsPath, File.ReadAllText(Store.DownloadsPath).Replace("crawl", "slow"));
            using var after = new TestList(folder);
            after.Do(m => m.Load());
            var again = after.Manager.Items.Single(i => i.Id == item.Id);
            after.Do(m => m.Resume(again));
            await after.Reaches(again, DownloadStatus.Completed);
            Eq(TestServer.ExpectedSha(size, changed ? 2 : 0), Sha(again.FullPath), $"{why}: sha256 after the crash");
            Eq(0, after.PartialFiles.Length, "nothing left over");
        }
    }
}
