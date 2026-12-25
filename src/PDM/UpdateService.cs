using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using PDM.Core;
using PDM.Core.Update;

namespace PDM;

/// <summary>
/// Automatic updates from the project's GitHub releases: checks a few minutes after start and every 6 hours,
/// downloads PDM.exe next to the running exe, checks its SHA-256, and swaps it in when that disturbs nothing.
/// A running exe cannot be overwritten but can be renamed, so: PDM.exe → PDM.exe.old, new file → PDM.exe,
/// start the new exe (it waits for this process to exit), exit. The new instance deletes PDM.exe.old.
/// </summary>
internal sealed class UpdateService
{
    private readonly PdmApp _app;
    private readonly DispatcherTimer _checkTimer = new() { Interval = TimeSpan.FromMinutes(3) };
    private readonly DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly DispatcherTimer _toolsTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    /// <summary>While something downloads, updates wait this long before they look again: they are large and would take a part
    /// of the line.</summary>
    private static readonly TimeSpan Later = TimeSpan.FromMinutes(10);
    private const int MaxPostponed = 6 * 6; // six hours; then the update comes anyway
    private int _postponed;
    private bool _toolsBusy;
    private bool _busy;
    /// <summary>The window in which "Check now" was pressed, and where it shows how the check is going.</summary>
    private (Window? Owner, Action<string>? Status)? _asked;
    private (UpdateInfo Info, string Path)? _pending;

    public UpdateService(PdmApp app)
    {
        _app = app;
        _checkTimer.Tick += async (_, _) =>
        {
            var wait = _app.Manager.IsBusy && _postponed < MaxPostponed;
            _postponed = wait ? _postponed + 1 : 0;
            _checkTimer.Interval = wait ? Later : TimeSpan.FromHours(6);
            if (!wait && _app.Settings.AutoUpdate) await CheckAsync(interactive: false);
        };
        _idleTimer.Tick += (_, _) => TryApplyPending();
        _toolsTimer.Tick += async (_, _) =>
        {
            var inUse = _app.Manager.Items.Any(i => i.Kind == PDM.Core.Models.DownloadKind.Video && i.IsActive) || _app.Manager.HasFileWork;
            _toolsTimer.Interval = inUse ? Later : TimeSpan.FromHours(12);
            if (!inUse) await UpdateToolsAsync();
        };
    }

    /// <summary>Keeps yt-dlp current (YouTube changes often).</summary>
    private async Task UpdateToolsAsync()
    {
        var tools = _app.Manager.Tools;
        if (_toolsBusy || !tools.HasYtDlp) return;
        _toolsBusy = true;
        try
        {
            var v = await Task.Run(() => tools.UpdateYtDlpIfOutdatedAsync(CancellationToken.None));
            if (v != null) Log.Info($"yt-dlp updated to {v}");
        }
        catch (Exception ex)
        {
            Log.Warn("yt-dlp update check failed: " + ex.GetType().Name);
        }
        try
        {
            // Installs added later (Deno) arrive here too; then kept current like yt-dlp.
            var d = await Task.Run(() => tools.UpdateDenoIfNeededAsync(CancellationToken.None));
            if (d != null) Log.Info($"Deno {d} installed");
        }
        catch (Exception ex)
        {
            Log.Warn("Deno update check failed: " + ex.GetType().Name);
        }
        finally
        {
            _toolsBusy = false;
        }
    }

    public static string? CurrentExe => Environment.ProcessPath;
    private static string? StagedPath => CurrentExe is { } e ? Path.Combine(Path.GetDirectoryName(e)!, "PDM.update.exe") : null;

    public void Start()
    {
        // Leftovers of the previous update.
        if (CurrentExe is { } exe)
        {
            try { if (File.Exists(exe + ".old")) File.Delete(exe + ".old"); } catch { }
            try { if (StagedPath is { } s && File.Exists(s)) File.Delete(s); } catch { }
        }
        _checkTimer.Start();
        _toolsTimer.Start();
    }

    /// <summary>Looks for a newer release; downloads it; installs when idle (or asks, when interactive).</summary>
    public async Task CheckAsync(bool interactive, Window? owner = null, Action<string>? status = null)
    {
        void Say(string text) => _asked?.Status?.Invoke(text);
        if (interactive)
        {
            _asked = (owner, status); // also when the automatic check is at work: from now on it reports to this window
            Say(Loc.T("UpdChecking"));
        }
        if (_busy) return;
        var exe = CurrentExe;
        if (exe == null || StagedPath is not { } staged) return;
        _busy = true;
        try
        {
            var info = await Task.Run(() => UpdateClient.CheckAsync(AppPaths.Version, CancellationToken.None));
            if (info == null)
            {
                Say(Loc.F("UpdUpToDate", AppPaths.Version));
                return;
            }
            if (_pending?.Info.Version != info.Version || !File.Exists(staged)) // otherwise it only waits for a good moment
            {
                Log.Info($"Update {info.Version} found");
                _pending = null;
                var progress = new Progress<double>(p => Say(Loc.F("UpdDownloading", info.Version, p)));
                await Task.Run(() => UpdateClient.DownloadAsync(info, staged, progress, CancellationToken.None));
                _pending = (info, staged);
            }
            Say(Loc.F("UpdReady", info.Version));
            if (_asked is { } asked)
            {
                if (Ui.Confirm(asked.Owner, Loc.F("UpdAskRestart", info.Version), "PDM")) await ApplyAsync(asked: true);
                else if (_app.Settings.AutoUpdate) _idleTimer.Start(); // not now: when it disturbs nothing
            }
            else
            {
                TryApplyPending();
                if (_pending != null) _idleTimer.Start();
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
        {
            Log.Warn("Update check: GitHub rate limit");
            Say(Loc.T("UpdBusy"));
        }
        catch (Exception ex)
        {
            Log.Error("Update failed", ex);
            Say(Loc.F("UpdFailed", ex.Message));
        }
        finally
        {
            _busy = false;
            _asked = null;
        }
    }

    /// <summary>Installs the staged update when that disturbs nothing.</summary>
    private void TryApplyPending()
    {
        if (_pending == null || !_app.MayRestart) return;
        _idleTimer.Stop();
        _ = ApplyAsync(asked: false);
    }

    private async Task ApplyAsync(bool asked)
    {
        if (_pending is not { } p || CurrentExe is not { } exe) return;
        var old = exe + ".old";
        try
        {
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            try { File.Move(p.Path, exe); }
            catch
            {
                File.Move(old, exe); // put the working version back
                throw;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Installing update failed", ex);
            _app.Tray.Balloon("PDM", Loc.F("UpdFailed", ex.Message), System.Windows.Forms.ToolTipIcon.Warning);
            return;
        }
        _pending = null;
        Log.Info($"Updated to {p.Info.Version}; restarting");
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
            psi.ArgumentList.Add("--wait-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--updated");
            // The window comes back as it was, and by itself never in front of what the user is doing.
            if (!_app.Main.IsVisible) psi.ArgumentList.Add("--tray");
            else if (_app.Main.WindowState == WindowState.Minimized) psi.ArgumentList.Add("--minimized");
            if (!asked) psi.ArgumentList.Add("--background");
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log.Error("Restart after update failed", ex);
        }
        await _app.ExitAsync(ask: false);
    }
}
