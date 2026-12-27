using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using PDM.Core.Models;
using PDM.Core.Relay;
using PDM.Core.Security;
using PDM.Core.Video;

namespace PDM.Core.Engine;

/// <summary>
/// Owns the download list and runs jobs. All public members must be called on the owner thread
/// (the UI thread); engine callbacks are marshalled back through the SynchronizationContext.
/// </summary>
public sealed class DownloadManager : IDisposable
{
    private sealed class Running
    {
        public required DownloadItem Item;
        public required CancellationTokenSource Cts;
        public HttpDownloader? Http;
        public YtDlpRunner? Video;
        public RelayRoute? Route;
        public Task? Task;
        /// <summary>The unfinished file (<see cref="DownloadItem.PartFile"/>, known here before the list hears of a new one).</summary>
        public volatile string? PartFile;
        /// <summary>The final name this run has chosen, kept from others while it lasts (<see cref="_chosen"/>).</summary>
        public string? Chosen;
        public long LastBytes;
        public DateTime LastTick = DateTime.UtcNow;
        public double Speed;
        /// <summary>Stopped only to start again at once; from zero, or with what is there.</summary>
        public bool StartAgain, FromZero;
        /// <summary>This download's own limit (the global one applies as well).</summary>
        public readonly SpeedLimiter Limiter = new();
        /// <summary>When this run began, when the server's answer was there and when the last byte was (0: not known), for the log.</summary>
        public readonly long Began = Stopwatch.GetTimestamp();
        public long Answered, Loaded;

        /// <summary>Where the time went, as text for the log.</summary>
        public string Times()
        {
            var now = Stopwatch.GetTimestamp();
            static double Seconds(long from, long to) => Stopwatch.GetElapsedTime(from, to).TotalSeconds;
            return Answered == 0 || Loaded == 0 ? FormattableString.Invariant($"in {Seconds(Began, now):F2} s")
                : FormattableString.Invariant($"in {Seconds(Began, now):F2} s: answer after {Seconds(Began, Answered):F2} s, loading {Seconds(Answered, Loaded):F2} s, renaming and virus scan {Seconds(Loaded, now):F2} s");
        }
    }

    private readonly SynchronizationContext? _ctx;
    private readonly object _inlineGate = new();
    private readonly Dictionary<Guid, Running> _running = new();
    /// <summary>Final names of downloads that start at the same moment and do not see each other's in the list yet.</summary>
    private readonly HashSet<string> _chosen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _tickTimer;
    private readonly Timer _saveTimer;
    private volatile bool _dirty;
    private long _queueCounter;
    private bool _disposed;

    public ObservableCollection<DownloadItem> Items { get; } = new();
    public AppSettings Settings { get; private set; }
    public SpeedLimiter GlobalLimiter { get; } = new();
    public ToolManager Tools { get; }
    /// <summary>The browsers that can fetch for PDM at the moment.</summary>
    public RelayHub Browsers { get; } = new();

    /// <summary>Raised on the owner thread.</summary>
    public event Action<DownloadItem>? Completed;
    public event Action<DownloadItem>? Failed;
    /// <summary>Finished downloads and totals (also after they leave the list).</summary>
    public History History { get; } = new();

    /// <summary>A queue has nothing left to download (queue id).</summary>
    public event Action<string>? QueueFinished;

    public double TotalSpeed { get; private set; }
    public int ActiveCount => _running.Count;

    /// <summary>How long the owner thread, the window's, let something wait at most while downloads run; the reader sets it back.</summary>
    public TimeSpan LongestWait { get; set; }
    private int _tickWaits;

    /// <summary>Test hook: engine options factory.</summary>
    public Func<EngineOptions>? EngineOptionsOverride { get; set; }

    public DownloadManager(AppSettings settings, SynchronizationContext? context, ToolManager? tools = null)
    {
        Settings = settings;
        _ctx = context;
        Tools = tools ?? new ToolManager(AppPaths.ToolsDir);
        ApplySettings(settings);
        // Idle (nothing running, no retry waiting) the timer does not wake the UI thread at all.
        _tickTimer = new Timer(_ =>
        {
            if (_running.Count == 0 && !_retriesPending && TotalSpeed <= 0) return;
            if (Interlocked.Exchange(ref _tickWaits, 1) == 1) return; // the UI thread has not come to the last one yet
            var asked = Stopwatch.GetTimestamp();
            Post(() =>
            {
                Volatile.Write(ref _tickWaits, 0);
                var waited = Stopwatch.GetElapsedTime(asked);
                if (waited > LongestWait) LongestWait = waited;
                Tick();
            });
        }, null, 500, 500);
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        Browsers.Connected += client => Post(() => ContinueWithBrowser(client));
        _saveTimer = new Timer(_ =>
        {
            SaveCheckpoint();
            if (!Browsers.IsEmpty) Post(() => LetBrowsersGo(TimeSpan.FromSeconds(20)));
        }, null, 5000, 5000);
    }

    public void ApplySettings(AppSettings settings)
    {
        Settings = settings;
        GlobalLimiter.BytesPerSecond = settings.SpeedLimitKBps * 1024L;
        if (_browserRoute != settings.BrowserRoute)
        {
            _browserRoute = settings.BrowserRoute;
            // What waits for the browser tries again under the new rule.
            foreach (var r in _running.Values.Where(r => r.Route?.IsWaiting == true).ToList()) StartAgain(r);
            foreach (var item in Items.Where(WaitsForBrowser).ToList()) Resume(item);
        }
        Pump();
        UpdateGentleMode();
    }

    private BrowserRoute _browserRoute;

    /// <summary>Low priority exactly while something downloads, is unpacked or converted (setting "keep the PC responsive").
    /// Switched on before a download opens its file, because the disk priority is set on the open file.</summary>
    private void UpdateGentleMode()
    {
        var want = Settings.GentleOnPc && IsBusy;
        if (want == GentleMode.IsOn) return;
        if (!GentleMode.Set(want)) Log.Warn("Priority not changed");
        // Not for this thread, the window's: it has little to do, but is to react like that of any other program (Highest in a
        // process of low priority is what Normal is in others).
        else if (_ctx != null) Thread.CurrentThread.Priority = want ? ThreadPriority.Highest : ThreadPriority.Normal;
    }

    private int _fileWork;

    /// <summary>A finished file is being unpacked or converted.</summary>
    public bool HasFileWork => _fileWork > 0;

    /// <summary>Exiting now would cut something off.</summary>
    public bool IsBusy => _running.Count > 0 || HasFileWork;

