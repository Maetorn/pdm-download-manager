using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using PDM.Core;
using PDM.Core.Engine;
using PDM.Core.Ipc;
using PDM.Core.Models;
using PDM.Core.Relay;
using PDM.Core.Security;

namespace PDM;

internal sealed class PdmApp : Application
{
    private readonly string[] _startArgs;
    private PipeServer? _pipe;
    private HwndSource? _clipboardWindow;
    private DispatcherTimer? _scheduleTimer;
    private volatile HashSet<string> _allowedOrigins = new(StringComparer.Ordinal) { ExtensionInfo.Origin, ExtensionInfo.FirefoxId };
    private string? _lastClipboardUrl;
    private DateTime _ignoreClipboardUntil;
    private bool _exiting;
    private readonly Dictionary<Guid, ProgressWindow> _progressWindows = new();
    /// <summary>Downloads started one at a time by the user: they get the "Download complete" window.</summary>
    private readonly HashSet<Guid> _watched = new();

    public static new PdmApp Current => (PdmApp)Application.Current;

    public AppSettings Settings { get; private set; } = new();
    public DownloadManager Manager { get; private set; } = null!;
    public Tray Tray { get; private set; } = null!;
    public UpdateService Updates { get; private set; } = null!;
    public MainWindow Main { get; private set; } = null!;

    public static string ExtensionDir => Path.Combine(AppPaths.DataRoot, "extension");
    public static string FirefoxDir => Path.Combine(AppPaths.DataRoot, "firefox");
    public static string FirefoxXpiPath => Path.Combine(FirefoxDir, "pdm-firefox.xpi");

    public PdmApp(string[] args)
    {
        _startArgs = args;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppPaths.EnsureDirectories();
        Log.Init(AppPaths.LogDir);
        Log.Info($"PDM {AppPaths.Version} starting");
        DispatcherUnhandledException += (_, ex) =>
        {
            Log.Error("UI error", ex.Exception);
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            Log.Error("Fatal", ex.ExceptionObject as Exception);
            Log.Flush(); // this is the end
        };
        Standstills.Note(Dispatcher);
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Error("Unobserved task", ex.Exception); ex.SetObserved(); };

        try { File.Delete(ClosedByUserFlag); } catch { } // started: the bridge may reach PDM again
        Settings = Store.LoadSettings();
#if UI_TOUR
        var tour = UiTour.Requested(_startArgs, out var tourDir, out var tourLang, out var tourTheme);
        if (tour) (Settings.Language, Settings.Theme) = (tourLang, tourTheme);
#endif
        NetConfig.Configure(Settings);
        Loc.Init(Settings.Language);
        try { Theme.Apply(this, Settings.Theme); }
        catch (Exception ex)
        {
            // A theme problem must never keep PDM from starting (it would hold the single-instance lock with no window).
            Log.Error("Theme failed, using the light theme", ex);
            try { Theme.Apply(this, "Light"); } catch { }
        }
        UpdateAllowedOrigins();

        Manager = new DownloadManager(Settings, new DispatcherSynchronizationContext(Dispatcher));
        Manager.Load();
        Manager.Completed += OnCompleted;
        Manager.Failed += OnFailed;
        Manager.QueueFinished += OnQueueFinished;

        _pipe = new PipeServer(AppPaths.PipeName, HandleBridgeAsync);
        _pipe.Start();

        Tray = new Tray(this);
        Main = new MainWindow(this);
        MainWindow = Main;

        Task.Run(SetUpBrowserIntegration);
        SetClipboardMonitor(Settings.ClipboardMonitor);

        _scheduleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _scheduleTimer.Tick += (_, _) => CheckSchedule();
        _scheduleTimer.Start();

        bool Told(string arg) => _startArgs.Contains(arg, StringComparer.OrdinalIgnoreCase);
        if (Told("--background")) Main.ShowActivated = false;
        if (Told("--minimized")) Main.WindowState = WindowState.Minimized;
        if (!Told("--tray")) Main.Show();
        HandleArgs(_startArgs, fromStart: true);

