using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using PDM.Core;
using WF = System.Windows.Forms;

namespace PDM;

/// <summary>
/// Notification-area icon (WinForms NotifyIcon) with menu and balloons. The icon has a thread of its own: every change is a call
/// into the taskbar, for which Windows waits some seconds when that is busy, and the window must not stand still meanwhile.
/// The members are for the window's thread.
/// </summary>
internal sealed class Tray : IDisposable
{
    private readonly PdmApp _app;
    private readonly List<(string Title, string Text, WF.ToolTipIcon Kind, Action? OnClick)> _news = [];
    private readonly DispatcherTimer _newsTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private bool _isActive;
    private string _text = "PDM";
    private DateTime _changed;
    private volatile bool _changing;

    private readonly Thread _thread;
    private readonly Dispatcher _taskbar;

    // Only for that thread.
    private readonly System.Drawing.Icon _idle = LoadIcon("pdm.ico"), _active = LoadIcon("pdm-active.ico");
    private WF.NotifyIcon _icon = null!;
    private Action? _balloonAction;

    public Tray(PdmApp app)
    {
        _app = app;
        _newsTimer.Tick += (_, _) => TellNews();
        var ready = new TaskCompletionSource<Dispatcher>();
        _thread = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) =>
            {
                Log.Error("Tray icon", e.Exception);
                e.Handled = true;
            };
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Tray icon" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _taskbar = ready.Task.GetAwaiter().GetResult();
        _taskbar.BeginInvoke(Create);
    }

    private void Create()
    {
        _icon = new WF.NotifyIcon { Icon = _idle, Text = "PDM", Visible = true };

        var menu = new WF.ContextMenuStrip();
        menu.Items.Add(Loc.T("TrayOpen"), null, InWindow(_app.ShowMain));
        menu.Items.Add(Loc.T("TrayAdd"), null, InWindow(() => new AddDownloadWindow(_app, new Core.Engine.AddRequest()).ShowAndActivate()));
        menu.Items.Add(Loc.T("TrayPauseAll"), null, InWindow(() => _app.Manager.PauseAll()));
        var speed = new WF.ToolStripMenuItem(Loc.T("SpeedLimitToggle"));
        speed.DropDownOpening += (_, _) =>
        {
            // Rebuilt every time it opens, so the current limit is the ticked one.
            speed.DropDownItems.Clear();
            foreach (var (text, isChecked, run) in _app.SpeedLimitChoices(null))
            {
                var item = new WF.ToolStripMenuItem(text) { Checked = isChecked };
                item.Click += InWindow(run);
                speed.DropDownItems.Add(item);
            }
        };
        speed.DropDownItems.Add(string.Empty); // gives the item an arrow; replaced when it opens
        menu.Items.Add(speed);
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add(Loc.T("TrayExit"), null, InWindow(() => _ = _app.ExitAsync(ask: true)));
        _icon.ContextMenuStrip = menu;

        _icon.MouseClick += (_, e) => { if (e.Button == WF.MouseButtons.Left) _app.Dispatcher.BeginInvoke(_app.ShowMain); };
        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_balloonAction is { } action) _app.Dispatcher.BeginInvoke(action);
            _balloonAction = null;
        };
        _icon.BalloonTipClosed += (_, _) => _balloonAction = null;
    }

    private EventHandler InWindow(Action run) => (_, _) => _app.Dispatcher.BeginInvoke(run);

    private static System.Drawing.Icon LoadIcon(string name)
    {
        var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/" + name));
        using var s = info.Stream;
        return new System.Drawing.Icon(s, WF.SystemInformation.SmallIconSize);
    }

    /// <summary>Changes the icon, without waiting for it.</summary>
    private void Tell(Action change) => _taskbar.BeginInvoke(() =>
    {
        var began = Stopwatch.GetTimestamp();
        change();
        var took = Stopwatch.GetElapsedTime(began).TotalSeconds;
        if (took > 0.5) Log.Info($"The taskbar took {took:0.0} s to answer");
    });

    public void Balloon(string title, string text, WF.ToolTipIcon kind, Action? onClick = null) => Tell(() =>
    {
        _balloonAction = onClick;
        _icon.ShowBalloonTip(5000, title, text.Length > 250 ? text[..250] : text, kind);
    });

    /// <summary>
    /// A balloon for something that has ended, in its first line which one: at once, or together with all that ends within the next
    /// seconds. Hundreds of them, for a page full of small files, would keep the PC and the user busy.
    /// </summary>
    public void News(string title, string text, WF.ToolTipIcon kind, Action? onClick = null)
    {
        _news.Add((title, text, kind, onClick));
        if (!_newsTimer.IsEnabled) TellNews();
    }

    private void TellNews()
    {
        _newsTimer.Stop();
        if (_news.Count == 0) return;
        foreach (var same in _news.GroupBy(n => (n.Title, n.Kind)))
        {
            var count = same.Count();
            if (count == 1) Balloon(same.Key.Title, same.First().Text, same.Key.Kind, same.First().OnClick);
            else Balloon($"{same.Key.Title} ({count})", string.Join("\n", same.Take(4).Select(n => n.Text.Split('\n')[0])), same.Key.Kind, _app.ShowMain);
        }
        _news.Clear();
        _newsTimer.Start();
    }

    /// <summary>Called by the main window's timer.</summary>
    public void Update(int active, string speed)
    {
        // Work for the taskbar, too: at most every 3 s, and not before it has taken the last change.
        var isActive = active > 0;
        var now = DateTime.UtcNow;
        if (_changing || isActive == _isActive && now - _changed < TimeSpan.FromSeconds(3)) return;
        var text = isActive ? $"PDM — {active} · {speed}" : "PDM";
        if (text.Length > 63) text = text[..63];
        if (isActive == _isActive && text == _text) return;
        (_isActive, _text, _changed, _changing) = (isActive, text, now, true);
        Tell(() =>
        {
            try
            {
                _icon.Icon = isActive ? _active : _idle;
                _icon.Text = text;
            }
            finally { _changing = false; }
        });
    }

    public void Dispose()
    {
        _newsTimer.Stop();
        _taskbar.BeginInvoke(() =>
        {
            _icon.Visible = false; // it would stay on the taskbar until the mouse passes over it
            _icon.Dispose();
            _taskbar.BeginInvokeShutdown(DispatcherPriority.Normal);
        });
        _thread.Join(TimeSpan.FromSeconds(2)); // no longer for a taskbar that does not answer
    }
}
