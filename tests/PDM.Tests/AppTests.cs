using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using PDM.Core;
using PDM.Core.Engine;
using PDM.Core.Ipc;
using PDM.Core.Models;
using PDM.Core.Relay;

namespace PDM.Tests;

/// <summary>
/// The finished program with a real browser ("--browser=path of the browser --app=path of PDM-Setup.exe"), from setting it up
/// to removing it; PDM's windows are operated from outside, like a user does. PDM uses its normal folders, so this only
/// starts where it has never been used: on a build server.
/// </summary>
internal static partial class Program
{
    private const string MainTitle = "PDM — Download Manager", AskWindow = "Download Info", DoneWindow = "Download complete", SetupTitle = "PDM Setup";
    private const string ShortcutBox = "Create a desktop shortcut", StartupBox = "Start with Windows (in tray)";
    private static string _setupExe = "";
    private static string InstalledExe => Path.Combine(AppPaths.InstallDir, "PDM.exe");

    private static async Task RunAppTestsAsync(string browserExe, string setupExe)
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
        try
        {
            await RunAsync("PDM-Setup.exe: sets PDM up for this user and starts it; extension and helper are in place", TestAppSetup);
            await RunAsync("PDM.exe with an address: opens the window in the PDM that is running", TestAppAddress);
            await RunAsync("PDM.exe: starts in the tray", TestAppStart);
            (var profile, _keptFolder) = NewProfile(folder);
            using var browser = _browser = await RealBrowser.StartAsync(browserExe, profile, Path.Combine(AppPaths.DataRoot, "extension"), _srv.Base);
            await RunAsync("PDM.exe: click in the browser → PDM's window → Download → fetched through the browser, a site only it reaches", TestAppHandOver);
            await RunAsync("PDM.exe: a site PDM reaches → its own connection", TestAppOwnConnection);
            await RunAsync("PDM.exe: link cancelled twice → the browser downloads it itself the third time", TestAppCancelledTwice);
            await RunAsync("PDM.exe: idle in the tray", TestAppIdle);
            await RunAsync("PDM.exe: not running → a click in the browser starts it", TestAppStartedByBrowser);
            await RunAsync("PDM.exe: closed by the user → stays closed, the browser downloads the file itself", TestAppClosedByUser);
            await RunAsync("PDM-Setup.exe again, while PDM runs: offers what is set now, replaces PDM", TestAppSetupAgain);
            await RunAsync("Uninstall, settings kept: nothing else stays, also when the last message is open for a while; the browser goes on without PDM", () => TestAppUninstall(everything: false));
            await RunAsync("Set up once more: settings are back, the browser's extension works again", TestAppSetupOnceMore);
            await RunAsync("Uninstall with settings: nothing stays", () => TestAppUninstall(everything: true));
        }
        finally
        {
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
    /// Waits for a window of PDM (until <paramref name="text"/> can be read in it), ticks the box <paramref name="tick"/>, presses
    /// one of its buttons and waits until the window is closed, or not when it <paramref name="stays"/>. Returns what could be
    /// read in it before. Uses Windows' interface for screen readers.
    /// </summary>
    private static async Task<string> PressAsync(string window, string button, string text = "", string tick = "", bool stays = false)
    {
        const string script = """
            $ProgressPreference = 'SilentlyContinue'
            [Console]::OutputEncoding = [Text.Encoding]::UTF8
            Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
            $element = [Windows.Automation.AutomationElement]
            $type = [Windows.Automation.ControlType]
            function Where-It($property, $value) { [Windows.Automation.PropertyCondition]::new($property, $value) }
            function Find-Window($condition) { $element::RootElement.FindFirst([Windows.Automation.TreeScope]::Children, $condition) }
            function Find-All($in, $what) {
              $in.FindAll([Windows.Automation.TreeScope]::Descendants, (Where-It ($element::ControlTypeProperty) $what)) | Where-Object { -not $_.Current.IsOffscreen }
            }
            function Get-Mark($box) { if ($box.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'On') { '[x]' } else { '[ ]' } }
            $seen = '(window did not appear)'
            $end = (Get-Date).AddSeconds(40)
            while ((Get-Date) -lt $end) {
              Start-Sleep -Milliseconds 100
              try {
                $w = Find-Window (Where-It ($element::NameProperty) $env:PDM_WINDOW)
                if (-not $w) { continue }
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
                while (-not $env:PDM_STAYS -and (Find-Window (Where-It ($element::NativeWindowHandleProperty) $handle))) { Start-Sleep -Milliseconds 100 }
                [Console]::Out.Write($seen)
                exit 0
              } catch { $problem = $_ }
            }
            $open = @($element::RootElement.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }) -join ' | '
            [Console]::Out.Write("$seen $problem; open windows: $open")
            exit 1
            """;
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            Environment = { ["PDM_WINDOW"] = window, ["PDM_BUTTON"] = button, ["PDM_TEXT"] = text, ["PDM_TICK"] = tick, ["PDM_STAYS"] = stays ? "1" : "" },
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var (output, errors) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(70));
        Assert(p.ExitCode == 0, $"'{button}' in '{window}'{(text.Length > 0 ? $" with '{text}'" : "")}; seen: {await output} {await errors}");
        return await output;
    }

