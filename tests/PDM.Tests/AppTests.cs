using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PDM.Core;
using PDM.Core.Engine;
using PDM.Core.Ipc;
using PDM.Core.Models;
using PDM.Core.Relay;

namespace PDM.Tests;

/// <summary>
/// The finished program with a real browser ("--browser=path of the browser --app=path of PDM-Setup.exe"), from setting it up
/// to removing it; PDM's windows are operated from outside, like a user does. With "--published=PDM-Setup.exe of the newest
/// release" also the updates from that release and to it. PDM uses its normal folders, so this only starts where it has never
/// been used: on a build server.
/// </summary>
internal static partial class Program
{
    private const string MainTitle = "PDM — Download Manager", AskWindow = "Download Info", DoneWindow = "Download complete", SetupTitle = "PDM Setup";
    private const string ShortcutBox = "Create a desktop shortcut", StartupBox = "Start with Windows (in tray)";
    private static string _setupExe = "";
    private static string InstalledExe => Path.Combine(AppPaths.InstallDir, "PDM.exe");

    private static async Task RunAppTestsAsync(string browserExe, string setupExe, string? published)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("PDM.exe needs Windows");
        AppPaths.DataRootOverride = null;
        if (Directory.Exists(AppPaths.DataRoot)) throw new Exception($"PDM is used on this PC ({AppPaths.DataRoot}); this test is for build servers");
        _setupExe = Path.GetFullPath(setupExe);
        var folder = Directory.CreateDirectory(Path.Combine(_work, "app")).FullName;
        var settings = new AppSettings
        {
            Language = "en", AutoUpdate = false, MinimizeToTray = false, ClipboardMonitor = false, ProxyMode = ProxyMode.None,
            DownloadFolder = Path.Combine(folder, "saved by PDM"),
        };
        settings.Normalize();
        Store.SaveSettings(settings);
        RealBrowser? browser = null;
        async Task StartBrowserAsync(string its)
        {
            browser?.Dispose();
            (var profile, _keptFolder) = NewProfile(Path.Combine(folder, its));
            browser = _browser = await RealBrowser.StartAsync(browserExe, profile, Path.Combine(AppPaths.DataRoot, "extension"), _srv.Base);
        }
        try
        {
            await RunAsync("PDM-Setup.exe: sets PDM up for this user and starts it; extension and helper are in place", TestAppSetup);
            await RunAsync("PDM.exe with an address: opens the window in the PDM that is running", TestAppAddress);
            await RunAsync("PDM.exe: starts in the tray", TestAppStart);
            await StartBrowserAsync("first");
            await RunAsync("PDM.exe: click in the browser → PDM's window → Download → fetched through the browser, a site only it reaches", TestAppHandOver);
            await RunAsync("PDM.exe: a site PDM reaches → its own connection", TestAppOwnConnection);
            await RunAsync("PDM.exe: link cancelled twice → the browser downloads it itself the third time", TestAppCancelledTwice);
            await RunAsync("PDM.exe: idle in the tray", TestAppIdle);
            await RunAsync("PDM.exe: the list cannot be written → the browser downloads the file itself, nothing stays in PDM; works again → PDM takes it", Contained(TestAppListNotWritten));
            await RunAsync("PDM.exe: the browser cannot stop its own download → only that one; it does not say → waits in the list, does not begin", Contained(TestAppUnconfirmed));
            await RunAsync("PDM.exe: 500 links at once with 10,000 records → never more at once than allowed, the window goes on answering", Contained(TestAppManyLinks));
            await RunAsync("PDM.exe: big files at full speed, one after another → memory stays, the window goes on answering, SHA-256", Contained(TestAppFullSpeed));
            await RunAsync("PDM.exe: the taskbar does not answer for a while → the window and the download go on", Contained(TestAppFrozenTaskbar));
            await RunAsync("PDM.exe: the icon near the clock: the window hides there and comes back, the menu works, 'Exit' asks about a running download", Contained(TestAppTray));
            await RunAsync("PDM.exe: setup or Windows ends it while it asks about a running download → it ends, and goes on with the download next time", Contained(TestAppEndedWhileAsking));
            await RunAsync("PDM.exe: not running → a click in the browser starts it", TestAppStartedByBrowser);
            await RunAsync("PDM.exe: closed by the user → stays closed, the browser downloads the file itself", TestAppClosedByUser);
            await RunAsync("PDM-Setup.exe again, while PDM runs: offers what is set now, replaces PDM", TestAppSetupAgain);
            await RunAsync("Uninstall, settings kept: nothing else stays, also when the last message is open for a while; the browser goes on without PDM", () => TestAppUninstall(everything: false));
            await RunAsync("Set up once more: settings are back, the browser's extension works again", TestAppSetupOnceMore);
            await RunAsync("Uninstall with settings: nothing stays", () => TestAppUninstall(everything: true));

            if (published == null) return;
            const string from = "Update from the newest release to this version: goes on with a running download; the extension loads its new files and lends its browser";
            const string to = "Update from this version to the newest release: found, checked, installed as soon as no window is open";
            if (!File.Exists(published))
            {
                Skip(from, "no release to start from");
                Skip(to, "no release to update to");
                return;
            }
            (settings.AutoUpdate, settings.MinimizeToTray) = (true, true); // as a user has it
            Store.SaveSettings(settings);
            await RunAsync(from, () => TestAppTakesOver(Path.GetFullPath(published), () => StartBrowserAsync("second")));
            await RunAsync(to, () => TestAppUpdate(Path.GetFullPath(published), () => StartBrowserAsync("third")));
            try
            {
                StartApp("--uninstall");
                await AnswerAsync(SetupTitle, "Yes", "Uninstall PDM?");
                await AnswerAsync(SetupTitle, "Yes", "Also delete settings");
                await AnswerAsync(SetupTitle, "OK", "PDM was removed");
            }
            catch (Exception ex) { Note("PDM stays on this PC: " + ex.Message); }
        }
        finally
        {
            browser?.Dispose();
            foreach (var p in AppProcesses()) p.Kill();
        }
    }

    private static Process[] AppProcesses() => Process.GetProcessesByName("PDM");

    private static void StartApp(params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(InstalledExe, args) { UseShellExecute = false });
    }

    private static async Task StopAppAsync()
    {
        StartApp("--exit"); // like the updater: not the user's wish
        Assert(await Until(() => AppProcesses().Length == 0, 20), "closed");
    }

    /// <summary>When such a test fails, the next ones do not begin with what it left behind: a full list, running downloads, open questions.</summary>
    private static Func<Task> Contained(Func<Task> test)
    {
        var usual = Store.LoadSettings();
        return async () =>
        {
            try { await test(); }
            catch (Exception ex) when (ex is not SkippedException)
            {
                foreach (var p in AppProcesses()) { p.Kill(); p.WaitForExit(5000); }
                foreach (var file in Directory.GetFiles(Path.Combine(_work, "app", "saved by PDM"), "*", SearchOption.AllDirectories))
                    if (Path.GetFileName(file) != "by click.zip") File.Delete(file); // that one the uninstall has to leave alone
                Store.SaveDownloads([]);
                Store.SaveSettings(usual);
                StartApp("--tray");
                await AnswersAsync();
                throw;
            }
        };
    }

    /// <summary>PDM's main window, shown if it was not.</summary>
    private static async Task<IntPtr> ShowMainAsync()
    {
        StartApp();
        IntPtr main = default;
        Assert(await Until(() => (main = FindWindowW(null, MainTitle)) != default, 60), "main window");
        Assert(await Until(() => AppProcesses().Length == 1, 20), "PDM runs once"); // the second one only passes on the wish
        return main;
    }

    /// <summary>PDM answers on its pipe.</summary>
    private static async Task AnswersAsync()
    {
        var ping = Encoding.UTF8.GetBytes("{\"origin\":\"" + ExtensionInfo.Origin + "\",\"msg\":{\"type\":\"ping\"}}");
        for (var end = DateTime.UtcNow.AddSeconds(60); ; await Task.Delay(50))
            try
            {
                var answer = Encoding.UTF8.GetString(await PipeClient.SendAsync(AppPaths.PipeName, ping, TimeSpan.FromSeconds(1)) ?? []);
                Assert(answer.Contains("\"ok\":true"), "answer: " + answer);
                return;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException && DateTime.UtcNow < end) { }
    }

    /// <summary>
    /// Waits for a window of PDM (until <paramref name="text"/> can be read in it), opens its <paramref name="tab"/>, ticks the box
    /// <paramref name="tick"/>, presses one of its buttons and waits until the window is closed, or not when it
    /// <paramref name="stays"/>. Returns what could be read in it before. Uses Windows' interface for screen readers.
    /// </summary>
    private static async Task<string> PressAsync(string window, string button, string text = "", string tab = "", string tick = "", bool stays = false, int seconds = 40)
    {
        const string script = ScreenReader + """

            $children = [Windows.Automation.TreeScope]::Children
            $all = [Windows.Automation.Condition]::TrueCondition
            $windows = Where-It ($element::ControlTypeProperty) ($type::Window)
            # A window that belongs to another one is found inside that one.
            function Find-Window($condition) {
              for ($level = @($element::RootElement); $level; $level = @($level | ForEach-Object { $_.FindAll($children, $windows) })) {
                foreach ($in in $level) { if ($found = $in.FindFirst($children, [Windows.Automation.AndCondition]::new($windows, $condition))) { return $found } }
              }
            }
            function Get-Mark($box) { if ($box.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'On') { '[x]' } else { '[ ]' } }
            $seen = '(window did not appear)'
            $end = (Get-Date).AddSeconds($env:PDM_WAIT)
            while ((Get-Date) -lt $end) {
              Start-Sleep -Milliseconds 100
              try {
                $w = Find-Window (Where-It ($element::NameProperty) $env:PDM_WINDOW)
                if (-not $w) { continue }
                if ($env:PDM_TAB) {
                  $page = Find-All $w ($type::TabItem) | Where-Object { $_.Current.Name -eq $env:PDM_TAB } | Select-Object -First 1
                  if (-not $page) { $seen = "(no tab '$env:PDM_TAB')"; continue }
                  $page = $page.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
                  if (-not $page.Current.IsSelected) { $page.Select(); continue }
                }
                $boxes = @(Find-All $w ($type::CheckBox))
                $seen = (@(Find-All $w ($type::Text) | ForEach-Object { $_.Current.Name }) + @($boxes | ForEach-Object { "$(Get-Mark $_) $($_.Current.Name)" })) -join ' | '
                if (-not $seen.Contains([string]$env:PDM_TEXT)) { continue }
                $b = Find-All $w ($type::Button) | Where-Object { $_.Current.Name -eq $env:PDM_BUTTON -and $_.Current.IsEnabled } | Select-Object -First 1
                if (-not $b) { $seen += " (no button '$env:PDM_BUTTON')"; continue }
                if ($env:PDM_TICK) {
                  $box = $boxes | Where-Object { $_.Current.Name -eq $env:PDM_TICK } | Select-Object -First 1
                  if (-not $box) { $seen += " (no box '$env:PDM_TICK')"; continue }
                  if ((Get-Mark $box) -eq '[ ]') { $box.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() }
                }
                $handle = $w.Current.NativeWindowHandle
                $b.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                $closed = $env:PDM_STAYS
                while (-not $closed) {
                  Start-Sleep -Milliseconds 100
                  try { $closed = -not (Find-Window (Where-It ($element::NativeWindowHandleProperty) $handle)) } catch { } # it is just closing
                }
                [Console]::Out.Write($seen)
                exit 0
              } catch { $problem = $_ }
            }
            $open = @($element::RootElement.FindAll($children, $all) | ForEach-Object { $_.Current.Name; $_.FindAll($children, $windows) | ForEach-Object { '> ' + $_.Current.Name } }) -join ' | '
            [Console]::Out.Write("$seen $problem; open windows: $open")
            exit 1
            """;
        return await RunScriptAsync($"'{button}' in '{window}'{(text.Length > 0 ? $" with '{text}'" : "")}", script, seconds + 30,
            ("WINDOW", window), ("BUTTON", button), ("TEXT", text), ("TAB", tab), ("TICK", tick), ("STAYS", stays ? "1" : ""), ("WAIT", seconds.ToString()));
    }

    /// <summary>What a script that operates windows begins with: Windows' interface for screen readers.</summary>
    private const string ScreenReader = """
        $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
        $element = [Windows.Automation.AutomationElement]
        $type = [Windows.Automation.ControlType]
        function Where-It($property, $value) { [Windows.Automation.PropertyCondition]::new($property, $value) }
        function Find-All($in, $what) {
          $in.FindAll([Windows.Automation.TreeScope]::Descendants, (Where-It ($element::ControlTypeProperty) $what)) | Where-Object { -not $_.Current.IsOffscreen }
        }
        """;

    /// <summary>What the script writes; it ends with 0 when it could do its work.</summary>
    private static async Task<string> RunScriptAsync(string what, string script, int seconds, params (string Name, string Value)[] values)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var (name, value) in values) psi.Environment["PDM_" + name] = value;
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var (output, errors) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(seconds));
        Assert(p.ExitCode == 0, $"{what}; seen: {await output} {await errors}");
        return await output;
    }

    /// <summary>Tells PDM what the taskbar tells it when the user does something with its icon near the clock.</summary>
    private static void TellIcon(int process, params nint[] events)
    {
        foreach (var window in WindowsOf(process).Where(IsWindowsForms))
            foreach (var what in events) PostMessageW(window, 0x800 /* the number Windows Forms has the taskbar use */, 0, what);
    }

    /// <summary>In PDM only the icon and its menus.</summary>
    private static bool IsWindowsForms(IntPtr window)
    {
        var name = new char[256];
        return new string(name, 0, GetClassNameW(window, name, name.Length)).StartsWith("WindowsForms10.");
    }

    /// <summary>
    /// Clicks PDM's icon near the clock with the right button, then a line in its menu, a line in the menu which that opens and so on.
    /// Returns the lines of all these menus, ticked ones with [x].
    /// </summary>
    private static async Task<string> ChooseNearClockAsync(int process, params string[] lines)
    {
        const string script = ScreenReader + """

            function Get-Pattern($of, $pattern) { $found = $null; if ($of.TryGetCurrentPattern($pattern::Pattern, [ref]$found)) { $found } }
            $lines = @(Find-All ($element::FromHandle([IntPtr][long]$env:PDM_MENU)) ($type::MenuItem))
            $names = $lines | ForEach-Object { if ((Get-Pattern $_ ([Windows.Automation.TogglePattern])).Current.ToggleState -eq 'On') { "[x] $($_.Current.Name)" } else { $_.Current.Name } }
            [Console]::Out.Write(@($names) -join ' | ')
            $line = $lines | Where-Object { $_.Current.Name -eq $env:PDM_LINE } | Select-Object -First 1
            if (-not $line) { exit 1 }
            if ($more = Get-Pattern $line ([Windows.Automation.ExpandCollapsePattern])) { $more.Expand() }
            else { $line.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
            exit 0
            """;
        List<IntPtr> Menus() => WindowsOf(process).Where(w => IsWindowVisible(w) && IsWindowsForms(w)).ToList();
        Eq(0, Menus().Count, "open menus");
        TellIcon(process, 0x204 /* WM_RBUTTONDOWN */, 0x205 /* WM_RBUTTONUP */);
        List<IntPtr> read = [];
        List<string> seen = [];
        foreach (var line in lines)
        {
            Assert(await Until(() => Menus().Except(read).Any(), 10), $"a menu for '{line}'; seen: {string.Join(" > ", seen)}");
            read.Add(Menus().Except(read).First());
            seen.Add(await RunScriptAsync($"'{line}' in the menu near the clock", script, 40, ("MENU", read[^1].ToString()), ("LINE", line)));
        }
        Assert(await Until(() => Menus().Count == 0, 10), "the menu closes");
        return string.Join(" > ", seen);
    }

    /// <summary>
    /// Waits for one of Windows' own message boxes, in which <paramref name="text"/> can be read, presses one of its buttons and
    /// waits until it is closed.
    /// </summary>
    private static async Task AnswerAsync(string title, string button, string text, double seconds = 40)
    {
        var seen = "(message did not appear)";
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(100))
            for (IntPtr box = default; (box = FindWindowExW(default, box, "#32770", title)) != default;)
            {
                List<(IntPtr Handle, string Text)> parts = [];
                for (IntPtr part = default; (part = FindWindowExW(box, part, null, null)) != default;) parts.Add((part, TextOf(part)));
                seen = string.Join(" | ", parts.Select(p => p.Text));
                var pressed = parts.FirstOrDefault(p => p.Text.Replace("&", "") == button).Handle;
                if (pressed == default || !seen.Contains(text)) continue;
                PostMessageW(box, 0x111 /* WM_COMMAND */, GetDlgCtrlID(pressed), pressed);
                Assert(await Until(() => !IsWindow(box), 20), $"closed by '{button}': {seen}");
                return;
            }
        throw new Exception($"'{button}' in the message '{title}' with '{text}'; seen: {seen}");
    }

    private static string TextOf(IntPtr window)
    {
        var text = new char[1024];
        SendMessageTimeoutW(window, 0xD /* WM_GETTEXT */, text.Length, text, 2 /* SMTO_ABORTIFHUNG */, 2000, out var length);
        return new string(text, 0, (int)length);
    }

    /// <summary>The download as PDM keeps it in its list, when it is done.</summary>
    private static async Task<DownloadItem> DownloadedAsync(string url)
    {
        DownloadItem? item = null;
        await Until(() => (item = SavedList().FirstOrDefault(i => i.Url == url)) is { Status: DownloadStatus.Completed or DownloadStatus.Error }, 60);
        Assert(item is { Status: DownloadStatus.Completed }, $"completed: {item?.Status} {item?.Error}");
        return item!;
    }

    /// <summary>PDM's list as it is on the disk now; empty while it is being replaced.</summary>
    private static List<DownloadItem> SavedList()
    {
        try
        {
            using var file = new FileStream(Store.DownloadsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(file, PdmJson.Default.ListDownloadItem)!;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private static string DesktopLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PDM.lnk");
    private static string StartMenuLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PDM.lnk");

    private static object? UserSetting(string key, string name)
    {
        using var k = Registry.CurrentUser.OpenSubKey(key);
        return k?.GetValue(name);
    }

    private static object? RunsAtStartup => UserSetting(@"Software\Microsoft\Windows\CurrentVersion\Run", "PDM");
    /// <summary>What "Installed apps" in Windows' settings starts to remove PDM.</summary>
    private static object? UninstallCommand => UserSetting(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\PDM", "UninstallString");

    /// <summary>Runs PDM-Setup.exe up to "Setup complete". Returns what it offered.</summary>
    private static async Task<string> SetUpAsync(string? exe = null, string tick = "")
    {
        exe ??= _setupExe;
        using (Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })) { }
        var offered = await PressAsync(SetupTitle, "Install", tick: tick, stays: true);
        await PressAsync(SetupTitle, "Launch PDM", "Setup complete.");
        await AnswersAsync();
        Assert(await Until(() => FindWindowW(null, MainTitle) != default, 20), "main window");
        Eq(1, AppProcesses().Length, "PDM runs once");
        Eq(Sha(exe), Sha(InstalledExe), "PDM.exe");
        // The extension's folder appears complete, at once.
        Assert(await Until(() => NativeHostRegistration.IsRegistered() && File.Exists(Path.Combine(AppPaths.DataRoot, "extension", "manifest.json")), 30), "extension and helper");
        Eq($"\"{InstalledExe}\" --uninstall", UninstallCommand, "in the list of installed apps");
        Assert(File.Exists(StartMenuLink), "in the start menu");
        return offered;
    }

    private static async Task TestAppSetup()
    {
        var offered = await SetUpAsync(tick: StartupBox);
        Assert(offered.Contains("[x] " + ShortcutBox) && offered.Contains("[ ] " + StartupBox), "offered: " + offered);
        Assert(File.Exists(DesktopLink), "on the desktop");
        Eq($"\"{InstalledExe}\" --tray", RunsAtStartup, "starts with Windows");
    }

    private static async Task TestAppSetupAgain()
    {
        StartApp("--tray");
        await AnswersAsync();
        using var before = AppProcesses().Single();
        File.Delete(DesktopLink); // the user does not want it
        var offered = await SetUpAsync();
        Assert(offered.Contains("[ ] " + ShortcutBox) && offered.Contains("[x] " + StartupBox), "offered: " + offered);
        Assert(before.HasExited, "the old PDM has ended");
        Assert(!File.Exists(DesktopLink), "not on the desktop again");
        Eq($"\"{InstalledExe}\" --tray", RunsAtStartup, "still starts with Windows");
    }

    private static async Task TestAppSetupOnceMore()
    {
        await SetUpAsync();
        Eq("en", Store.LoadSettings().Language, "settings");
        Assert(Store.LoadDownloads().Any(d => d.FileName == "wakes.zip"), "list");
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        await ClickAsync(page, "/file/3000000/again.zip");
        await PressAsync(AskWindow, "Cancel");
        await NothingKeptAsync();
    }

    /// <summary>Removes PDM while it runs.</summary>
    private static async Task TestAppUninstall(bool everything)
    {
        StartApp("--uninstall");
        await AnswerAsync(SetupTitle, "Yes", "Uninstall PDM?");
        await AnswerAsync(SetupTitle, everything ? "Yes" : "No", "Also delete settings");
        Assert(await Until(() => UninstallCommand == null, 30), "still in the list of installed apps");
        await Task.Delay(5000); // the user reads the last message
        await AnswerAsync(SetupTitle, "OK", "PDM was removed");
        string[] stay = everything ? [] : [AppPaths.DataRoot, AppPaths.DataDir, AppPaths.LogDir];
        string[] Left() => [.. new[] { AppPaths.InstallDir, AppPaths.DataRoot }.Where(Directory.Exists).SelectMany(d => Entries(d).Prepend(d)).Except(stay)];
        static string[] Entries(string folder) { try { return Directory.GetFileSystemEntries(folder); } catch (DirectoryNotFoundException) { return []; } }
        Assert(await Until(() => Left().Length == 0, 20), "left behind: " + string.Join(", ", Left()));
        Eq(0, AppProcesses().Length, "PDM is not running");
        Assert(!File.Exists(DesktopLink) && !File.Exists(StartMenuLink), "links");
        Eq(null, RunsAtStartup, "starts with Windows");
        Assert(!NativeHostRegistration.IsRegistered(), "registered with the browsers");
        Eq(!everything, File.Exists(Store.SettingsPath) && File.Exists(Store.DownloadsPath), "settings and list");
        Assert(File.Exists(Path.Combine(_work, "app", "saved by PDM", "Compressed", "by click.zip")), "downloaded files stay");
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        await ClickAsync(page, "/file/3000000/without.zip");
        await KeptAsync("without.zip", 3_000_000);
    }

    private static async Task TestAppAddress()
    {
        var url = $"{_srv.BaseLocalhost}/file/2000000/typed.zip";
        StartApp(url);
        await PressAsync("New Download", "Download", "MB");
        var item = await DownloadedAsync(url);
        Eq(TestServer.ExpectedSha(2_000_000), Sha(item.FullPath), "sha256");
        await PressAsync(DoneWindow, "Close");
        Assert(await Until(() => AppProcesses().Length == 1, 10), "PDM runs once");
    }

    private static async Task TestAppStart()
    {
        await StopAppAsync();
        var sw = Stopwatch.StartNew();
        StartApp("--tray");
        await AnswersAsync();
        Note($"answers {sw.Elapsed.TotalSeconds:F1} s after it was started");
        Eq(IntPtr.Zero, FindWindowW(null, MainTitle), "no window");
    }

    private static async Task TestAppHandOver()
    {
        var answer = await AskHelperAsync();
        Assert(answer.Contains("\"ok\":true"), "the extension asks PDM: " + answer);
        await FetchedThroughBrowserAsync();
    }

    /// <summary>A click on a file of a site that only the browser reaches.</summary>
    private static async Task FetchedThroughBrowserAsync()
    {
        const int size = 20_000_000;
        const string site = "http://blocked.test";
        var path = $"/file/{size}/by%20click.zip?mode=cookie";
        var folder = Path.Combine(_work, "app");
        var saved = Path.Combine("saved by PDM", "Compressed", "by click.zip");
        if (Directory.Exists(Path.GetDirectoryName(Path.Combine(folder, saved)))) File.Delete(Path.Combine(folder, saved));
        var page = await _browser.OpenAsync(site + "/site/index.html");
        await _browser.RunAsync(page, "document.cookie = 'session=abc; path=/'");
        await ClickAsync(page, path);
        Note("PDM's window: " + await PressAsync(AskWindow, "Download", "via "));
        var item = await DownloadedAsync(site + path);
        Assert(item.ViaBrowser, "through the browser");
        Note($"through {RelayHub.NameOf(item.BrowserId) ?? item.BrowserId}");
        Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
        Eq(saved, Path.GetRelativePath(folder, item.FullPath), "saved as");
        await NothingKeptAsync();
        await PressAsync(DoneWindow, "Close");
    }

    private static async Task TestAppOwnConnection()
    {
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        await ClickAsync(page, "/file/5000000/open.zip");
        await PressAsync(AskWindow, "Download");
        var item = await DownloadedAsync($"{_srv.BaseLocalhost}/file/5000000/open.zip");
        Assert(!item.ViaBrowser, "PDM's own connection");
        Eq(TestServer.ExpectedSha(5_000_000), Sha(item.FullPath), "sha256");
        await NothingKeptAsync();
        await PressAsync(DoneWindow, "Close");
    }

    private static async Task TestAppCancelledTwice()
    {
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        for (var i = 0; i < 2; i++)
        {
            await ClickAsync(page, "/file/3000000/unwanted.zip");
            await PressAsync(AskWindow, "Cancel");
            await NothingKeptAsync();
        }
        await ClickAsync(page, "/file/3000000/unwanted.zip");
        await KeptAsync("unwanted.zip", 3_000_000);
        Eq(IntPtr.Zero, FindWindowW(null, AskWindow), "PDM's window");
        // "Download with PDM" in the browser's menu is a wish of its own.
        await OpenPopupAsync(); // the extension may be asleep
        var answer = await FromExtensionAsync($"{{ type: 'download', interactive: true, source: 'menu', items: [{{ url: '{_srv.BaseLocalhost}/file/3000000/unwanted.zip' }}] }}");
        Assert(answer.Contains("\"ok\":true"), "asked for in the menu: " + answer);
        await PressAsync(AskWindow, "Cancel");
    }

    private static async Task TestAppListNotWritten()
    {
        var url = $"{_srv.BaseLocalhost}/file/3000000/not%20noted.zip";
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        // What a virus scanner or a backup does, only longer.
        FileStream Block() => new(Store.DownloadsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using (Block())
        {
            for (var i = 0; i < 2; i++)
            {
                await ClickAsync(page, url);
                Assert(await Until(() => FindWindowW(null, AskWindow) != default, 20), "PDM's window");
                await KeptAsync("not noted.zip", 3_000_000);
                Assert(await Until(() => FindWindowW(null, AskWindow) == default, 10), "PDM's window has closed");
            }
        }
        await ClickAsync(page, url); // that was not the user's "Cancel" twice
        await PressAsync(AskWindow, "Download");
        var item = await DownloadedAsync(url);
        Eq(TestServer.ExpectedSha(3_000_000), Sha(item.FullPath), "sha256");
        await NothingKeptAsync();
        Eq(1, Store.LoadDownloads().Count(i => i.Url == url), "in PDM's list");
        await PressAsync(DoneWindow, "Close");

        // PDM set to start without asking, slowly.
        var usual = Store.LoadSettings();
        var settings = Store.LoadSettings();
        (settings.ShowDialogForBrowserDownloads, settings.SpeedLimitKBps, settings.MaxConcurrentDownloads) = (false, 300, 1);
        await StopAppAsync();
        Store.SaveSettings(settings);
        StartApp("--tray");
        await AnswersAsync();
        using (Block())
        {
            await ClickAsync(page, "/file/6000000/not%20asked.zip");
            await KeptAsync("not asked.zip", 6_000_000);
        }
        using (var pdm = AppProcesses().Single())
            Assert(await Until(() => { pdm.Refresh(); return pdm.MainWindowHandle == default; }, 10), "a window of PDM is still open: " + pdm.MainWindowTitle);
        await ClickAsync(page, "/file/2000000/straight.zip"); // now it can be written: begins without a question
        Eq(TestServer.ExpectedSha(2_000_000), Sha((await DownloadedAsync($"{_srv.BaseLocalhost}/file/2000000/straight.zip")).FullPath), "sha256");
        await PressAsync(DoneWindow, "Close");
        string[] two = ["first.zip", "second.zip"]; // one at a time is allowed
        foreach (var name in two) await ClickAsync(page, "/file/1500000/" + name);
        Assert(await Until(() => two.All(n => Store.LoadDownloads().Any(i => i.Url.EndsWith(n))), 20), "both in PDM's list");
        await Task.Delay(1500);
        Eq(1, Store.LoadDownloads().Count(i => two.Any(i.Url.EndsWith) && i.Status == DownloadStatus.Queued), "waits for its turn");
        foreach (var name in two)
        {
            Eq(TestServer.ExpectedSha(1_500_000), Sha((await DownloadedAsync($"{_srv.BaseLocalhost}/file/1500000/{name}")).FullPath), name);
            await PressAsync(DoneWindow, "Close");
        }
        await NothingKeptAsync();
        await StopAppAsync();
        Eq(0, Store.LoadDownloads().Count(i => i.Url.Contains("asked")), "in PDM's list");
        Eq(0, Directory.GetFiles(settings.DownloadFolder, "not asked*", SearchOption.AllDirectories).Length, "left in PDM's folder");
        Store.SaveSettings(usual);
        StartApp("--tray");
        await AnswersAsync();
    }

    private static async Task TestAppUnconfirmed()
    {
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        await WithExtensionAsync(CannotStop, CanStop, async () =>
        {
            await ClickAsync(page, "/file/3000000/still%20in%20the%20browser.zip");
            await KeptAsync("still in the browser.zip", 3_000_000);
            Assert(await Until(() => FindWindowW(null, AskWindow) == default, 10), "PDM's window has closed");
        });
        await WithExtensionAsync(FallsSilent, Speaks, async () =>
        {
            await ClickAsync(page, "/file/3000000/silent.zip");
            await PressAsync(AskWindow, "Download");
            Assert(await Until(() => FindWindowW(null, AskWindow) == default, 30), "PDM's window has closed");
            await KeptAsync("silent.zip", 3_000_000); // the browser went on with it in the end: PDM must not have
        });
        await Task.Delay(1000);
        await StopAppAsync();
        var list = Store.LoadDownloads();
        Eq(0, list.Count(i => i.Url.Contains("still")), "the browser's file in PDM's list");
        Eq(DownloadStatus.Paused, list.Single(i => i.Url.Contains("silent")).Status, "waits in the list");
        Eq(0, list.Single(i => i.Url.Contains("silent")).DownloadedBytes, "loaded");
        Store.SaveDownloads(list.Where(i => !i.Url.Contains("silent")).ToList());
        StartApp("--tray");
        await AnswersAsync();
    }

    /// <summary>
    /// Asks a window of PDM over and over whether it reacts: the longest it takes is how long a click can have to wait. (Pressing
    /// a button from outside goes through the interface for screen readers, which keeps PDM busy for a moment, too.)
    /// </summary>
    private sealed class WindowWatch : IDisposable
    {
        private readonly Thread _thread;
        private volatile bool _ended;
        private long _longest;
        private long _asked;

        public WindowWatch(IntPtr window)
        {
            _thread = new Thread(() =>
            {
                for (; !_ended; Thread.Sleep(5))
                {
                    var asked = Stopwatch.GetTimestamp();
                    Interlocked.Exchange(ref _asked, asked);
                    SendMessageTimeoutW(window, 0 /* WM_NULL */, 0, [], 0, 120_000, out _);
                    Interlocked.Exchange(ref _asked, 0);
                    var took = Stopwatch.GetElapsedTime(asked).Ticks;
                    if (took > Interlocked.Read(ref _longest)) Interlocked.Exchange(ref _longest, took);
                }
            }) { IsBackground = true };
            _thread.Start();
        }

        /// <summary>The longest since this was last asked, in milliseconds. From five seconds on Windows itself says "not responding".</summary>
        public double Longest(double limit = 5000)
        {
            var waiting = Interlocked.Read(ref _asked) is > 0 and var asked ? Stopwatch.GetElapsedTime(asked).Ticks : 0; // has not answered yet
            var longest = new TimeSpan(Math.Max(waiting, Interlocked.Exchange(ref _longest, 0))).TotalMilliseconds;
            Assert(longest < limit, $"the window did not react for {longest:F0} ms");
            return longest;
        }

        public void Dispose()
        {
            _ended = true;
            _thread.Join();
        }
    }

    /// <summary>Sends links to PDM as the extension's list of a page's links does, and presses "Download" for all of them.</summary>
    private static async Task DownloadAllAsync(int links, string address)
    {
        await OpenPopupAsync(); // the extension may be asleep
        var answer = await FromExtensionAsync($"{{ type: 'download', interactive: true, source: 'grabber', items: Array.from({{ length: {links} }}, (_, i) => ({{ url: `{_srv.BaseLocalhost}{address}` }})) }}");
        Assert(answer.Contains("\"ok\":true"), "PDM takes them: " + answer);
        await PressAsync($"{links} links", "Download");
    }

    /// <summary>Reads PDM's list only when it has been written anew: while a long one is being read Windows does not let PDM replace it.</summary>
    private static async Task SavedListAsync(Func<List<DownloadItem>, bool> isRight, string what)
    {
        DateTime read = default;
        Assert(await Until(() =>
        {
            var written = File.GetLastWriteTimeUtc(Store.DownloadsPath);
            if (written == read) return false;
            read = written;
            return isRight(Store.LoadDownloads());
        }, 40), what);
    }

    private static async Task TestAppManyLinks()
    {
        const int records = 10_000, links = 500, size = 40_000;
        await StopAppAsync();
        Store.SaveDownloads(OldRecords(records));
        var clock = Stopwatch.StartNew();
        var main = await ShowMainAsync();
        await AnswersAsync();
        Note($"started with {records:N0} records in {clock.Elapsed.TotalSeconds:F1} s");
        var folder = Path.Combine(_work, "app", "saved by PDM", "Programs");
        using var watch = new WindowWatch(main);
        _srv.ResetCounters();
        clock.Restart();
        await DownloadAllAsync(links, $"/file/${{{size} + i}}/part${{i}}.bin");
        Note($"{links} links handed over and \"Download\" pressed after {clock.Elapsed.TotalSeconds:F1} s; the window reacted within {watch.Longest():F0} ms");
        clock.Restart();
        var busy = ThreadTime(main);
        string[] Files() => Directory.Exists(folder) ? Directory.GetFiles(folder, "part*.bin") : [];
        var all = await Until(() => Files().Length == links, 120);
        busy = ThreadTime(main) - busy;
        Note($"{Files().Length} of the {links} files were there {clock.Elapsed.TotalSeconds:F1} s later, at most {_srv.MaxConcurrent} at the same time; " +
             $"the window reacted within {watch.Longest():F0} ms, its thread worked for {busy.TotalSeconds:F1} s");
        Note(Steps("part"));
        Assert(all, "not all there");
        // (Three; the server may still be busy with the end of one when PDM begins the next.)
        Assert(_srv.MaxConcurrent <= 5, $"at the same time on the server: {_srv.MaxConcurrent}");
        for (var i = 0; i < links; i += 50) Eq(TestServer.ExpectedSha(size + i), Sha(Path.Combine(folder, $"part{i}.bin")), "sha256");
        await SavedListAsync(list => list.Count(i => i.Status == DownloadStatus.Completed) == records + links, "all of them are in the list");
        Eq(0, Directory.GetFiles(folder, "*.pdmdl").Length, "partial files");
        await PressAsync(MainTitle, "Clear Completed", stays: true);
        await SavedListAsync(list => list.Count == 0, "the list is empty");
        Note($"\"Clear Completed\" for {records + links:N0}: the window reacted within {watch.Longest():F0} ms");
    }

    private static async Task TestAppFullSpeed()
    {
        await StopAppAsync(); // what the tests before have left in its memory does not count
        var (reacted, memory) = await FullSpeedAsync();
        Assert(memory[2] < memory[0] + 60, "memory grows");
        Assert(reacted < 2000, "the window stands still");
    }

    /// <summary>What PDM has noted since then about its load and about what kept it waiting.</summary>
    private static void NoteLoad(int since)
    {
        foreach (var line in LogText()[since..].Split('\n').Where(l => Regex.IsMatch(l, "Load:|stood still|taskbar took|Busy disk|Ending took"))) Note("log:" + line.TrimEnd()[23..]);
    }

    /// <summary>How long the window needed to react at most (ms), and the most memory in the first, second and last third (MB).</summary>
    private static async Task<(double Reacted, double[] Memory)> FullSpeedAsync()
    {
        const long size = 1_000_000_000;
        const int files = 8;
        if (new DriveInfo(Path.GetPathRoot(_work)!).AvailableFreeSpace < 1.5 * files * size) throw new SkippedException("not enough free space");
        var main = await ShowMainAsync();
        await AnswersAsync();
        using var pdm = AppProcesses().Single();
        var folder = Path.Combine(_work, "app", "saved by PDM", "Programs");
        var logged = LogText().Length;
        await DownloadAllAsync(files, $"/file/{size}/big${{i}}.bin");
        using var watch = new WindowWatch(main);
        var clock = Stopwatch.StartNew();
        var cpu = pdm.TotalProcessorTime;
        List<(double Memory, int Handles)> seen = [];
        List<DownloadItem> done = [];
        double seconds = 0;
        while (done.Count < files && clock.Elapsed.TotalSeconds < 200)
        {
            await Task.Delay(250);
            if (Directory.GetFiles(folder, "big*.bin").Length < files) seconds = clock.Elapsed.TotalSeconds;
            pdm.Refresh();
            seen.Add((pdm.PrivateMemorySize64 / 1048576.0, pdm.HandleCount));
            done = SavedList().Where(i => i.Url.Contains("/big") && i.Status is DownloadStatus.Completed or DownloadStatus.Error).ToList();
        }
        var (saved, longest) = (clock.Elapsed.TotalSeconds - seconds, watch.Longest(double.PositiveInfinity));
        pdm.Refresh();
        cpu = pdm.TotalProcessorTime - cpu;
        double Most(int third) => seen.Skip(seen.Count / 3 * third).Take(seen.Count / 3).Max(s => s.Memory);
        Note($"{files} files of 1 GB in {seconds:F0} s ({files * size / 1e6 / seconds:F0} MB/s), in the list on the disk {saved:F1} s later: {cpu.TotalSeconds / seconds / Environment.ProcessorCount:P0} of the PC's CPU time, " +
             $"PDM's own memory at most {Most(0):F0} MB in the first third, {Most(1):F0} and {Most(2):F0} MB in the others; {seen[0].Handles} to {seen.Max(s => s.Handles)} handles, " +
             $"{seen[^1].Handles} at the end; the window reacted within {longest:F0} ms");
        Note(Steps("big"));
        NoteLoad(logged);
        Eq("8 done", $"{done.Count(i => i.Status == DownloadStatus.Completed)} done{string.Concat(done.Where(i => i.Error != null).Select(i => $", {i.FileName}: {i.Error}"))}", "in the list");
        foreach (var i in new[] { 0, files - 1 }) Eq(TestServer.ExpectedSha(size), Sha(Path.Combine(folder, $"big{i}.bin")), "sha256");
        foreach (var file in Directory.GetFiles(folder, "big*.bin")) File.Delete(file);
        await PressAsync(MainTitle, "Clear Completed", stays: true);
        return (longest, [Most(0), Most(1), Most(2)]);
    }

    private static async Task TestAppFrozenTaskbar() => Assert(await FrozenTaskbarAsync() < 1000, "the window waits for the taskbar");

    /// <summary>How long the window needed to react at most (ms) while a download ran and the taskbar did not answer.</summary>
    private static async Task<double> FrozenTaskbarAsync()
    {
        const int size = 8_000_000; // takes 25 seconds
        var main = await ShowMainAsync();
        await AnswersAsync();
        var url = $"{_srv.BaseLocalhost}/file/{size}/frozen.zip?mode=crawl";
        _srv.ResetCounters();
        StartApp(url);
        await PressAsync("New Download", "Download", "MB");
        Assert(await Until(() => _srv.BytesServed > 1_000_000, 20), "the download runs");
        var logged = LogText().Length;
        var sent = _srv.BytesServed;
        var reacted = await ReactionWithoutTaskbarAsync(main);
        Note($"the window reacted within {reacted:F0} ms, {(_srv.BytesServed - sent) / 1000:N0} KB arrived meanwhile");
        var item = await DownloadedAsync(url);
        Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
        await PressAsync(DoneWindow, "Close");
        NoteLoad(logged);
        return reacted;
    }

    /// <summary>
    /// The taskbar does not answer for eight seconds, as on a PC that is very busy (its program is stopped meanwhile). Everything
    /// that changes PDM's icon near the clock is a question to it. Returns how long the window needed to react at most (ms).
    /// </summary>
    private static async Task<double> ReactionWithoutTaskbarAsync(IntPtr window)
    {
        var taskbar = FindWindowW("Shell_TrayWnd", null);
        if (taskbar == default || GetWindowThreadProcessId(taskbar, out var id) == 0) throw new SkippedException("this Windows shows no taskbar");
        using var program = Process.GetProcessById(id);
        using var watch = new WindowWatch(window);
        NtSuspendProcess(program.Handle);
        try { await Task.Delay(8000); }
        finally { NtResumeProcess(program.Handle); }
        return watch.Longest(double.PositiveInfinity);
    }

    private static async Task TestAppIdle()
    {
        using var pdm = AppProcesses().Single();
        await Task.Delay(3000);
        var cpu = pdm.TotalProcessorTime;
        await Task.Delay(10_000);
        pdm.Refresh();
        cpu = pdm.TotalProcessorTime - cpu;
        Note($"in 10 s: {cpu.TotalMilliseconds:F0} ms of CPU time; memory: {pdm.WorkingSet64 / 1048576.0:F0} MB, of it {pdm.PrivateMemorySize64 / 1048576.0:F0} MB PDM's own");
        Assert(cpu < TimeSpan.FromSeconds(0.5), "CPU time: " + cpu);
    }

    private static async Task TestAppTray()
    {
        const int size = 8_000_000;
        var usual = Store.LoadSettings();
        var hides = Store.LoadSettings();
        (hides.MinimizeToTray, hides.ShowCompleteDialog) = (true, false);
        await StopAppAsync();
        Store.SaveSettings(hides);
        var main = await ShowMainAsync();
        await AnswersAsync();
        using var pdm = AppProcesses().Single();
        var logged = LogText().Length;
        async Task HideAsync(string after)
        {
            Assert(await Until(() => IsWindowVisible(main), 20), "there after " + after);
            PostMessageW(main, 0x10 /* WM_CLOSE */, 0, 0);
            Assert(await Until(() => !IsWindowVisible(main), 10), "closing the window hides it");
        }

        await HideAsync("the start");
        TellIcon(pdm.Id, 0x201 /* WM_LBUTTONDOWN */, 0x202 /* WM_LBUTTONUP */);
        await HideAsync("a click on the icon");
        await ChooseNearClockAsync(pdm.Id, "Open PDM");
        await HideAsync("'Open PDM'");
        await ChooseNearClockAsync(pdm.Id, "Add link…");
        await PressAsync("New Download", "Cancel");

        // A speed limit, then a download that takes 16 seconds with it.
        Note("menu: " + await ChooseNearClockAsync(pdm.Id, "Speed Limit", "512 KB/s"));
        Assert(await Until(() => Store.LoadSettings().SpeedLimitKBps == 512, 10), "the limit is saved");
        var url = $"{_srv.BaseLocalhost}/file/{size}/clock.zip";
        StartApp(url);
        await PressAsync("New Download", "Download", "MB");
        await ChooseNearClockAsync(pdm.Id, "Exit");
        await AnswerAsync("PDM", "No", "1 downloads are running");
        var seen = await ChooseNearClockAsync(pdm.Id, "Speed Limit", "No speed limit");
        Assert(seen.Contains("[x] 512 KB/s") && !seen.Contains("[x] No"), "the limit is ticked: " + seen);
        Assert(await Until(() => Store.LoadSettings().SpeedLimitKBps == 0, 10), "no limit any more");
        Eq(TestServer.ExpectedSha(size), Sha((await DownloadedAsync(url)).FullPath), "sha256");
        await ChooseNearClockAsync(pdm.Id, "Exit");
        Assert(await Until(() => AppProcesses().Length == 0, 20), "'Exit' ends PDM");
        Assert(!LogText()[logged..].Contains("[ERROR]"), "problems: " + LogText()[logged..]);

        Store.SaveSettings(usual);
        StartApp("--tray");
        await AnswersAsync();
    }

    private static async Task TestAppStartedByBrowser()
    {
        await StopAppAsync();
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        await ClickAsync(page, "/file/4000000/wakes.zip");
        await PressAsync(AskWindow, "Download");
        var item = await DownloadedAsync($"{_srv.BaseLocalhost}/file/4000000/wakes.zip");
        Eq(TestServer.ExpectedSha(4_000_000), Sha(item.FullPath), "sha256");
        await NothingKeptAsync();
        await PressAsync(DoneWindow, "Close");
    }

    private static async Task TestAppEndedWhileAsking()
    {
        const int size = 6_000_000;
        var usual = Store.LoadSettings();
        var slow = Store.LoadSettings();
        slow.SpeedLimitKBps = 300; // takes 20 seconds
        await StopAppAsync();
        Store.SaveSettings(slow);

        async Task<(IntPtr Main, string Url)> BeginAsync(string name)
        {
            var main = await ShowMainAsync();
            await AnswersAsync();
            var url = $"{_srv.BaseLocalhost}/file/{size}/{name}";
            _srv.ResetCounters();
            StartApp(url);
            await PressAsync("New Download", "Download", "MB");
            Assert(await Until(() => _srv.BytesServed > 1_000_000, 20), "the download runs");
            await Task.Delay(5000);
            return (main, url);
        }
        static bool Asking() => FindWindowExW(default, default, "#32770", "PDM") != default;
        var logged = LogText().Length;
        async Task EndedAsync(Stopwatch since, string by)
        {
            Assert(await Until(() => AppProcesses().Length == 0, 20), $"ended by {by}");
            Note($"ended by {by} after {since.Elapsed.TotalSeconds:F1} s");
            NoteLoad(logged);
            var log = LogText()[logged..];
            Assert(!log.Contains("[ERROR]") && !log.Contains("Still running"), "problems at the end: " + log);
        }
        async Task GoesOnAsync(string url)
        {
            var sent = _srv.BytesServed;
            StartApp("--tray");
            var item = await DownloadedAsync(url);
            Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
            // Nothing was saved yet when PDM had to end, and the disk did not take it in the 3 seconds there are: only then.
            if (LogText()[logged..].Contains("Busy disk: not waiting")) Note($"the disk was too busy for the progress: {_srv.BytesServed - sent:N0} bytes loaded");
            else Assert(_srv.BytesServed - sent < size - 1_000_000, $"it began again: {_srv.BytesServed - sent:N0} bytes");
        }

        // The question itself: "No" and nothing happens; while it is open, setup or an update wants PDM to end.
        var (window, address) = await BeginAsync("asks.zip");
        PostMessageW(window, 0x10 /* WM_CLOSE */, 0, 0);
        await AnswerAsync("PDM", "No", "1 downloads are running");
        PostMessageW(window, 0x10, 0, 0);
        Assert(await Until(Asking, 10), "PDM asks again");
        var clock = Stopwatch.StartNew();
        StartApp("--exit");
        await EndedAsync(clock, "setup");
        await GoesOnAsync(address);

        // The user signs out or shuts the PC down: PDM does not get in the way with its question.
        address = (await BeginAsync("signs%20out.zip")).Url;
        using (var pdm = AppProcesses().Single())
        {
            clock.Restart();
            foreach (var each in WindowsOf(pdm.Id)) SendMessageTimeoutW(each, 0x11 /* WM_QUERYENDSESSION */, 0, unchecked((nint)0x80000000) /* sign out */, 2, 5000, out _);
            foreach (var each in WindowsOf(pdm.Id)) SendMessageTimeoutW(each, 0x16 /* WM_ENDSESSION */, 1, unchecked((nint)0x80000000), 2, 5000, out _);
        }
        Assert(!Asking(), "PDM asks");
        await EndedAsync(clock, "Windows");
        await GoesOnAsync(address);

        await StopAppAsync();
        Store.SaveSettings(usual);
        StartApp("--tray");
        await AnswersAsync();
    }

    private static async Task TestAppClosedByUser()
    {
        var main = await ShowMainAsync();
        PostMessageW(main, 0x10 /* WM_CLOSE */, 0, 0);
        Assert(await Until(() => AppProcesses().Length == 0, 20), "closed");
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        await ClickAsync(page, "/file/3000000/own.zip");
        await KeptAsync("own.zip", 3_000_000);
        await Task.Delay(1000);
        Eq(0, AppProcesses().Length, "PDM stays closed");
    }

    // ---------------- updates ----------------

    private static string VersionOf(string exe) => FileVersionInfo.GetVersionInfo(exe).FileVersion ?? "";
    private static string ExtensionManifest => Path.Combine(AppPaths.DataRoot, "extension", "manifest.json");
    private static string VersionIn(string manifest) => JsonDocument.Parse(manifest).RootElement.GetProperty("version").GetString()!;

    /// <summary>The PDM that ran has ended, another one runs in the tray and has cleaned up.</summary>
    private static async Task ChangedAsync(Process before, double seconds)
    {
        Assert(await Until(() => before.HasExited, seconds), "the old PDM has ended");
        await AnswersAsync();
        Assert(await Until(() => AppProcesses().Length == 1 && !File.Exists(InstalledExe + ".old"), 20), "one PDM, without leftovers");
        Eq(IntPtr.Zero, FindWindowW(null, MainTitle), "no window");
        Assert(NativeHostRegistration.IsRegistered(), "registered with the browsers");
        Assert(await Until(() =>
        {
            try { return VersionOf(InstalledExe) == VersionIn(File.ReadAllText(ExtensionManifest)) + ".0"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; } // just being replaced
        }, 20), "the extension's files are of this version");
    }

    /// <summary>PDM's answer to the next click tells the extension that there are newer files; it loads them by itself.</summary>
    private static async Task ExtensionReloadsAsync()
    {
        await ClickAsync(await OpenSiteAsync(), "/file/3000000/tells.zip?mode=cookie");
        await PressAsync(AskWindow, "Cancel");
        await ExtensionSaysAsync(VersionIn(await File.ReadAllTextAsync(ExtensionManifest)), "chrome.runtime.getManifest().version");
    }

    private static async Task<string> OpenSiteAsync()
    {
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        await _browser.RunAsync(page, "document.cookie = 'session=abc; path=/'");
        return page;
    }

    private static async Task TestAppTakesOver(string published, Func<Task> startBrowser)
    {
        await SetUpAsync(published);
        Note("from " + VersionOf(InstalledExe));
        // Test builds have a low version number; the extension of the release must take this one for the newer one. With its own
        // number changed it finds the release's PDM newer, too, and loads its files again at once. A click then would be lost.
        var manifest = await File.ReadAllTextAsync(ExtensionManifest);
        await File.WriteAllTextAsync(ExtensionManifest, Regex.Replace(manifest, "(\"version\": *)\"[^\"]*\"", "$1\"0.0.1\""));
        await startBrowser();
        await ExtensionSaysAsync("1", "globalThis.first = 1");
        await OpenPopupAsync();
        await ExtensionSaysAsync(VersionIn(manifest) + " undefined 0.0.1", "chrome.storage.local.get('reloadTried').then((s) => [s.reloadTried, typeof first, chrome.runtime.getManifest().version].join(' '))");
        const int size = 10_000_000; // takes 15 seconds
        var path = $"/file/{size}/across.zip?mode=cookie,crawl";
        var page = await OpenSiteAsync();
        _srv.ResetCounters();
        await ClickAsync(page, path);
        await PressAsync(AskWindow, "Download");
        Assert(await Until(() => _srv.BytesServed > 2_000_000, 40), "the download runs");

        // What the updater of the release does with the file it has downloaded and checked.
        using var before = AppProcesses().Single();
        File.Move(InstalledExe, InstalledExe + ".old");
        File.Copy(_setupExe, InstalledExe);
        StartApp("--wait-pid", before.Id.ToString(), "--updated", "--tray");
        StartApp("--exit");
        Assert(await Until(() => before.HasExited, 30), "the old PDM has ended");
        var sent = _srv.BytesServed;
        await ChangedAsync(before, 30);
        Eq(VersionOf(_setupExe), VersionOf(InstalledExe), "version");

        var item = await DownloadedAsync(_srv.BaseLocalhost + path);
        Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
        sent = _srv.BytesServed - sent;
        Note($"the new PDM fetched the last {sent / 1000:N0} KB of the file's {size / 1000:N0}");
        Assert(sent is > 1_000_000 and < size - 1_000_000, "changed in the middle, goes on where it was");
        await ExtensionReloadsAsync();
        Assert(File.Exists(Path.Combine(AppPaths.DataRoot, "extension", "relay.js")), "the extension's new files");
        await FetchedThroughBrowserAsync();
    }

    private static async Task TestAppUpdate(string published, Func<Task> startBrowser)
    {
        if (VersionOf(InstalledExe) != VersionOf(_setupExe) || AppProcesses().Length == 0) await SetUpAsync(); // the test before has failed
        await startBrowser();
        using var before = AppProcesses().Single();
        StartApp(); // shows its window
        await PressAsync(MainTitle, "Settings", stays: true);
        await PressAsync("Settings", "Check now", tab: "Updates", stays: true);
        Assert(await Until(() => Logged("Update "), 30), "GitHub answers");
        if (Logged("GitHub rate limit")) throw new SkippedException("GitHub answers no more questions from this build server's address for now");
        await AnswerAsync("PDM", "No", "Restart and update now?", seconds: 90);
        await PressAsync("Settings", "Cancel");
        var sw = Stopwatch.StartNew();
        PostMessageW(FindWindowW(null, MainTitle), 0x10 /* WM_CLOSE */, 0, 0); // into the tray
        await ChangedAsync(before, 90);
        Note($"{sw.Elapsed.TotalSeconds:F0} s after its last window was closed: {VersionOf(InstalledExe)}");
        Eq(Sha(published), Sha(InstalledExe), "PDM.exe");
        await ExtensionReloadsAsync();
    }

    /// <summary>What PDM has written down.</summary>
    private static string LogText() => string.Concat(Directory.GetFiles(AppPaths.LogDir, "*.log").Order().Select(file =>
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd();
    }));

    private static bool Logged(string text) => LogText().Contains(text);

    /// <summary>Where the time went, from PDM's log: the usual (median) and the longest time of each step for the files whose name begins like this.</summary>
    private static string Steps(string name)
    {
        var lines = Regex.Matches(LogText(), $@"Completed {name}\S* in ([\d.]+) s: answer after ([\d.]+) s, loading ([\d.]+) s, renaming and virus scan ([\d.]+) s");
        if (lines.Count == 0) return "(no times in the log)";
        string Step(int group)
        {
            var times = lines.Select(l => double.Parse(l.Groups[group].Value, System.Globalization.CultureInfo.InvariantCulture)).Order().ToList();
            return $"{times[times.Count / 2]:F2} s (at most {times[^1]:F2} s)";
        }
        return $"a file took {Step(1)}: answer after {Step(2)}, loading {Step(3)}, renaming and virus scan {Step(4)}";
    }

    /// <summary>How long the thread that shows this window has worked so far.</summary>
    private static TimeSpan ThreadTime(IntPtr window)
    {
        var id = GetWindowThreadProcessId(window, out var process);
        using var pdm = Process.GetProcessById(process);
        return pdm.Threads.Cast<ProcessThread>().First(t => t.Id == id).TotalProcessorTime;
    }

    /// <summary>All windows of a program that stand on their own, also hidden ones.</summary>
    private static List<IntPtr> WindowsOf(int process)
    {
        List<IntPtr> found = [];
        EnumWindows((window, _) =>
        {
            if (GetWindowThreadProcessId(window, out var its) != 0 && its == process) found.Add(window);
            return true;
        }, 0);
        return found;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr FindWindowW(string? className, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? className, string? title);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(IntPtr window, [Out] char[] name, int length);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetDlgCtrlID(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostMessageW(IntPtr window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint SendMessageTimeoutW(IntPtr window, uint message, nint wParam, [Out] char[] lParam, uint flags, uint timeout, out nint result);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageTimeoutW(IntPtr window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowThreadProcessId(IntPtr window, out int process);

    private delegate bool WindowSeen(IntPtr window, nint state);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnumWindows(WindowSeen seen, nint state);

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr process);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr process);
}
