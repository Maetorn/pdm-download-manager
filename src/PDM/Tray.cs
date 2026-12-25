using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using WF = System.Windows.Forms;

namespace PDM;

/// <summary>Notification-area icon (WinForms NotifyIcon) with menu and balloons.</summary>
internal sealed class Tray : IDisposable
{
    private readonly PdmApp _app;
    private readonly WF.NotifyIcon _icon;
    private readonly System.Drawing.Icon _idle;
    private readonly System.Drawing.Icon _active;
    private Action? _balloonAction;
    private readonly List<(string Title, string Text, WF.ToolTipIcon Kind, Action? OnClick)> _news = [];
    private readonly DispatcherTimer _newsTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private bool _isActive;
    private string _text = "PDM";
    private DateTime _changed;

    public Tray(PdmApp app)
    {
        _app = app;
        _idle = LoadIcon("pdm.ico");
        _active = LoadIcon("pdm-active.ico");
        _icon = new WF.NotifyIcon { Icon = _idle, Text = "PDM", Visible = true };

        var menu = new WF.ContextMenuStrip();
        menu.Items.Add(Loc.T("TrayOpen"), null, (_, _) => _app.ShowMain());
        menu.Items.Add(Loc.T("TrayAdd"), null, (_, _) => new AddDownloadWindow(_app, new Core.Engine.AddRequest()).ShowAndActivate());
        menu.Items.Add(Loc.T("TrayPauseAll"), null, (_, _) => _app.Manager.PauseAll());
        var speed = new WF.ToolStripMenuItem(Loc.T("SpeedLimitToggle"));
        speed.DropDownOpening += (_, _) =>
        {
            // Rebuilt every time it opens, so the current limit is the ticked one.
            speed.DropDownItems.Clear();
            foreach (var (text, isChecked, run) in _app.SpeedLimitChoices(null))
            {
                var action = run;
                var item = new WF.ToolStripMenuItem(text) { Checked = isChecked };
                item.Click += (_, _) => action();
                speed.DropDownItems.Add(item);
            }
        };
        speed.DropDownItems.Add(string.Empty); // gives the item an arrow; replaced when it opens
        menu.Items.Add(speed);
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add(Loc.T("TrayExit"), null, (_, _) => _ = _app.ExitAsync(ask: true));
        _icon.ContextMenuStrip = menu;

        _icon.MouseClick += (_, e) => { if (e.Button == WF.MouseButtons.Left) _app.ShowMain(); };
        _icon.BalloonTipClicked += (_, _) =>
        {
            var a = _balloonAction;
            _balloonAction = null;
            a?.Invoke();
        };
        _icon.BalloonTipClosed += (_, _) => _balloonAction = null;
        _newsTimer.Tick += (_, _) => TellNews();
    }

    private static System.Drawing.Icon LoadIcon(string name)
    {
        var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/" + name));
        using var s = info.Stream;
        return new System.Drawing.Icon(s, WF.SystemInformation.SmallIconSize);
    }

    public void Balloon(string title, string text, WF.ToolTipIcon kind, Action? onClick = null)
    {
        _balloonAction = onClick;
        _icon.ShowBalloonTip(5000, title, text.Length > 250 ? text[..250] : text, kind);
    }

    /// <summary>
    /// A balloon for something that has ended, in its first line which one: at once, or together with all that ends within the next
    /// seconds. Each balloon is a call into the taskbar; hundreds of them, for a page full of small files, would keep the PC
    /// and the user busy.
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
        // Every change is a call into the taskbar, which may be slow to answer on a busy PC: at most every 3 s.
        var isActive = active > 0;
        var now = DateTime.UtcNow;
        if (isActive == _isActive && now - _changed < TimeSpan.FromSeconds(3)) return;
        var text = isActive ? $"PDM — {active} · {speed}" : "PDM";
        if (text.Length > 63) text = text[..63];
        if (isActive != _isActive)
        {
            _isActive = isActive;
            _icon.Icon = isActive ? _active : _idle;
        }
        if (text == _text) return;
        _text = text;
        _icon.Text = text;
        _changed = now;
    }

    public void Dispose()
    {
        _newsTimer.Stop();
        _icon.Visible = false;
        _icon.Dispose();
        _idle.Dispose();
        _active.Dispose();
    }
}