        Updates = new UpdateService(this);
        Updates.Start();
        if (Told("--updated"))
            Tray.Balloon("PDM", Loc.F("UpdDone", AppPaths.Version), System.Windows.Forms.ToolTipIcon.Info);
#if UI_TOUR
        if (tour) _ = UiTour.RunAsync(this, tourDir);
#endif
    }

    // ---------------- browser bridge ----------------

    private void UpdateAllowedOrigins()
    {
        var set = new HashSet<string>(StringComparer.Ordinal) { ExtensionInfo.Origin, ExtensionInfo.FirefoxId };
        foreach (var o in Settings.ExtraAllowedOrigins) if (IsValidOrigin(o)) set.Add(o);
        _allowedOrigins = set;
    }

    public static bool IsValidOrigin(string? o) =>
        o != null && o.Length == 52 && o.StartsWith("chrome-extension://", StringComparison.Ordinal) && o.EndsWith('/') && o[19..51].All(c => c is >= 'a' and <= 'p');

    private readonly HandOvers _handOvers = new();

    /// <summary>Runs on a pipe thread. Answers right away; UI work is posted to the dispatcher.</summary>
    private async Task<byte[]?> HandleBridgeAsync(byte[] request, Stream connection, CancellationToken ct)
    {
        BridgeMessage msg;
        try { msg = BridgeProtocol.Parse(request, _allowedOrigins); }
        catch (BridgeException ex)
        {
            Log.Warn("Bridge message rejected: " + ex.Code);
            return BridgeProtocol.Error(ex.Code);
        }

        switch (msg)
        {
            case PingMessage { Client: null }:
                return BridgeProtocol.Ok();
            case PingMessage p:
                return await OnUiAsync(() => Task.FromResult(true), 0, p.Client);
            case RelayMessage when Settings.BrowserRoute == BrowserRoute.Never:
                return BridgeProtocol.Error("relay");
            case RelayMessage r:
                await Manager.Browsers.ServeAsync(connection, r.Client, ct);
                return null;
            case ShowMessage:
                _ = Dispatcher.BeginInvoke(ShowMain);
                return BridgeProtocol.Ok();
            case ArgsMessage a:
                _ = Dispatcher.BeginInvoke(() => HandleArgs(a.Args, fromStart: false));
                return BridgeProtocol.Ok();
            // The extension cancels the browser's own download when PDM says ok, so ok is only sent once PDM really
            // has it (in the list on the disk). Anything else answers an error and the browser keeps it.
            case DownloadMessage d:
                Action<bool?>? settle = null;
                await _handOvers.RunAsync(connection, d.Confirm,
                    async () => (await OnUiAsync(async () => (settle = await HandleDownloadsAsync(d)) != null, d.Items.Count, d.Items[0].BrowserId, d.Confirm != null), settle != null),
                    async taken => await Dispatcher.InvokeAsync(() => settle!(taken)), ct);
                return null;
            case HandedOverMessage h:
                return _handOvers.Confirm(h.Id, h.Taken) ? BridgeProtocol.Ok() : BridgeProtocol.Error("id");
            case VideoMessage v:
                return await OnUiAsync(() =>
                {
                    new VideoWindow(this, v).ShowAndActivate();
                    return Task.FromResult(true);
                }, 1, v.BrowserId);
            case UpdateExtensionMessage { Firefox: true }:
                _ = Dispatcher.BeginInvoke(() => InstallFirefoxExtension(quiet: true));
                return BridgeProtocol.Ok();
            default:
                return BridgeProtocol.Error("type");
        }
    }

    /// <summary>Runs <paramref name="act"/> on the UI thread and answers with ok if it succeeded, else with an error.
    /// <paramref name="client"/>: the browser that asks; the answer also says whether PDM needs a connection to it.</summary>
    private async Task<byte[]> OnUiAsync(Func<Task<bool>> act, int accepted, string? client, bool confirm = false)
    {
        try
        {
            return await Dispatcher.InvokeAsync(async () =>
                !_exiting && await act() ? BridgeProtocol.Ok(accepted, Manager.WantsBrowser(client), confirm) : BridgeProtocol.Error("app")).Task.Unwrap();
        }
        catch (Exception ex)
        {
            Log.Error("Browser request failed", ex);
            return BridgeProtocol.Error("app");
        }
    }

    // Links the user cancelled in PDM's own window. Like IDM: after the second cancel of the same link PDM stops
    // asking and lets the browser download it (the bridge answers "declined", the browser keeps its download).
    private readonly Dictionary<string, (int Cancels, DateTime At)> _cancelled = new(StringComparer.Ordinal);
    private static readonly TimeSpan CancelMemory = TimeSpan.FromHours(24);
    private const int CancelsBeforeDeclining = 2;

    private static string LinkKey(string url) => url.Split('#')[0].Trim().TrimEnd('/');

    /// <summary>The user cancelled PDM's window for this link (or closed it).</summary>
    public void NoteLinkCancelled(string url)
    {
        var key = LinkKey(url);
        var n = _cancelled.TryGetValue(key, out var c) && DateTime.UtcNow - c.At < CancelMemory ? c.Cancels : 0;
        _cancelled[key] = (n + 1, DateTime.UtcNow);
        if (_cancelled.Count > 200) foreach (var old in _cancelled.Where(k => DateTime.UtcNow - k.Value.At > CancelMemory).Select(k => k.Key).ToList()) _cancelled.Remove(old);
    }

    /// <summary>The user took this link (Download / Download later): forget earlier cancels.</summary>
    public void NoteLinkAccepted(string url) => _cancelled.Remove(LinkKey(url));

    private bool LinkDeclined(string url) =>
        _cancelled.TryGetValue(LinkKey(url), out var c) && c.Cancels >= CancelsBeforeDeclining && DateTime.UtcNow - c.At < CancelMemory;

    /// <summary>When PDM has the download(s), in the list on the disk (and shown in its add window when asked): what is to be called
    /// when it is known whose they are (see <see cref="HandOvers"/>). Null: PDM does not take them.</summary>
    private async Task<Action<bool?>?> HandleDownloadsAsync(DownloadMessage m)
    {
        var ask = m.Interactive || m.Items.Count > 1 || Settings.ShowDialogForBrowserDownloads;
        if (ask && !m.Interactive && LinkDeclined(m.Items[0].Url)) // "Download with PDM" always opens the window
        {
            Log.Info("Browser download left to the browser: cancelled twice in PDM");
            return null; // not taken: the extension keeps the download in the browser
        }
        List<DownloadItem> items = [];
        AddDownloadWindow? window = null;
        var ours = new TaskCompletionSource<bool?>(); // what the window waits for before it downloads anything
        void LeaveToBrowser()
        {
            ours.TrySetResult(false);
            window?.GiveBack();
            Manager.Remove(items, deleteFiles: false);
        }
        try
        {
            if (ask)
            {
                // In the list before the browser hears "ok" (it then cancels its own copy): nothing is lost even if PDM
                // closes while the window is open. The window replaces them on Download and removes them on Cancel.
                items = Manager.AddPending(m.Items);
                var known = m.Interactive ? null : ours.Task; // links the user has sent stay with PDM in any case
                window = m.Items.Count == 1 ? new AddDownloadWindow(this, m.Items[0], items, known) : new AddDownloadWindow(this, m.Items, items, known);
                window.ShowAndActivate();
            }
            else
            {
                m.Items[0].Folder ??= Settings.DownloadFolder;
                items = Manager.AddPending(m.Items); // begins when the browser has let go of it: until then it may go on itself
            }
            // Links the user has sent to PDM (interactive) are not downloads of the browser: it has nothing to cancel.
            if (await Manager.SaveAtOnce() || m.Interactive || items.All(i => i.Status == DownloadStatus.Completed)) return taken =>
            {
                if (taken == true || m.Interactive || items.All(i => i.Status == DownloadStatus.Completed))
                {
                    ours.TrySetResult(true);
                    if (!ask && items[0].Status == DownloadStatus.Paused && Manager.Items.Contains(items[0]))
                    {
                        Manager.Resume(items[0]); // when it is its turn: the limit of simultaneous downloads holds here, too
                        Manager.Save();
                        ShowProgress(items[0]);
                    }
                    return;
                }
                if (taken == null)
                {
                    // Neither loaded twice nor lost: it stays in the list and the user decides.
                    Log.Warn("The browser did not say whether it has let go of the download: it stays in the list, paused");
                    ours.TrySetResult(null);
                    if (!ask) NoteUnclear(items[0].FileName);
                    return;
                }
                Log.Info("The browser goes on with the download itself (it did not wait for PDM's answer, or its own was finished already)");
                LeaveToBrowser();
            };
            Tray.Balloon("PDM", Loc.T("ListNotSaved"), System.Windows.Forms.ToolTipIcon.Warning);
        }
        catch (Exception ex)
        {
            Log.Error("Could not add browser download", ex);
        }
        LeaveToBrowser(); // it goes on with them, so PDM does not
        return null;
    }

    /// <summary>Tells the user why a download waits although it was to begin.</summary>
    public void NoteUnclear(string name) => Tray.Balloon("PDM", Loc.F("HandOverUnclear", name), System.Windows.Forms.ToolTipIcon.Warning);

    public void HandleArgs(string[] args, bool fromStart)
    {
        if (args.Contains("--exit", StringComparer.OrdinalIgnoreCase))
        {
            _ = ExitAsync(ask: false);
            return;
        }
        var urls = args.Where(a => FileNames.IsHttpUrl(a, out _)).ToList();
        if (urls.Count == 1) new AddDownloadWindow(this, new AddRequest { Url = urls[0] }).ShowAndActivate();
        else if (urls.Count > 1) new AddDownloadWindow(this, urls.Select(u => new AddRequest { Url = u }).ToList()).ShowAndActivate();
        else if (!fromStart && !args.Contains("--tray", StringComparer.OrdinalIgnoreCase)) ShowMain();
    }

    /// <summary>Extracts the embedded native host and extension and registers the host (HKCU). Runs on every start.</summary>
    private void SetUpBrowserIntegration()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using (var host = asm.GetManifestResourceStream("PDM.NativeHost.exe"))
            {
                if (host != null) NativeHostRegistration.EnsureHostExe(host);
                else Log.Warn("Native host is not embedded in this build");
            }
            if (File.Exists(NativeHostRegistration.HostExePath) && Environment.ProcessPath is { } exe)
                NativeHostRegistration.Register(_allowedOrigins, exe);
        }
        catch (Exception ex) { Log.Error("Native host registration failed", ex); }

        try { BridgeProtocol.ExtensionVersion = ExtractExtension(); }
        catch (Exception ex) { Log.Error("Extension extraction failed", ex); }
        try { ExtractFirefoxExtension(); }
        catch (Exception ex) { Log.Error("Firefox add-on extraction failed", ex); }
        Dispatcher.BeginInvoke(() => Main?.ResetBrowserStatus());
    }

    // ---------------- Firefox ----------------

    /// <summary>Puts the embedded Firefox add-on (.xpi) in %LOCALAPPDATA%\PDM\firefox when it changed.</summary>
    internal static void ExtractFirefoxExtension()
    {
        using var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("firefox.xpi");
        if (res == null) return;
        using var ms = new MemoryStream();
        res.CopyTo(ms);
        var bytes = ms.ToArray();
        Directory.CreateDirectory(FirefoxDir);
        if (File.Exists(FirefoxXpiPath) && File.ReadAllBytes(FirefoxXpiPath).AsSpan().SequenceEqual(bytes)) return;
        File.WriteAllBytes(FirefoxXpiPath + ".new", bytes);
        File.Move(FirefoxXpiPath + ".new", FirefoxXpiPath, overwrite: true);
    }

    /// <summary>Signed by Mozilla: only then does release Firefox keep it installed.</summary>
    public static bool IsSignedXpi(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            return zip.Entries.Any(e => e.FullName is "META-INF/mozilla.rsa" or "META-INF/cose.sig");
        }
        catch { return false; }
    }

    /// <summary>firefox.exe from "App Paths" (where Windows looks it up), else the usual install folders.</summary>
    public static string? FindFirefox()
    {
        foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\firefox.exe");
                if (key?.GetValue("") is string p && File.Exists(p.Trim('"'))) return p.Trim('"');
            }
            catch { }
        }
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Mozilla Firefox", "firefox.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Mozilla Firefox", "firefox.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mozilla Firefox", "firefox.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Opens the add-on in Firefox, which asks to add (or update) it. An unsigned build cannot stay installed in
    /// release Firefox: then about:debugging is opened for a temporary load and the file's path is copied.
    /// <paramref name="quiet"/>: asked by the add-on itself after a PDM update (no message when Firefox is missing).
    /// </summary>
    public static void InstallFirefoxExtension(bool quiet = false)
    {
        var owner = PdmWindow.VisibleOwner();
        var firefox = FindFirefox();
        if (firefox == null || !File.Exists(FirefoxXpiPath))
        {
            if (!quiet) Ui.Info(owner, Loc.T(firefox == null ? "FirefoxMissing" : "FirefoxNoXpi"));
            return;
        }
        try
        {
            if (IsSignedXpi(FirefoxXpiPath))
            {
                Process.Start(new ProcessStartInfo(firefox) { ArgumentList = { FirefoxXpiPath }, UseShellExecute = false });
                return;
            }
            if (quiet) return; // an unsigned build can only be loaded by hand
            try { Clipboard.SetText(FirefoxXpiPath); } catch { }
            Process.Start(new ProcessStartInfo(firefox) { ArgumentList = { "about:debugging#/runtime/this-firefox" }, UseShellExecute = false });
            if (!quiet) Ui.Info(owner, Loc.F("FirefoxUnsigned", FirefoxXpiPath));
        }
        catch (Exception ex) { Log.Error("Opening Firefox failed", ex); }
    }

    public void ReRegister()
    {
        Task.Run(SetUpBrowserIntegration);
    }

    private static string? ManifestVersion(Stream manifest)
    {
        try
        {
            using var doc = JsonDocument.Parse(manifest);
            return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Puts the embedded extension in %LOCALAPPDATA%\PDM\extension when its version differs. Returns the version now on
    /// disk (the extension reloads itself when it sees a newer one), or null when nothing could be written.
    /// </summary>
    internal static string? ExtractExtension()
    {
        using var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("extension.zip");
        if (res == null) return null;
        using var zip = new ZipArchive(res, ZipArchiveMode.Read);
        var entry = zip.GetEntry("manifest.json");
        if (entry == null) return null;
        string? newVersion;
        using (var s = entry.Open()) newVersion = ManifestVersion(s);
        var dir = ExtensionDir;
        var current = Path.Combine(dir, "manifest.json");
        if (File.Exists(current))
        {
            using var s = File.OpenRead(current);
            if (ManifestVersion(s) == newVersion) return newVersion;
        }
        // Extract next to it first (ExtractToDirectory refuses entries that would land outside the folder),
        // then swap; if Opera holds a file open, copy over the old files instead.
        var staging = dir + ".new";
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        zip.ExtractToDirectory(staging);
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            Directory.Move(staging, dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(dir, Path.GetRelativePath(staging, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
            try { Directory.Delete(staging, recursive: true); } catch { }
        }
        Log.Info($"Extension {newVersion} extracted");
        return newVersion;
    }

    // ---------------- events ----------------

    /// <summary>Called after the user started a single download: IDM-style progress window (if enabled).</summary>
    public void ShowProgress(DownloadItem item)
    {
        _watched.Add(item.Id);
        if (Settings.ShowProgressWindow && item.Status != DownloadStatus.Completed) OpenProgress(item);
    }

    public void OpenProgress(DownloadItem item)
    {
        if (_progressWindows.TryGetValue(item.Id, out var existing))
        {
            Native.BringToFront(existing);
            return;
        }
        var w = new ProgressWindow(this, item);
        _progressWindows[item.Id] = w;
        w.Closed += (_, _) => _progressWindows.Remove(item.Id);
        w.ShowAndActivate();
    }

    private void OnCompleted(DownloadItem item)
    {
        if (Settings.AutoExtract && Archives.IsArchive(item.FileName)) _ = ExtractAsync(item, automatic: true);
        var watched = _watched.Remove(item.Id) | _progressWindows.ContainsKey(item.Id);
        if (_progressWindows.TryGetValue(item.Id, out var pw)) pw.Close();
        if (watched && Settings.ShowCompleteDialog)
        {
            new CompleteWindow(this, item).ShowAndActivate();
            return;
        }
        if (Settings.NotifyOnComplete)
            Tray.News(Loc.T("NotifyDone"), item.FileName, System.Windows.Forms.ToolTipIcon.Info, () => OpenFolder(item));
    }

    private void OnFailed(DownloadItem item)
    {
        if (Settings.NotifyOnComplete)
            Tray.News(Loc.T("NotifyFailed"), item.FileName + "\n" + Loc.ErrorText(item.Error), System.Windows.Forms.ToolTipIcon.Warning, ShowMain);
    }

    private async void OnQueueFinished(string queueId)
    {
        var action = Settings.FindQueue(queueId)?.PostAction ?? PostQueueAction.None;
        if (action == PostQueueAction.None) return;
        while (Manager.HasFileWork && !_exiting) await Task.Delay(1000); // the last archive is still being unpacked
        // Exit / sleep / shut down only when nothing else is still downloading.
        if (Manager.ActiveCount > 0 || _exiting) return;
        if (action == PostQueueAction.ExitApp) { _ = ExitAsync(ask: false, byUser: true); return; }
        new CountdownWindow(this, action).ShowAndActivate();
    }

    public async void RunPostAction(PostQueueAction action)
    {
        Log.Info("Post-queue action: " + action);
        if (action == PostQueueAction.Sleep)
        {
            Native.SetSuspendState(false, false, false);
        }
        else if (action == PostQueueAction.Shutdown)
        {
            await Manager.ShutdownAsync();
            try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/s /t 0") { UseShellExecute = false, CreateNoWindow = true }); }
            catch (Exception ex) { Log.Error("Shutdown failed", ex); }
        }
    }

    private void CheckSchedule()
    {
        var now = DateTime.Now;
        var changed = false;
        foreach (var q in Settings.Queues.ToList())
        {
            if (!q.ScheduleEnabled) continue;
            if (q.StartAt is { } start && start <= now)
            {
                if (now - start < TimeSpan.FromMinutes(5) && q.RunsOn(start.DayOfWeek)) { Log.Info("Scheduler: starting queue " + q.Id); Manager.StartQueue(q.Id); }
                while (start <= now) start = start.AddDays(1); // repeats daily (on the chosen days)
                q.StartAt = start;
                changed = true;
            }
            if (q.StopAt is { } stop && stop <= now)
            {
                if (now - stop < TimeSpan.FromMinutes(5) && q.RunsOn(stop.DayOfWeek)) { Log.Info("Scheduler: stopping queue " + q.Id); Manager.StopQueue(q.Id); }
                while (stop <= now) stop = stop.AddDays(1);
                q.StopAt = stop;
                changed = true;
            }
        }
        if (changed) SaveSettings();
    }

    // ---------------- settings ----------------

    private readonly BackgroundSaver<AppSettings> _settingsSaver = new("settings", Store.SaveSettings);
    private Task _settingsSaved = Task.CompletedTask;

    public void SaveSettings()
    {
        Settings.Normalize();
        NetConfig.Configure(Settings);
        _settingsSaved = _settingsSaver.Save(Settings.Copy());
        Manager.ApplySettings(Settings);
        UpdateAllowedOrigins();
        SetClipboardMonitor(Settings.ClipboardMonitor);
        try { Installer.SetRunAtStartup(Settings.StartWithWindows, Environment.ProcessPath); } catch (Exception ex) { Log.Error("Run key", ex); }
    }

    // ---------------- power / speed ----------------

    private bool _keepAwake;

    // ---------------- memory ----------------

    private DateTime _idleSince = DateTime.MaxValue;
    private bool _trimmed;

    /// <summary>
    /// Called every second. After 20 s with no window open and nothing downloading, gives memory back once:
    /// a full garbage collection and a working-set trim (unused pages leave RAM and return only if needed).
    /// Any download or opened window starts the count again.
    /// </summary>
    public void NoteActivity()
    {
        var idle = !Manager.IsBusy && !Windows.OfType<Window>().Any(w => w.IsVisible);
        if (!idle)
        {
            _idleSince = DateTime.MaxValue;
            _trimmed = false;
            return;
        }
        if (_idleSince == DateTime.MaxValue) _idleSince = DateTime.UtcNow;
        if (_trimmed || DateTime.UtcNow - _idleSince < TimeSpan.FromSeconds(20)) return;
        _trimmed = true;
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        Native.SetProcessWorkingSetSize(Native.GetCurrentProcess(), -1, -1);
    }

    /// <summary>An update may restart PDM by itself: nothing runs that this would cut off (a shutdown countdown is a window,
    /// too), and the user is not in the middle of something in one of its windows.</summary>
    public bool MayRestart => !Manager.IsBusy && !Windows.OfType<Window>().Any(w => w.IsVisible && (w != Main || w.IsActive));

    /// <summary>Keeps Windows from sleeping while something downloads (screen may still turn off).</summary>
    public void UpdatePowerState()
    {
        LogLoad();
        var want = Settings.PreventSleep && Manager.IsBusy;
        if (want == _keepAwake) return;
        _keepAwake = want;
        Native.SetThreadExecutionState(want ? Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED : Native.ES_CONTINUOUS);
    }

    private DateTime? _loadSince;
    private TimeSpan _loadCpu;

    /// <summary>
    /// While something downloads, one line every 30 s in the log: how much CPU PDM itself used, its memory, its speed and how
    /// long its window needed at most to react. If the PC feels slow during downloads, the log shows whether PDM is the one
    /// using the CPU (it normally is a few percent) or whether the load is elsewhere (disk, antivirus, network).
    /// </summary>
    private void LogLoad()
    {
        if (Manager.ActiveCount == 0) { _loadSince = null; return; }
        var now = DateTime.UtcNow;
        if (now - _loadSince < TimeSpan.FromSeconds(30)) return;
        try
        {
            using var me = Process.GetCurrentProcess();
            var cpu = me.TotalProcessorTime;
            if (_loadSince is { } since)
            {
                var share = (cpu - _loadCpu).TotalSeconds / (now - since).TotalSeconds / Environment.ProcessorCount * 100;
                static long MB(long bytes) => bytes / (1024 * 1024);
                Log.Info($"Load: PDM CPU {share:0.0}% of the PC, memory {MB(me.WorkingSet64)} MB (its own {MB(me.PrivateMemorySize64)} MB, .NET's part " +
                         $"{MB(GC.GetGCMemoryInfo(GCKind.Any).TotalCommittedBytes)} MB), window reacted within {Manager.LongestWait.TotalMilliseconds:0} ms, threads {me.Threads.Count}, " +
                         $"downloads {Manager.ActiveCount}, speed {Ui.Speed(Manager.TotalSpeed)}, low priority {(GentleMode.IsOn ? "on" : "off")}");
            }
            (_loadSince, _loadCpu) = (now, cpu);
            Manager.LongestWait = TimeSpan.Zero;
        }
        catch { }
    }

    private static readonly int[] SpeedPresetsKBps = [512, 1024, 2048, 5120, 10240];

    /// <summary>Sets the global speed limit (KB/s, 0 = none). Takes effect at once.</summary>
    public void SetGlobalSpeedLimit(int kbps)
    {
        kbps = Math.Max(0, kbps);
        if (kbps > 0) Settings.LastSpeedLimitKBps = kbps;
        Settings.SpeedLimitKBps = kbps;
        SaveSettings();
    }

    /// <summary>
    /// What the speed limit button and the tray menu offer: no limit, a few ready values and a value of your own, with
    /// the current choice ticked. (A one-click switch that turned a limit on without saying so made PDM look slow.)
    /// </summary>
    public List<(string Text, bool Checked, Action Run)> SpeedLimitChoices(Window? owner)
    {
        var current = Settings.SpeedLimitKBps;
        var choices = new List<(string, bool, Action)> { (Loc.T("NoLimit"), current <= 0, () => SetGlobalSpeedLimit(0)) };
        foreach (var kbps in SpeedPresetsKBps)
        {
            var value = kbps;
            choices.Add((Ui.Size(value * 1024L) + "/s", current == value, () => SetGlobalSpeedLimit(value)));
        }
        var custom = current > 0 && !SpeedPresetsKBps.Contains(current);
        choices.Add((Loc.T("SpeedLimitCustom") + (custom ? $"  ({Ui.Size(current * 1024L)}/s)" : ""), custom, () =>
        {
            var initial = (current > 0 ? current : Settings.LastSpeedLimitKBps > 0 ? Settings.LastSpeedLimitKBps : 1024).ToString(CultureInfo.InvariantCulture);
            var text = Ui.Prompt(owner ?? PdmWindow.VisibleOwner(), Loc.T("SpeedLimitToggle"), Loc.T("GlobalSpeedLimitPrompt"), initial);
            if (text != null && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var kbps) && kbps > 0) SetGlobalSpeedLimit(kbps);
        }));
        return choices;
    }

    // ---------------- clipboard ----------------

    public void IgnoreClipboardBriefly() => _ignoreClipboardUntil = DateTime.UtcNow.AddSeconds(2);

    private void SetClipboardMonitor(bool on)
    {
        if (on && _clipboardWindow == null)
        {
            // Message-only window (HWND_MESSAGE) that receives WM_CLIPBOARDUPDATE.
            var p = new HwndSourceParameters("PDM.Clipboard") { ParentWindow = new IntPtr(-3), WindowStyle = 0 };
            _clipboardWindow = new HwndSource(p);
            _clipboardWindow.AddHook(ClipboardHook);
            Native.AddClipboardFormatListener(_clipboardWindow.Handle);
        }
        else if (!on && _clipboardWindow != null)
        {
            Native.RemoveClipboardFormatListener(_clipboardWindow.Handle);
            _clipboardWindow.Dispose();
            _clipboardWindow = null;
        }
    }

    private IntPtr ClipboardHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_CLIPBOARDUPDATE)
            Dispatcher.BeginInvoke(DispatcherPriority.Background, OnClipboardChanged);
        return IntPtr.Zero;
    }

    private void OnClipboardChanged()
    {
        if (DateTime.UtcNow < _ignoreClipboardUntil) return;
        string text;
        try
        {
            if (!Clipboard.ContainsText()) return;
            text = Clipboard.GetText().Trim();
        }
        catch { return; } // clipboard busy
        if (text.Length > 4096 || text.Contains('\n') || !FileNames.IsHttpUrl(text, out var uri)) return;
        if (text == _lastClipboardUrl) return;
        if (!LooksLikeDownload(uri!)) return;
        _lastClipboardUrl = text;
        Tray.Balloon("PDM", Loc.T("ClipboardFound") + "\n" + FileNames.Redact(text), System.Windows.Forms.ToolTipIcon.Info,
            () => new AddDownloadWindow(this, new AddRequest { Url = text }).ShowAndActivate());
    }

    private static readonly HashSet<string> PageExtensions = new(StringComparer.OrdinalIgnoreCase) { "", ".html", ".htm", ".php", ".asp", ".aspx", ".jsp", ".cgi" };

    private static bool LooksLikeDownload(Uri uri)
    {
        var ext = Path.GetExtension(uri.AbsolutePath);
        if (PageExtensions.Contains(ext)) return false;
        return FileCategories.Of("x" + ext) != FileCategory.Other || ext.Length is > 1 and <= 6;
    }

    // ---------------- shell ----------------

    public void ShowMain() => Native.BringToFront(Main);

    public void Open(DownloadItem item)
    {
        var path = item.FullPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) { OpenFolder(item); return; }
        if (Settings.WarnBeforeOpeningExecutables && FileCategories.IsExecutable(path))
        {
            if (!Ui.Confirm(PdmWindow.VisibleOwner(), Loc.F("OpenExeText", item.FileName, FileNames.Redact(item.FinalUrl ?? item.Url)), Loc.T("OpenExeTitle"), MessageBoxImage.Warning))
                return;
        }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Open failed", ex); }
    }

    public void OpenFolder(DownloadItem item)
    {
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!string.IsNullOrEmpty(item.FullPath) && File.Exists(item.FullPath))
                Process.Start(explorer, "/select,\"" + item.FullPath + "\"");
            else if (Directory.Exists(item.Folder))
                Process.Start(explorer, "\"" + item.Folder + "\"");
        }
        catch (Exception ex) { Log.Error("Open folder failed", ex); }
    }

    // ---------------- archives ----------------

    private readonly HashSet<string> _extracting = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Many archives that arrive together are unpacked two at a time: more would only keep the disk busy.</summary>
    private readonly SemaphoreSlim _extractTurns = new(2);

    /// <summary>Extracts a finished archive next to itself; the balloon opens the new folder.</summary>
    public async Task ExtractAsync(DownloadItem item, bool automatic)
    {
        var path = item.FullPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path) || !_extracting.Add(path)) return;
        using var work = Manager.StartFileWork();
        await _extractTurns.WaitAsync();
        try
        {
            var folder = await Archives.ExtractAsync(path);
            Log.Info("Extracted " + item.FileName);
            if (automatic && Settings.DeleteArchiveAfterExtract && RecycleBin.Send(path)) Log.Info("Archive moved to the Recycle Bin");
            Tray.News(Loc.T("Extracted"), Path.GetFileName(folder), System.Windows.Forms.ToolTipIcon.Info, () => OpenPath(folder));
        }
        catch (Exception ex)
        {
            Log.Warn($"Extract failed: {ex.GetType().Name}: {ex.Message}");
            var reason = DiskSpace.IsDiskFull(ex) ? Loc.ErrorText("diskfull")
                : ex is NotSupportedException ? Loc.T("ExtractNoTar")
                : Loc.T("ExtractBad");
            Tray.News(Loc.T("ExtractFailed"), item.FileName + "\n" + reason, System.Windows.Forms.ToolTipIcon.Warning);
        }
        finally
        {
            _extracting.Remove(path);
            _extractTurns.Release();
        }
    }

    /// <summary>Opens a file from the history (same executable warning as the list).</summary>
    public void OpenFile(string path, string? sourceUrl)
    {
        if (!File.Exists(path)) { SelectInExplorer(path); return; }
        if (Settings.WarnBeforeOpeningExecutables && FileCategories.IsExecutable(path))
        {
            if (!Ui.Confirm(PdmWindow.VisibleOwner(), Loc.F("OpenExeText", Path.GetFileName(path), FileNames.Redact(sourceUrl)), Loc.T("OpenExeTitle"), MessageBoxImage.Warning))
                return;
        }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Open failed", ex); }
    }

    /// <summary>Explorer with the file selected, or its folder when the file is gone.</summary>
    public static void SelectInExplorer(string path)
    {
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (File.Exists(path)) Process.Start(explorer, "/select,\"" + path + "\"");
            else if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir)) Process.Start(explorer, "\"" + dir + "\"");
        }
        catch (Exception ex) { Log.Error("Open folder failed", ex); }
    }

    public static void OpenPath(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + path + "\"");
        }
        catch (Exception ex) { Log.Error("Open folder failed", ex); }
    }

    // ---------------- exit ----------------

    /// <summary>
    /// A marker next to the browser bridge: PDM was closed by the user (tray Exit, close without tray, "exit when the
    /// queue is done"). While it exists the bridge does not start PDM again for a browser download, so the browser
    /// keeps the download. It is removed whenever PDM starts. Updates and Windows log-off do not set it.
    /// </summary>
    public static string ClosedByUserFlag => Path.Combine(AppPaths.HostDir, "closed-by-user.flag");

    public async Task ExitAsync(bool ask, bool? byUser = null)
    {
        if (_exiting || ask && _asking) return;
        var active = Manager.ActiveCount;
        if (ask && active > 0)
        {
            _asking = true;
            try { if (!Ui.Confirm(PdmWindow.VisibleOwner(), Loc.F("ExitWhileActive", active), "PDM")) return; }
            finally { _asking = false; }
            if (_exiting) return; // an update or the setup has ended PDM while the question was open
        }
        if (byUser ?? ask)
        {
            try { Directory.CreateDirectory(AppPaths.HostDir); File.WriteAllText(ClosedByUserFlag, DateTime.Now.ToString("o")); } catch { }
        }
        _exiting = true;
        Log.Info("Exiting");
        EndForSure(TimeSpan.FromSeconds(ask ? 60 : 12)); // setup waits 15 seconds, the updater 30
        _scheduleTimer?.Stop();
        SetClipboardMonitor(false);
        var clock = Stopwatch.StartNew();
        try { await Manager.ShutdownAsync(); } catch (Exception ex) { Log.Error("Shutdown", ex); }
        await _settingsSaved;
        Manager.Dispose();
        _pipe?.Dispose();
        var saved = clock.Elapsed.TotalSeconds;
        Tray.Dispose();
        if (clock.Elapsed.TotalSeconds > 1)
            Log.Info($"Ending took {clock.Elapsed.TotalSeconds:0.0} s: saving everything {saved:0.0} s, taking the icon from the taskbar {clock.Elapsed.TotalSeconds - saved:0.0} s");
        Main.AllowClose = true;
        Shutdown();
    }

    private bool _asking;

    /// <summary>
    /// A PDM that is still there without its window could neither be started again nor updated. Normally it has long saved
    /// everything and ended when this time is up.
    /// </summary>
    private static void EndForSure(TimeSpan limit) => new Thread(() =>
    {
        Thread.Sleep(limit);
        Log.Error("Still running after the exit");
        Log.Flush();
        Process.GetCurrentProcess().Kill();
    }) { IsBackground = true }.Start();

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Windows is logging off: save progress so downloads resume next time.
        try { Manager.SaveNow(); } catch { }
        _settingsSaved.Wait(TimeSpan.FromSeconds(3));
        Log.Info("Windows is ending the session");
        Log.Flush();
        // WPF closes PDM now: no question about running downloads in the way of Windows.
        _exiting = true;
        if (Main is { } main) main.AllowClose = true;
        base.OnSessionEnding(e);
    }
}

internal static class WindowExtensions
{
    public static void ShowAndActivate(this Window w)
    {
        w.Show();
        Native.BringToFront(w);
    }
}
