using System.Net.Http;

namespace PDM.Core.Relay;

/// <summary>
/// How a job reaches the internet: over PDM's own connection, or through the browser it came from, with that browser's VPN.
/// One object per job, shared by everything the job does, because links are often only valid for the address that asked for
/// them: what the browser found out has to be fetched by the browser, too.
/// </summary>
/// <param name="client">The browser that handed the job over; null when it was added in PDM (any connected one is right then).</param>
/// <param name="always">The user wants this download, or every one, to go through the browser.</param>
/// <param name="neededBefore">PDM could not reach the site itself when the job ran the last time.</param>
public sealed class RelayRoute(RelayHub hub, string? client, bool always = false, bool neededBefore = false)
{
    /// <summary>Connections of one download at the same time. Browsers open six to a server; the user's own pages need some.</summary>
    public const int MaxConnections = 4;
    /// <summary>How long a job that needs its browser waits for it. An extension that lost PDM asks again after 30 seconds, then
    /// less and less often; a job that has waited in vain goes on by itself when the browser is back.</summary>
    public static TimeSpan Patience { get; set; } = TimeSpan.FromSeconds(75);
    /// <summary>The same when PDM's own connection has just failed for the first time: right after a hand-over the extension is
    /// about to connect.</summary>
    public static TimeSpan ShortPatience { get; set; } = TimeSpan.FromSeconds(3);

    private readonly bool _always = always;
    private volatile bool _inUse = always;
    private volatile bool _didNotCome, _ownWorks;
    private volatile string? _client = client;
    private int _waiting;

    /// <summary>Every request goes through the browser.</summary>
    public bool InUse => _inUse;
    /// <summary>The browser that works for this job; its id can be new (see <see cref="RelayHub.WaitAsync"/>).</summary>
    public string? Client => _client;
    public bool IsConnected => hub.Find(_client) != null;
    /// <summary>Nothing happens because the browser is not there.</summary>
    public bool IsWaiting => Volatile.Read(ref _waiting) > 0;
    /// <summary><see cref="IsWaiting"/> has changed. Called on any thread.</summary>
    public Action<bool>? WaitingChanged { get; set; }
    /// <summary>The browser may take over when PDM's own connection fails.</summary>
    public bool MayTakeOver => !_inUse && (_client != null || IsConnected);

    /// <summary>Before the first request: when the browser was needed the last time and is there, no time is lost with trying
    /// without it. When it is not there, PDM's own connection gets a chance.</summary>
    public void Start()
    {
        if (neededBefore && IsConnected) Use();
    }

    /// <summary>Everything through the browser from now on, and always through the same one.</summary>
    public void Use()
    {
        _client ??= hub.Find(null)?.Client;
        _inUse = true;
    }

    /// <summary>The browser did no better.</summary>
    public void GiveBack() => _inUse = _always;

    /// <summary>PDM's own connection gets the file.</summary>
    public void OwnIsEnough() => _ownWorks = true;

    /// <summary>The browser has to be there, or may still turn out to be needed.</summary>
    public bool WantsBrowser => _inUse || !_ownWorks;

    /// <summary>Whether the job needs the browser, as far as is known; remembered for its next run.</summary>
    public bool Needed => _inUse || neededBefore && !_ownWorks;

    /// <summary>PDM's own connection failed: can the browser try? Throws <see cref="BrowserGoneException"/> when only the browser
    /// can help and it does not come.</summary>
    public async Task<bool> CanTakeOverAsync(CancellationToken ct)
    {
        if (neededBefore) return await WaitAsync(ct).ConfigureAwait(false) != null;
        if (_client == null || _didNotCome) return IsConnected;
        if (await hub.WaitAsync(_client, ShortPatience, ct).ConfigureAwait(false) is { } session)
        {
            _client = session.Client;
            return true;
        }
        _didNotCome = true; // this waiting time once per job, not for each of its attempts
        return false;
    }

    /// <summary>The browser; throws <see cref="BrowserGoneException"/> when it does not come.</summary>
    public async Task<RelaySession> WaitAsync(CancellationToken ct)
    {
        var session = hub.Find(_client);
        if (session == null)
        {
            if (Interlocked.Increment(ref _waiting) == 1) WaitingChanged?.Invoke(true);
            try { session = await hub.WaitAsync(_client, Patience, ct).ConfigureAwait(false) ?? throw new BrowserGoneException(); }
            finally { if (Interlocked.Decrement(ref _waiting) == 0) WaitingChanged?.Invoke(false); }
        }
        if (_inUse || _client != null) _client = session.Client;
        return session;
    }

    /// <summary>One request through the browser. When it goes away just then (its extension was reloaded), asks again.</summary>
    public async Task<RelayResponse> SendAsync(string method, string url, IReadOnlyList<KeyValuePair<string, string>> headers, byte[]? body, CancellationToken ct)
    {
        for (var tries = 1; ; tries++)
        {
            var browser = await WaitAsync(ct).ConfigureAwait(false);
            try { return await browser.SendAsync(method, url, headers, body, ct).ConfigureAwait(false); }
            catch (BrowserGoneException) when (tries < 3 && method is "GET" or "HEAD") { }
        }
    }
}
