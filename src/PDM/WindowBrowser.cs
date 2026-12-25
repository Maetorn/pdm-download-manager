using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using PDM.Core.Relay;

namespace PDM;

/// <summary>What a window that looks something up needs of the browser: it stays connected while the window is open.</summary>
internal sealed class WindowBrowser
{
    private readonly PdmApp _app;
    private readonly Window _window;
    private IDisposable _hold;
    private bool _closed;

    /// <param name="id">The browser the window's link came from; null when it was added in PDM.</param>
    public WindowBrowser(PdmApp app, Window window, string? id)
    {
        (_app, _window, Id) = (app, window, id);
        _hold = app.Manager.HoldBrowser(id);
        window.Closed += (_, _) => { _closed = true; _hold.Dispose(); };
    }

    /// <summary>The browser for what the window adds to the list; null when it may be any.</summary>
    public string? Id { get; private set; }

    /// <summary>The way into the internet for one look-up; null = PDM's own connection only.</summary>
    /// <param name="neededBefore">PDM's own connection did not get there the last time.</param>
    /// <param name="only">The user wants it to go through the browser in any case.</param>
    /// <param name="waiting">Called in the window's thread when nothing happens because the browser is not there, and when it goes on.</param>
    /// <param name="ct">Ends the look-up.</param>
    public RelayRoute? Route(bool neededBefore, bool only, Action<bool> waiting, CancellationToken ct)
    {
        if (_app.Manager.RouteFor(Id, neededBefore, only) is not { } route) return null;
        route.WaitingChanged = on => _ = _window.Dispatcher.InvokeAsync(async () =>
        {
            if (on) await Task.Delay(1000); // after a hand-over the browser is just about to connect: nothing to tell yet
            if (route.IsWaiting == on && !_closed && !ct.IsCancellationRequested) waiting(on);
        });
        return route;
    }

    /// <summary>After a look-up: the browser that did it, if one did, is kept for what follows.</summary>
    public void Keep(RelayRoute? route)
    {
        if (_closed || route is not { InUse: true, Client: { } client } || client == Id) return;
        var before = _hold;
        _hold = _app.Manager.HoldBrowser(Id = client);
        before.Dispose();
    }
}