    /// <summary>Unpacking or converting begins; it ends when the result is disposed.</summary>
    public IDisposable StartFileWork()
    {
        _fileWork++;
        UpdateGentleMode(); // before a tool starts: it inherits the priority
        return new FileWork(this);
    }

    private sealed class FileWork(DownloadManager manager) : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            if (_ended) return;
            _ended = true;
            manager._fileWork--;
            manager.UpdateGentleMode();
        }
    }

    // ---------------- loading / saving ----------------

    public void Load()
    {
        foreach (var item in Store.LoadDownloads())
        {
            if (item.Status is DownloadStatus.Downloading or DownloadStatus.Connecting)
                item.Status = DownloadStatus.Queued; // resume what was running when the app closed
            else if (item.Status == DownloadStatus.Processing)
                item.Status = DownloadStatus.Error;
            if (item.Status != DownloadStatus.Completed && item.Segments.Count > 0)
                item.DownloadedBytes = item.Segments.Sum(s => Math.Max(0, Math.Min(s.Position, s.End + 1) - s.Start));
            _queueCounter = Math.Max(_queueCounter, item.QueueOrder);
            Items.Add(item);
        }
        FindOldPartFiles();
        Pump();
    }

    /// <summary>Lists from before 1.2.41 do not name the unfinished file: it was the final name with ".pdmdl", which several
    /// downloads could take for theirs. It belongs to the one that got furthest. (Whether it is still there turns out when that
    /// one goes on: a drive that does not answer must not hold up the start of PDM.)</summary>
    private void FindOldPartFiles()
    {
        var known = Items.Select(i => i.PartFile).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Items.Where(i => i is { PartFile: null, Kind: DownloadKind.Http, FullPath.Length: > 0 } && i.Status != DownloadStatus.Completed
                                              && (i.Segments.Count > 0 || i.FinalUrl != null)).OrderByDescending(i => i.DownloadedBytes))
        {
            var part = item.FullPath + FileNames.PartFileEnding;
            if (known.Add(part)) item.PartFile = part;
        }
    }

    private readonly BackgroundSaver<List<DownloadItem>> _saver = new("list", Store.SaveDownloads);
    private int _saveTick;
    private int _checkpointing;

    /// <summary>
    /// How often the partial files are forced to the disk, so that a power cut or crash loses at most this much. Each
    /// time the disk has to stop and write everything it holds back, which slows the whole PC down for a moment on a hard
    /// disk: every 5 s (until 1.2.23) was far too often.
    /// </summary>
    public static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Shortest time between two saves nobody waits for; up to the second value when writing the list takes long, so that it does
    /// not keep the disk busy for more than a tenth of the time. When many downloads begin, end or leave the list one after
    /// another, one save for all of them does.
    /// </summary>
    private const int SaveIntervalMs = 1000, LongestSaveIntervalMs = 30_000;
    private const long BigFile = 100_000_000;

    private TaskCompletionSource<bool>? _saveAsked; // asked for, not begun yet; owner thread
    private long _nextSave; // Environment.TickCount64

    /// <summary>Writes the list in the background, now or within a second together with what changes until then. The result
    /// tells whether it is on the disk. Owner thread.</summary>
    public Task<bool> Save()
    {
        if (_saveAsked != null) return _saveAsked.Task;
        var asked = _saveAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Begin() => Post(() => { if (!_disposed) WriteList(); });
        var wait = Volatile.Read(ref _nextSave) - Environment.TickCount64;
        if (wait <= 0) Begin();
        else Task.Delay((int)wait).ContinueWith(_ => Begin(), TaskScheduler.Default);
        return asked.Task;
    }

    /// <summary>For those who wait for the result: begins at once. Only when it is true may the browser drop its own copy.</summary>
    public Task<bool> SaveAtOnce()
    {
        var saved = Save();
        WriteList();
        return saved;
    }

    private void WriteList()
    {
        if (_saveAsked is not { } asked) return;
        _saveAsked = null;
        _dirty = false;
        var began = Environment.TickCount64;
        Volatile.Write(ref _nextSave, began + SaveIntervalMs);
        _saver.Save(Items.Select(i => i.Copy()).ToList()).ContinueWith(t =>
        {
            var now = Environment.TickCount64;
            Volatile.Write(ref _nextSave, now + Math.Clamp(9 * (now - began), SaveIntervalMs, LongestSaveIntervalMs)); // the PC may have slept meanwhile
            if (!t.Result) _dirty = true; // not written: the timer tries again
            asked.SetResult(t.Result);
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// Everything to the disk now, partial files included, and waits for it (Windows is shutting down). When the disk is too busy for
    /// the partial files, what was saved last counts (<see cref="CheckpointInterval"/>): nobody wants to wait for a download then.
    /// </summary>
    public void SaveNow()
    {
        var runs = _running.Values.Where(r => r.Http != null).Select(r => (Run: r, Written: Task.Run(() => r.Http!.Checkpoint(gently: false)))).ToList();
        if (!Task.WaitAll([.. runs.Select(r => r.Written)], TimeSpan.FromSeconds(3)))
            Log.Info("Busy disk: not waiting for the partial files any longer, the progress saved last counts");
        foreach (var (run, written) in runs)
            if (written.IsCompletedSuccessfully) NoteProgress(run, written.Result);
        SaveAtOnce().GetAwaiter().GetResult(); // the writer never needs this thread
    }

    /// <summary>How far a running download is. Nothing to note while it still connects (what was saved before counts), nor when it
    /// has just started over in a new file which the list does not know yet.</summary>
    /// <param name="stopped">It loads no more: the number in the list, up to a second old, is brought up to date, too.</param>
    private static void NoteProgress(Running run, List<SegmentState> segments, bool stopped = false)
    {
        if (segments.Count == 0 || run.PartFile != run.Item.PartFile) return;
        run.Item.Segments = segments;
        if (stopped) run.Item.DownloadedBytes = segments.Sum(s => s.Position - s.Start);
    }

    /// <summary>
    /// Every 5 s on a timer thread: writes the list when something changed; every <see cref="CheckpointInterval"/> also
    /// forces the partial files to the disk and saves how far they are.
    /// </summary>
    private void SaveCheckpoint()
    {
        var full = ++_saveTick % (int)(CheckpointInterval.TotalSeconds / 5) == 0 && _running.Count > 0;
        if (!full && !_dirty) return;
        if (Interlocked.Exchange(ref _checkpointing, 1) == 1) return; // the disk is still busy with the last one
        try
        {
            List<(Running Run, List<SegmentState> Segments)> snaps = [];
            if (full)
            {
                List<Running> runs;
                lock (_running) runs = _running.Values.Where(r => r.Http != null).ToList();
                // Outside the lock: this can take seconds on a busy disk and the UI thread needs the lock.
                var clock = Stopwatch.StartNew();
                snaps = runs.Select(r => (r, r.Http!.Checkpoint())).ToList();
                if (clock.Elapsed.TotalSeconds > 2) Log.Info($"Busy disk: writing {runs.Count} partial file(s) out took {clock.Elapsed.TotalSeconds:0.0} s");
            }
            Post(() =>
            {
                foreach (var (run, segments) in snaps)
                    if (_running.TryGetValue(run.Item.Id, out var now) && now == run) NoteProgress(run, segments);
                Save();
            });
        }
        finally { Volatile.Write(ref _checkpointing, 0); }
    }

    private void MarkDirty() => _dirty = true;

    // ---------------- commands ----------------

    /// <summary>Adds one download; one that is to start does so at once, also beyond the limit of downloads at the same time.</summary>
    public DownloadItem Add(AddRequest req)
    {
        var item = Create(req);
        Insert([item]);
        if (req.StartNow) StartNow(item);
        Save();
        return item;
    }

    /// <summary>Adds several. Those that are to start take turns: as many at the same time as the settings allow.</summary>
    public List<DownloadItem> AddAll(IEnumerable<AddRequest> requests)
    {
        var items = requests.Select(Create).ToList(); // an unusable link is refused before any other is in the list
        Insert(items);
        Pump();
        Save();
        return items;
    }

    private void Insert(List<DownloadItem> items)
    {
        if (items.Count == 0) return;
        foreach (var item in items) Items.Insert(0, item);
        MarkDirty();
        Log.Info($"Added {items[0].Kind} {FileNames.Redact(items[0].Url)}{(items.Count > 1 ? $" and {items.Count - 1} more" : "")}");
    }

    private DownloadItem Create(AddRequest req)
    {
        if (req.Kind == DownloadKind.Http && !FileNames.IsHttpUrl(req.Url, out _))
            throw new ArgumentException("Only http and https links can be downloaded.");

        var name = string.IsNullOrWhiteSpace(req.FileName) ? null : FileNames.Sanitize(req.FileName);
        var item = new DownloadItem
        {
            Kind = req.Kind,
            Url = req.Url.Trim(),
            Referrer = req.Referrer,
            PageUrl = req.PageUrl,
            UserAgent = req.UserAgent,
            BrowserId = req.BrowserId,
            ViaBrowser = req.ViaBrowser || req.BrowserOnly,
            BrowserOnly = req.BrowserOnly,
            FileName = name ?? FileNames.Sanitize(FileNames.FromUrl(req.Url)),
            AutoName = name == null,
            Folder = string.IsNullOrWhiteSpace(req.Folder) ? "" : req.Folder!,
            TotalBytes = req.SizeHint,
            ContentType = req.ContentType,
            Connections = req.Connections ?? Settings.DefaultConnections,
            ExpectedSha256 = NormalizeHash(req.ExpectedSha256),
            Video = req.Video,
            QueueOrder = ++_queueCounter,
            QueueId = req.StartNow ? null : Settings.FindQueue(req.QueueId)?.Id ?? QueueInfo.MainId,
            Status = req.StartNow ? DownloadStatus.Queued : DownloadStatus.Paused,
        };
        if (req.Cookies is { Count: > 0 } && Settings.AcceptBrowserCookies)
            item.ProtectedCookies = Dpapi.Protect(Cookies.Serialize(req.Cookies));
        return item;
    }

    /// <summary>A file PDM made from a download (e.g. converted to MP3/MP4): listed as finished, marked like its source.</summary>
    public DownloadItem AddFinishedFile(string path, DownloadItem source)
    {
        var info = new FileInfo(path);
        if (OperatingSystem.IsWindows()) AttachmentScanner.WriteZoneIdentifier(path, source.FinalUrl ?? source.Url, source.Referrer);
        var item = new DownloadItem
        {
            Kind = DownloadKind.Http,
            Url = source.Url,
            FinalUrl = source.FinalUrl,
            Referrer = source.Referrer,
            PageUrl = source.PageUrl,
            FileName = info.Name,
            Folder = info.DirectoryName!,
            TotalBytes = info.Length,
            DownloadedBytes = info.Length,
            Status = DownloadStatus.Completed,
            CompletedAt = DateTime.Now,
            QueueOrder = ++_queueCounter,
        };
        Items.Insert(0, item);
        MarkDirty();
        Save();
        return item;
    }

    private static string? NormalizeHash(string? h)
    {
        if (string.IsNullOrWhiteSpace(h)) return null;
        h = h.Trim().Replace(" ", "").ToLowerInvariant();
        return h.Length == 64 && h.All(Uri.IsHexDigit) ? h : null;
    }

    /// <summary>
    /// Downloads handed over by the browser while their add window is still open: saved in the list right away, paused
    /// and in no queue, so they survive a crash or a closed app. The window replaces them (Download) or removes them (Cancel).
    /// </summary>
    public List<DownloadItem> AddPending(IEnumerable<AddRequest> requests)
    {
        var items = AddAll(requests.Select(r =>
        {
            var copy = r.Copy();
            copy.StartNow = false;
            return copy;
        }));
        foreach (var item in items) item.QueueId = null;
        return items;
    }

    /// <summary>Starts immediately, even when the concurrent limit is reached.</summary>
    public void StartNow(DownloadItem item)
    {
        if (_running.ContainsKey(item.Id) || item.Status == DownloadStatus.Completed) return;
        item.RetryAt = null;
        Launch(item);
    }

    /// <summary>Puts the item in the waiting line (starts when a slot is free).</summary>
    public void Resume(DownloadItem item)
    {
        if (_running.ContainsKey(item.Id) || item.Status == DownloadStatus.Completed) return;
        item.Status = DownloadStatus.Queued;
        item.Error = null;
        item.RetryAt = null;
        MarkDirty();
        Pump();
    }

    public void Pause(DownloadItem item)
    {
        if (_running.TryGetValue(item.Id, out var r)) Stop(r);
        else if (item.Status is DownloadStatus.Queued || WaitsForBrowser(item)) item.Status = DownloadStatus.Paused;
        item.RetryAt = null; // the user stopped it: no automatic retry
        MarkDirty();
    }

    /// <summary>Speed limit for one download, KB/s (0 = none). Takes effect immediately.</summary>
    public void SetSpeedLimit(DownloadItem item, int kbps)
    {
        item.SpeedLimitKBps = kbps;
        if (_running.TryGetValue(item.Id, out var r)) r.Limiter.BytesPerSecond = item.SpeedLimitKBps * 1024L;
        MarkDirty();
    }

    /// <summary>An item for the same address (ignoring #fragment and a trailing slash), if any.</summary>
    public DownloadItem? FindDuplicate(string url, IReadOnlyCollection<DownloadItem>? ignore = null) => Duplicates(ignore)(url);

    /// <summary><see cref="FindDuplicate"/> for many addresses: goes through the list only once.</summary>
    public Func<string, DownloadItem?> Duplicates(IReadOnlyCollection<DownloadItem>? ignore = null)
    {
        static string Norm(string? u)
        {
            if (string.IsNullOrEmpty(u)) return "";
            var i = u.IndexOf('#');
            if (i >= 0) u = u[..i];
            return u.Trim().TrimEnd('/');
        }
        var known = new Dictionary<string, DownloadItem>(StringComparer.Ordinal);
        foreach (var item in Items.Except(ignore ?? []))
        {
            known.TryAdd(Norm(item.Url), item);
            known.TryAdd(Norm(item.FinalUrl), item);
        }
        known.Remove("");
        return url => known.GetValueOrDefault(Norm(url));
    }

    // ---------------- automatic retry ----------------

    private int _retryTick;
    /// <summary>Some failed download waits for its automatic retry (keeps the tick timer running).</summary>
    private volatile bool _retriesPending;

    /// <summary>Errors that usually go away by themselves: lost connection, server busy or briefly broken.</summary>
    public static bool IsTransientError(string? code) =>
        code is "network" or "http:408" or "http:429" or "http:500" or "http:502" or "http:503" or "http:504";

    private static TimeSpan RetryDelay(int attempt) => attempt switch
    {
        0 => TimeSpan.FromSeconds(30),
        1 => TimeSpan.FromMinutes(1),
        2 => TimeSpan.FromMinutes(2),
        3 => TimeSpan.FromMinutes(5),
        _ => TimeSpan.FromMinutes(10),
    };

    private void CheckRetries()
    {
        _retriesPending = Items.Any(i => i.RetryAt != null);
        if (!Settings.AutoRetry) return;
        var now = DateTime.Now;
        foreach (var item in Items.Where(i => i.Status == DownloadStatus.Error && i.RetryAt is { } at && at <= now).ToList())
        {
            item.RetryAt = null;
            Log.Info($"Auto retry {item.AutoRetries}: {item.FileName}");
            Resume(item);
        }
    }

    /// <summary>The network came back: retry waiting downloads now instead of at their scheduled time.</summary>
    private void OnNetworkChanged(object? sender, System.Net.NetworkInformation.NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable) return;
        Connector.Forget();
        Post(() =>
        {
            foreach (var item in Items.Where(i => i.Status == DownloadStatus.Error && i.RetryAt != null)) item.RetryAt = DateTime.Now;
            _retriesPending = true;
        });
    }

    // ---------------- through the browser ----------------

    /// <summary>The way into the internet for a job from this browser (null: added in PDM) under the current setting; null =
    /// PDM's own connection only.</summary>
    public RelayRoute? RouteFor(string? browserId, bool neededBefore = false, bool browserOnly = false) =>
        Settings.BrowserRoute == BrowserRoute.Never ? null : new RelayRoute(Browsers, browserId, browserOnly || Settings.BrowserRoute == BrowserRoute.Always, neededBefore);

    /// <summary>The user's choice for one download: only through the browser, or as the setting says. A running one goes on over
    /// the new way, a failed one tries again; for the others it counts from their next start.</summary>
    public void SetBrowserOnly(DownloadItem item, bool on)
    {
        item.BrowserOnly = item.ViaBrowser = on;
        MarkDirty();
        if (_running.TryGetValue(item.Id, out var r))
        {
            if (on && item.ByBrowser) return; // is on that way already
            r.Route = null; // what it has found out about the way no longer counts
            StartAgain(r);
        }
        else if (item.Status == DownloadStatus.Error) Resume(item);
    }

    /// <summary>Stops a running download and starts it again with what is there.</summary>
    private static void StartAgain(Running run)
    {
        run.StartAgain = true;
        run.Cts.Cancel();
    }

    private static void Stop(Running run)
    {
        run.StartAgain = false; // the user's last word counts
        run.Cts.Cancel();
    }

    /// <summary>Stopped only because the browser is closed: goes on by itself when it is back.</summary>
    public static bool WaitsForBrowser(DownloadItem item) => item.Status == DownloadStatus.Error && item.Error == "browser";

    private void ContinueWithBrowser(string client)
    {
        foreach (var item in Items.Where(i => WaitsForBrowser(i) && Browsers.CanServe(client, i.BrowserId)).ToList()) Resume(item);
    }

    private readonly Dictionary<string, int> _held = new(StringComparer.Ordinal);

    /// <summary>Keeps a browser connected while a window works with something from it. Owner thread, like the result.</summary>
    public IDisposable HoldBrowser(string? browserId)
    {
        if (browserId != null) _held[browserId] = _held.GetValueOrDefault(browserId) + 1;
        return new Hold(() => { if (browserId != null && --_held[browserId] == 0) _held.Remove(browserId); });
    }

    private sealed class Hold(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    /// <summary>
    /// Whether this browser has to be connected. PDM cannot call it, only answer it, so it stays connected for everything
    /// that needs it now or can need it later: what is open in a window, what runs (until PDM's own connection has turned out
    /// to do), and what is unfinished and goes through the browser.
    /// </summary>
    public bool NeedsBrowser(string browserId)
    {
        // Always: it stays, so that links added in PDM find it, too.
        if (Settings.BrowserRoute != BrowserRoute.Auto) return Settings.BrowserRoute == BrowserRoute.Always;
        if (_held.ContainsKey(browserId) || Browsers.IsAwaited(browserId)) return true;
        foreach (var item in Items)
        {
            if (item.Status == DownloadStatus.Completed || !(_running.TryGetValue(item.Id, out var r) ? r.Route?.WantsBrowser == true : MayNeedBrowser(item))) continue;
            if (Browsers.CanServe(browserId, item.BrowserId)) return true;
        }
        return false;
    }

    private bool MayNeedBrowser(DownloadItem item)
    {
        if (item.Status == DownloadStatus.Error) return WaitsForBrowser(item) || item.RetryAt != null && item.ViaBrowser;
        return item.ViaBrowser || item.BrowserId != null && item.DownloadedBytes == 0; // no turn yet: nobody knows whether PDM's own connection will do
    }

    /// <summary>The answer to a browser that asks: should it connect now?</summary>
    public bool WantsBrowser(string? browserId) => browserId != null && NeedsBrowser(browserId) && Browsers.Find(browserId) == null;

    /// <summary>Lets browsers go that have had nothing to do for this long and are not needed.</summary>
    public void LetBrowsersGo(TimeSpan idle) => Browsers.CloseIdle(NeedsBrowser, idle);

    /// <summary>What the run has found out about the way into the internet.</summary>
    private static void NoteRoute(Running run)
    {
        if (run.Route is not { } route) return;
        run.Item.ViaBrowser = route.Needed;
        run.Item.BrowserId = route.Client; // before ByBrowser: the window then shows its name
        run.Item.ByBrowser = route.InUse;
    }

    public void PauseAll()
    {
        foreach (var item in Items.Where(i => i.Status == DownloadStatus.Queued || WaitsForBrowser(i))) item.Status = DownloadStatus.Paused;
        foreach (var item in Items) item.RetryAt = null; // stopped by the user: no automatic retry either
        foreach (var r in _running.Values.ToList()) Stop(r);
        MarkDirty();
    }

    public void StartQueue(string queueId = QueueInfo.MainId)
    {
        foreach (var item in Items.Where(i => i.QueueId == queueId && i.Status is DownloadStatus.Paused or DownloadStatus.Error))
        {
            item.Status = DownloadStatus.Queued;
            item.Error = null;
        }
        MarkDirty();
        Pump();
    }

    public void StopQueue(string queueId = QueueInfo.MainId)
    {
        foreach (var item in Items.Where(i => i.QueueId == queueId))
        {
            if (_running.TryGetValue(item.Id, out var r)) Stop(r);
            else if (item.Status == DownloadStatus.Queued || WaitsForBrowser(item)) item.Status = DownloadStatus.Paused;
            item.RetryAt = null; // a stopped queue must not start again through an automatic retry
        }
        MarkDirty();
    }

    /// <summary>Moves items into a queue (null = out of every queue). Finished items are left alone.</summary>
    public void SetQueue(IEnumerable<DownloadItem> items, string? queueId)
    {
        if (queueId != null && Settings.FindQueue(queueId) == null) return;
        foreach (var item in items)
        {
            if (item.Status == DownloadStatus.Completed) continue;
            if (queueId != null && item.QueueId == null) item.QueueOrder = ++_queueCounter; // joins at the end
            item.QueueId = queueId;
        }
        MarkDirty();
        Save();
    }

    /// <summary>A queue was deleted: its items wait in the main queue.</summary>
    public void QueueRemoved(string queueId)
    {
        foreach (var item in Items.Where(i => i.QueueId == queueId)) item.QueueId = QueueInfo.MainId;
        MarkDirty();
    }

    /// <summary>Discards progress and downloads again from zero: one at once, several take turns.</summary>
    public void Restart(IReadOnlyCollection<DownloadItem> items)
    {
        foreach (var item in items)
        {
            if (_running.TryGetValue(item.Id, out var r))
            {
                r.FromZero = true;
                StartAgain(r);
                continue;
            }
            ResetProgress(item);
            item.RetryAt = null;
            if (items.Count == 1) StartNow(item);
            else item.Status = DownloadStatus.Queued;
        }
        Pump();
    }

    private void ResetProgress(DownloadItem item)
    {
        DropPartFile(item);
        DeleteVideoTemp(item);
        item.ETag = null;
        item.LastModified = null;
        item.FinalUrl = null;
        item.Error = null;
        item.CompletedAt = null;
        item.Sha256 = null;
        if (item.Status == DownloadStatus.Completed) item.Status = DownloadStatus.Paused;
        MarkDirty();
    }

    /// <summary>"Refresh download address": keep progress but use a new (e.g. freshly signed) link.</summary>
    public void RefreshUrl(DownloadItem item, string newUrl, string? referrer = null, List<CookieData>? cookies = null)
    {
        if (!FileNames.IsHttpUrl(newUrl, out _)) throw new ArgumentException("Invalid link.");
        var wasRunning = _running.TryGetValue(item.Id, out var r);
        if (wasRunning) StartAgain(r!);
        item.Url = newUrl.Trim();
        item.FinalUrl = null;
        if (referrer != null) item.Referrer = referrer;
        if (cookies is { Count: > 0 } && Settings.AcceptBrowserCookies) item.ProtectedCookies = Dpapi.Protect(Cookies.Serialize(cookies));
        item.Error = null;
        MarkDirty();
        Save();
        if (!wasRunning && item.Status != DownloadStatus.Completed) Resume(item);
    }

    public void SetConnections(DownloadItem item, int connections)
    {
        item.Connections = connections;
        if (_running.TryGetValue(item.Id, out var r))
        {
            if (r.Http != null) r.Http.TargetConnections = connections;
            r.Video?.SetConnections(connections);
        }
        MarkDirty();
    }

    /// <summary>Removes from the list. Partial files are always deleted; finished files only when asked (to the Recycle Bin).</summary>
    public void Remove(DownloadItem item, bool deleteFile) => Remove([item], deleteFile);

    /// <inheritdoc cref="Remove(DownloadItem, bool)"/>
    public void Remove(IReadOnlyCollection<DownloadItem> items, bool deleteFiles)
    {
        foreach (var item in items) TakeOut(item, deleteFiles);
        MarkDirty();
        Save();
        Pump();
        UpdateGentleMode();
    }

    /// <summary>Removed downloads that are still stopping; then their files are deleted. Owner thread.</summary>
    private readonly List<Task> _leaving = [];

    private void TakeOut(DownloadItem item, bool deleteFile)
    {
        if (_running.TryGetValue(item.Id, out var r))
        {
            r.Http?.Discard();
            r.Cts.Cancel();
            lock (_running) _running.Remove(item.Id);
            var videoTemp = VideoTempToDelete(item); // decided here, on the owner thread; deleted once the job has stopped
            _leaving.RemoveAll(t => t.IsCompleted);
            if (r.Task != null) _leaving.Add(r.Task.ContinueWith(_ => { TryDelete(r.PartFile); DeleteDirectory(videoTemp); }, TaskScheduler.Default));
        }
        else
        {
            DropPartFile(item);
            DeleteVideoTemp(item);
        }
        if (deleteFile && item.Status == DownloadStatus.Completed && File.Exists(item.FullPath))
            RecycleBin.Send(item.FullPath);
        Items.Remove(item);
    }

    public void ClearCompleted()
    {
        foreach (var item in Items.Where(i => i.Status == DownloadStatus.Completed).ToList()) Items.Remove(item);
        MarkDirty();
        Save();
    }

    /// <summary>Leftovers of a video job (parts, resume state, yt-dlp .part files).</summary>
    private void DeleteVideoTemp(DownloadItem item) => DeleteDirectory(VideoTempToDelete(item));

    /// <summary>The job's temp folder, or null when there is none to delete. Owner thread (reads the list).</summary>
    private string? VideoTempToDelete(DownloadItem item)
    {
        if (item.Kind != DownloadKind.Video) return null;
        // Only the job's own folder; an old shared folder is left for whichever job adopts it.
        return YtDlpRunner.JobTempDir(item.Url, item.Video ?? new VideoOptions(), item.Id);
    }

    /// <summary>The unfinished file and all that is known about it.</summary>
    private static void DropPartFile(DownloadItem item)
    {
        TryDelete(item.PartFile);
        item.PartFile = null;
        item.Segments = new();
        item.DownloadedBytes = 0;
        item.SupportsResume = false;
    }

    private static void DeleteDirectory(string? dir)
    {
        if (dir == null) return;
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    // ---------------- scheduling ----------------

    private void Pump()
    {
        if (_disposed) return;
        var slots = Settings.MaxConcurrentDownloads - _running.Count;
        if (slots <= 0) return;
        // A queue may allow fewer downloads at once than the general limit (e.g. one after another).
        var perQueue = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in _running.Values)
            if (r.Item.QueueId is { } q) perQueue[q] = perQueue.GetValueOrDefault(q) + 1;
        foreach (var item in Items.Where(i => i.Status == DownloadStatus.Queued && !_running.ContainsKey(i.Id)).OrderBy(i => i.QueueOrder).ToList())
        {
            if (slots <= 0) break;
            if (item.QueueId is { } q && Settings.FindQueue(q)?.MaxConcurrent is > 0 and var max)
            {
                if (perQueue.GetValueOrDefault(q) >= max) continue;
                perQueue[q] = perQueue.GetValueOrDefault(q) + 1;
            }
            Launch(item);
            slots--;
        }
    }

    private void Launch(DownloadItem item)
    {
        if (string.IsNullOrEmpty(item.Folder)) item.Folder = Settings.DownloadFolder;
        item.Status = DownloadStatus.Connecting;
        item.Error = null;
        item.StatusDetail = null;
        var run = new Running { Item = item, Cts = new CancellationTokenSource(), LastBytes = item.DownloadedBytes, Route = RouteFor(item.BrowserId, item.ViaBrowser, item.BrowserOnly) };
        run.Limiter.BytesPerSecond = item.SpeedLimitKBps * 1024L;
        item.RetryAt = null;
        lock (_running) _running[item.Id] = run;
        UpdateGentleMode();

        if (item.Kind == DownloadKind.Video)
        {
            // Category subfolder for video jobs: Video, or Music for audio only (only for the default folder).
            if (Settings.UseCategoryFolders && string.Equals(item.Folder.TrimEnd('\\', '/'), Settings.DownloadFolder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                item.Folder = Path.Combine(Settings.DownloadFolder, FileCategories.FolderName(item.Video?.AudioOnly == true ? FileCategory.Music : FileCategory.Video));
            run.Video = new YtDlpRunner(Tools, item.Url, item.Folder, item.Video ?? new VideoOptions(), item.Referrer)
            {
                JobId = item.Id,
                Route = run.Route,
                // Streams are fetched by our own multi-connection engine when possible.
                Engine = MakeOptions(item),
                Limiters = [run.Limiter, GlobalLimiter],
                RateLimitBytes = EffectiveLimit(item),
                UserAgent = item.UserAgent,
                BrowserCookies = Cookies.Deserialize(Dpapi.Unprotect(item.ProtectedCookies)),
            };
            run.Video.FileNameChanged = n => Post(() => { item.FileName = n; });
            run.Task = RunVideoAsync(run);
        }
        else
        {
            run.Task = RunHttpAsync(run);
        }
        MarkDirty();
    }

    /// <summary>Strictest of the global and the item limit, bytes/s (0 = none); for yt-dlp's own downloader.</summary>
    private long EffectiveLimit(DownloadItem item)
    {
        var limits = new[] { Settings.SpeedLimitKBps, item.SpeedLimitKBps }.Where(l => l > 0).ToList();
        return limits.Count == 0 ? 0 : limits.Min() * 1024L;
    }

    private EngineOptions MakeOptions(DownloadItem item) => EngineOptionsOverride?.Invoke() ?? new EngineOptions
    {
        Connections = item.Connections,
        MaxRetries = Settings.MaxRetries,
        StallTimeout = TimeSpan.FromSeconds(Settings.TimeoutSeconds),
    };

    private async Task RunHttpAsync(Running run)
    {
        var item = run.Item;
        var cookies = Cookies.Build(Cookies.Deserialize(Dpapi.Unprotect(item.ProtectedCookies)));
        Uri.TryCreate(item.Url, UriKind.Absolute, out var url);
        Uri.TryCreate(item.FinalUrl, UriKind.Absolute, out var finalUrl);
        var hasProgress = item.Segments.Count > 0 && item.PartFile != null; // the engine looks whether it is there: a drive may have to wake up
        var job = new DownloadJob
        {
            Url = url!,
            FinalUrl = finalUrl,
            Referrer = item.Referrer,
            UserAgent = !string.IsNullOrWhiteSpace(Settings.CustomUserAgent) ? Settings.CustomUserAgent : item.UserAgent ?? EngineOptions.DefaultUserAgent,
            Cookies = cookies,
            Route = run.Route,
            ExpectedType = item.ContentType,
            TempPath = hasProgress ? item.PartFile : null,
            TotalBytes = item.TotalBytes,
            SupportsRanges = item.SupportsResume,
            ETag = item.ETag,
            LastModified = item.LastModified,
            Segments = hasProgress ? item.Segments.Select(s => new SegmentState { Start = s.Start, End = s.End, Position = s.Position }).ToList() : new(),
        };

        // Values read here so the engine thread never touches the item.
        var autoName = item.AutoName;
        var fileName = item.FileName;
        var folder = item.Folder;
        var explicitFolder = !string.Equals(folder, Settings.DownloadFolder, StringComparison.OrdinalIgnoreCase);
        var takenPaths = Items.Where(i => i != item && i.Status != DownloadStatus.Completed).Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        run.PartFile = item.PartFile;

        var dl = new HttpDownloader(job, MakeOptions(item), run.Limiter, GlobalLimiter);
        run.Http = dl;
        dl.Status = s => Post(() => item.StatusDetail = s); // "changed"; waiting for a retry is read in Tick
        dl.Probed = (info, fromZero) =>
        {
            run.Answered = Stopwatch.GetTimestamp();
            Post(() =>
            {
                // In one step with the data of the new file: the list can be saved at any moment, and after a crash old
                // progress with new data would make a file that looks complete and is not.
                if (fromZero)
                {
                    item.Segments = new();
                    item.DownloadedBytes = 0;
                }
                item.TotalBytes = info.TotalBytes;
                item.SupportsResume = info.SupportsRanges && info.StatusCode == 206;
                item.ContentType = info.ContentType ?? item.ContentType;
                item.ETag = info.ETag;
                item.LastModified = info.LastModified;
                item.FinalUrl = info.FinalUrl.AbsoluteUri;
                item.Status = DownloadStatus.Downloading;
                MarkDirty();
            });
        };
        dl.ResolveTempPath = info =>
        {
            // From zero: settle on the final name (server name if we only had a guess) and make it unique.
            var name = fileName;
            if (autoName)
            {
                var fromServer = info.FileName ?? FileNames.FromUrl(info.FinalUrl.AbsoluteUri);
                if (!string.IsNullOrWhiteSpace(fromServer)) name = fromServer!;
            }
            name = FileNames.EnsureExtension(FileNames.Sanitize(name), info.ContentType);
            var dir = folder;
            if (Settings.UseCategoryFolders && !explicitFolder)
            {
                var sub = FileCategories.FolderName(FileCategories.Of(name));
                if (sub.Length > 0) dir = Path.Combine(folder, sub);
            }
            Directory.CreateDirectory(dir);
            // What it had is useless now. (By pattern: also what the list has never heard of.)
            TryDelete(run.PartFile);
            foreach (var left in Directory.EnumerateFiles(dir, FileNames.PartFilePattern(item.Id))) TryDelete(left);
            // Refuse before writing anything when the file cannot fit (sparse preallocation would only fail later).
            if (!DiskSpace.HasRoomFor(dir, info.TotalBytes)) throw DiskSpace.NotEnoughSpace();
            lock (_chosen)
            {
                name = FileNames.MakeUnique(dir, name, p => takenPaths.Contains(p) || _chosen.Contains(p));
                _chosen.Add(run.Chosen = FileNames.CombineInside(dir, name));
            }
            var part = run.PartFile = FileNames.NewPartFile(run.Chosen, item.Id);
            (folder, fileName) = (dir, name);
            Post(() =>
            {
                item.Folder = dir;
                item.FileName = name;
                item.AutoName = false;
                item.PartFile = part;
                MarkDirty();
            });
            return part;
        };

        DownloadOutcome outcome;
        try
        {
            outcome = await Task.Run(() => dl.RunAsync(run.Cts.Token)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error("Engine crashed", ex);
            outcome = DownloadOutcome.Fail(DownloadErrorKind.Unknown, 0, ex.Message);
        }

        run.Loaded = Stopwatch.GetTimestamp();
        var segments = dl.SnapshotSegments();
        ScanResult? scan = null;
        string? finalPath = null;
        string? hash = null;
        if (outcome.Completed && job.TempPath != null)
        {
            Post(() => { item.Status = DownloadStatus.Processing; item.DownloadedBytes = dl.TotalBytes; });
            try
            {
                finalPath = FileNames.MoveUnique(job.TempPath, folder, fileName);
                if (Settings.ScanWithAttachmentServices)
                    scan = AttachmentScanner.Scan(finalPath, item.FinalUrl ?? item.Url, item.Referrer);
                else
                    AttachmentScanner.WriteZoneIdentifier(finalPath, item.FinalUrl ?? item.Url, item.Referrer);
                if (item.ExpectedSha256 != null && scan != ScanResult.Blocked)
                    hash = await ComputeSha256Async(finalPath, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error("Finishing download failed", ex);
                outcome = DownloadOutcome.Fail(DownloadErrorKind.FileSystem, 0, ex.Message);
            }
        }
        if (run.Chosen != null) lock (_chosen) _chosen.Remove(run.Chosen);

        Post(() => Finished(run, outcome, segments, finalPath, scan, hash, dl.TotalBytes));
    }

    private async Task RunVideoAsync(Running run)
    {
        DownloadOutcome outcome;
        try
        {
            Post(() => run.Item.Status = DownloadStatus.Downloading);
            outcome = await Task.Run(() => run.Video!.RunAsync(run.Cts.Token)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error("Video job crashed", ex);
            outcome = DownloadOutcome.Fail(DownloadErrorKind.Unknown, 0, ex.Message);
        }
        string? finalPath = null;
        ScanResult? scan = null;
        if (outcome.Completed && run.Video!.OutputPath is { } p && File.Exists(p))
        {
            finalPath = p;
            // Every file of a playlist gets the "downloaded from the internet" mark and the antivirus scan, not only the
            // last one; a file the scanner blocked is what the item reports.
            foreach (var file in run.Video.OutputPaths.Append(p).Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists))
            {
                if (!Settings.ScanWithAttachmentServices) { AttachmentScanner.WriteZoneIdentifier(file, run.Item.Url, run.Item.Referrer); continue; }
                var r = AttachmentScanner.Scan(file, run.Item.Url, run.Item.Referrer);
                if (scan != ScanResult.Blocked) scan = r;
            }
        }
        var total = run.Video!.TotalBytes;
        Post(() => Finished(run, outcome, null, finalPath, scan, null, total));
    }

    private void Finished(Running run, DownloadOutcome outcome, List<SegmentState>? segments, string? finalPath, ScanResult? scan, string? hash, long total)
    {
        var item = run.Item;
        lock (_running) _running.Remove(item.Id);
        run.Cts.Dispose();
        if (!Items.Contains(item)) { Pump(); return; } // removed meanwhile

        if (segments != null) NoteProgress(run, segments, stopped: true);
        NoteRoute(run);
        if (_shuttingDown && outcome.Cancelled)
        {
            item.Status = DownloadStatus.Queued; // continue on next start
            return;
        }
        item.Speed = 0;
        item.Eta = null;
        item.ActiveConnections = 0;
        item.StatusDetail = null;
        item.ByBrowser = false;
        var queueId = item.QueueId;

        if (outcome.Completed)
        {
            if (finalPath != null)
            {
                item.Folder = Path.GetDirectoryName(finalPath)!;
                item.FileName = Path.GetFileName(finalPath);
            }
            if (total > 0) item.TotalBytes = total;
            item.DownloadedBytes = item.TotalBytes > 0 ? item.TotalBytes : item.DownloadedBytes;
            item.ProtectedCookies = null; // not needed any more
            item.Segments = new();
            item.PartFile = null; // has its final name
            item.CompletedAt = DateTime.Now;
            if (hash != null) item.Sha256 = hash;

            item.AutoRetries = 0;
            if (scan == ScanResult.Blocked)
            {
                item.Status = DownloadStatus.Error;
                item.Error = "blocked";
                Log.Warn($"Blocked by antivirus/policy: {item.FileName}");
                Failed?.Invoke(item);
            }
            else if (item.ExpectedSha256 != null && hash != null && !hash.Equals(item.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                item.Status = DownloadStatus.Error;
                item.Error = "hash";
                Failed?.Invoke(item);
            }
            else
            {
                item.Status = DownloadStatus.Completed;
                item.InQueue = false;
                Log.Info($"Completed {item.FileName} {run.Times()}");
                History.Record(item);
                Completed?.Invoke(item);
            }
        }
        else if (outcome.Cancelled)
        {
            if (run.StartAgain)
            {
                if (run.FromZero) ResetProgress(item);
                item.Status = DownloadStatus.Queued;
                Launch(item);
            }
            else
            {
                item.Status = DownloadStatus.Paused;
            }
        }
        else
        {
            if (outcome.Error is DownloadErrorKind.ContentChanged or DownloadErrorKind.RangeUnsupported)
            {
                DropPartFile(item); // useless now
            }
            item.Status = DownloadStatus.Error;
            item.Error = outcome.ErrorCode;
            Log.Warn($"Failed {FileNames.Redact(item.Url)}: {FileNames.RedactUrlsIn(item.Error)}"); // tool errors may quote full addresses
            if (Settings.AutoRetry && IsTransientError(item.Error) && item.AutoRetries < 10)
            {
                item.RetryAt = DateTime.Now + RetryDelay(item.AutoRetries);
                _retriesPending = true;
                item.AutoRetries++;
            }
            Failed?.Invoke(item);
        }

        MarkDirty();
        // After a crash PDM loads again what the list on the disk does not call finished: for a big file that is not put off.
        if (item.Status == DownloadStatus.Completed && item.TotalBytes >= BigFile) SaveAtOnce();
        else Save();
        Pump();
        UpdateGentleMode();

        // Finished only when the last job ended by itself: a pause or a stopped queue is not the end (the after-queue
        // action may be sleep or shutdown), nor is a download still waiting for its automatic retry or for the browser.
        if (queueId != null && !outcome.Cancelled
            && !Items.Any(i => i.QueueId == queueId && (i.IsActive || i.Status == DownloadStatus.Queued || i.RetryAt != null || WaitsForBrowser(i))))
            QueueFinished?.Invoke(queueId);
    }

    // ---------------- progress ----------------

    private void Tick()
    {
        if (_disposed) return;
        if (++_retryTick % 4 == 0) CheckRetries();
        double total = 0;
        var now = DateTime.UtcNow;
        foreach (var r in _running.Values)
        {
            long bytes;
            long size;
            int active;
            if (r.Http != null)
            {
                bytes = r.Http.Downloaded;
                size = r.Http.TotalBytes;
                active = r.Http.ActiveWorkers;
                if (r.Http.IsRetrying) r.Item.StatusDetail = "retry";
                else if (r.Item.StatusDetail == "retry") r.Item.StatusDetail = null; // it is downloading again
            }
            else if (r.Video != null)
            {
                bytes = r.Video.Downloaded;
                size = r.Video.TotalBytes;
                active = r.Video.ActiveConnections;
                r.Item.StatusDetail = r.Video.Stage;
            }
            else continue;
            NoteRoute(r);
            if (r.Route?.IsWaiting == true) r.Item.StatusDetail = "browser";
            else if (r.Item.StatusDetail == "browser") r.Item.StatusDetail = null;

            var dt = (now - r.LastTick).TotalSeconds;
            if (dt > 0.2)
            {
                var inst = Math.Max(0, bytes - r.LastBytes) / dt;
                r.Speed = r.Speed <= 0 ? inst : r.Speed * 0.7 + inst * 0.3;
                if (r.Video?.ReportedSpeed is { } vs) r.Speed = vs;
                r.LastBytes = bytes;
                r.LastTick = now;
            }
            var item = r.Item;
            if (size > 0) item.TotalBytes = size;
            item.DownloadedBytes = bytes;
            item.ActiveConnections = active;
            item.Speed = r.Speed;
            item.Eta = r.Speed > 1 && item.TotalBytes > 0 ? TimeSpan.FromSeconds(Math.Max(0, item.TotalBytes - bytes) / r.Speed) : null;
            if (item.Status == DownloadStatus.Connecting && bytes > 0) item.Status = DownloadStatus.Downloading;
            total += r.Speed;
        }
        TotalSpeed = total;
    }

    /// <summary>Live segment layout for the details view.</summary>
    public List<SegmentState>? LiveSegments(DownloadItem item) =>
        !_running.TryGetValue(item.Id, out var r) ? null : r.Http != null ? r.Http.SnapshotSegments() : r.Video?.LiveSegments();

    public static async Task<string> ComputeSha256Async(string path, CancellationToken ct, IProgress<double>? progress = null)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        long done = 0;
        var len = fs.Length;
        int n;
        while ((n = await fs.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer, 0, n);
            done += n;
            progress?.Report(len > 0 ? done * 100.0 / len : 100);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private void Post(Action a)
    {
        if (_ctx != null) _ctx.Post(static work => { try { ((Action)work!)(); } catch (Exception ex) { Log.Error("UI callback failed", ex); } }, a);
        else lock (_inlineGate) a();
    }

    /// <summary>Pauses everything and saves; call before exit.</summary>
    public async Task ShutdownAsync()
    {
        _shuttingDown = true;
        List<Running> runs;
        lock (_running) runs = _running.Values.ToList();
        foreach (var r in runs) r.Cts.Cancel();
        try { await Task.WhenAll(runs.Select(r => r.Task ?? Task.CompletedTask).Concat(_leaving)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true); } catch { }
        foreach (var r in runs)
        {
            // Stopped: all it has is on the disk. A disk too busy for that: only what it has confirmed counts.
            var stopped = r.Task?.IsCompleted != false;
            if (!stopped) Log.Info("Busy disk: not waiting for a partial file any longer, the progress it confirmed last counts");
            if (r.Http != null) NoteProgress(r, stopped ? r.Http.SnapshotSegments() : r.Http.ConfirmedSegments(), stopped: true);
            if (r.Item.IsActive) r.Item.Status = DownloadStatus.Queued;
        }
        await SaveAtOnce().ConfigureAwait(true);
        History.Flush();
    }

    private bool _shuttingDown;

    public void Dispose()
    {
        _disposed = true;
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        _tickTimer.Dispose();
        _saveTimer.Dispose();
    }
}