    /// <summary>The download as PDM keeps it in its list, when it is done.</summary>
    private static async Task<DownloadItem> DownloadedAsync(string url)
    {
        DownloadItem? item = null;
        await Until(() =>
        {
            try
            {
                using var file = new FileStream(Store.DownloadsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                item = JsonSerializer.Deserialize(file, PdmJson.Default.ListDownloadItem)!.FirstOrDefault(i => i.Url == url);
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
            return item is { Status: DownloadStatus.Completed or DownloadStatus.Error };
        }, 60);
        Assert(item is { Status: DownloadStatus.Completed }, $"completed: {item?.Status} {item?.Error}");
        return item!;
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
    private static async Task<string> SetUpAsync(string tick = "")
    {
        using (Process.Start(new ProcessStartInfo(_setupExe) { UseShellExecute = false })) { }
        var offered = await PressAsync(SetupTitle, "Install", tick: tick, stays: true);
        await PressAsync(SetupTitle, "Launch PDM", "Setup complete.");
        await AnswersAsync();
        Assert(await Until(() => FindWindowW(null, MainTitle) != default, 20), "main window");
        Eq(1, AppProcesses().Length, "PDM runs once");
        Eq(Sha(_setupExe), Sha(InstalledExe), "PDM.exe");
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
        Assert(Store.LoadDownloads().Any(d => d.FileName == "by click.zip"), "list");
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        await ClickAsync(page, "/file/3000000/again.zip");
        await PressAsync(AskWindow, "Cancel");
        Eq("", KeptByBrowser(), "the browser's own copy");
    }

    /// <summary>Removes PDM while it runs.</summary>
    private static async Task TestAppUninstall(bool everything)
    {
        StartApp("--uninstall");
        await PressAsync(SetupTitle, "Yes", "Uninstall PDM?");
        await PressAsync(SetupTitle, everything ? "Yes" : "No", "Also delete settings");
        Assert(await Until(() => UninstallCommand == null, 30), "still in the list of installed apps");
        await Task.Delay(5000); // the user reads the last message
        await PressAsync(SetupTitle, "OK", "PDM was removed");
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
        var url = $"{_srv.BaseLocalhost}/file/1000000/typed.zip";
        StartApp(url);
        await PressAsync("New Download", "Download", "MB");
        var item = await DownloadedAsync(url);
        Eq(TestServer.ExpectedSha(1_000_000), Sha(item.FullPath), "sha256");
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
        const int size = 20_000_000;
        const string site = "http://blocked.test";
        var answer = await AskHelperAsync();
        Assert(answer.Contains("\"ok\":true"), "the extension asks PDM: " + answer);
        var path = $"/file/{size}/by%20click.zip?mode=cookie";
        var page = await _browser.OpenAsync(site + "/site/index.html");
        await _browser.RunAsync(page, "document.cookie = 'session=abc; path=/'");
        await ClickAsync(page, path);
        Note("PDM's window: " + await PressAsync(AskWindow, "Download", "via "));
        var item = await DownloadedAsync(site + path);
        Assert(item.ViaBrowser, "through the browser");
        Note($"through {RelayHub.NameOf(item.BrowserId) ?? item.BrowserId}");
        Eq(TestServer.ExpectedSha(size), Sha(item.FullPath), "sha256");
        Eq(Path.Combine("saved by PDM", "Compressed", "by click.zip"), Path.GetRelativePath(Path.Combine(_work, "app"), item.FullPath), "saved as");
        Eq("", KeptByBrowser(), "the browser's own copy");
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
        Eq("", KeptByBrowser(), "the browser's own copy");
        await PressAsync(DoneWindow, "Close");
    }

    private static async Task TestAppCancelledTwice()
    {
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        for (var i = 0; i < 2; i++)
        {
            await ClickAsync(page, "/file/3000000/unwanted.zip");
            await PressAsync(AskWindow, "Cancel");
            Eq("", KeptByBrowser(), "the browser's own copy");
        }
        await ClickAsync(page, "/file/3000000/unwanted.zip");
        await KeptAsync("unwanted.zip", 3_000_000);
        Eq(IntPtr.Zero, FindWindowW(null, AskWindow), "PDM's window");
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

    private static async Task TestAppStartedByBrowser()
    {
        await StopAppAsync();
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        await ClickAsync(page, "/file/4000000/wakes.zip");
        await PressAsync(AskWindow, "Download");
        var item = await DownloadedAsync($"{_srv.BaseLocalhost}/file/4000000/wakes.zip");
        Eq(TestServer.ExpectedSha(4_000_000), Sha(item.FullPath), "sha256");
        Eq("", KeptByBrowser(), "the browser's own copy");
        await PressAsync(DoneWindow, "Close");
    }

    private static async Task TestAppClosedByUser()
    {
        StartApp(); // PDM is running: shows its window
        IntPtr main = default;
        Assert(await Until(() => (main = FindWindowW(null, MainTitle)) != default, 20), "main window");
        PostMessageW(main, 0x10 /* WM_CLOSE */, 0, 0);
        Assert(await Until(() => AppProcesses().Length == 0, 20), "closed");
        var page = await _browser.OpenAsync($"{_srv.BaseLocalhost}/site/index.html");
        await ClickAsync(page, "/file/3000000/own.zip");
        await KeptAsync("own.zip", 3_000_000);
        await Task.Delay(1000);
        Eq(0, AppProcesses().Length, "PDM stays closed");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr FindWindowW(string? className, string title);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostMessageW(IntPtr window, uint message, nint wParam, nint lParam);
}
