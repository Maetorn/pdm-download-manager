using System.Net.Http;

namespace PDM.Core.Relay;

/// <summary>When downloads go through the browser that handed them over, with its VPN or proxy.</summary>
public enum BrowserRoute
{
    /// <summary>Only when PDM's own connection cannot get the file.</summary>
    Auto,
    /// <summary>Always, and not at all without it: PDM never connects to a site itself.</summary>
    Always,
    Never,
}

/// <summary>The browsers that are connected at the moment, and which one a job may use. Safe for any thread.</summary>
public sealed class RelayHub
{
    private readonly object _lock = new();
    private readonly List<RelaySession> _sessions = [];
    private readonly List<string?> _awaited = [];
    private TaskCompletionSource _change = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>This browser has connected. Raised on a pipe thread.</summary>
    public event Action<string>? Connected;

    /// <summary>The extension makes its id once: the browser's name, a dash and random letters ("opera-1f0c…").</summary>
    public static bool IsValidClient(string? id) =>
        id is { Length: >= 12 and <= 64 } && id.IndexOf('-') is > 0 and <= 16 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static string KindOf(string client) => client[..client.IndexOf('-')];

    /// <summary>The browser's name for the user; null when it is none of the known ones.</summary>
    public static string? NameOf(string? client) => !IsValidClient(client) ? null : KindOf(client!) switch
    {
        "opera" => "Opera",
        "chrome" => "Chrome",
        "edge" => "Edge",
        "brave" => "Brave",
        "vivaldi" => "Vivaldi",
        _ => null,
    };

    /// <summary>Serves one connection until it ends.</summary>
    public async Task ServeAsync(Stream stream, string client, CancellationToken ct)
    {
        using var session = new RelaySession(stream, client);
        var run = session.RunAsync(ct);
        List<RelaySession> old;
        lock (_lock)
        {
            old = _sessions.Where(s => s.Client == client).ToList(); // the browser has already given this one up
            _sessions.Add(session);
        }
        foreach (var s in old) s.Dispose();
        Changed();
        Log.Info("Browser connected: " + KindOf(client));
        try
        {
            Connected?.Invoke(client);
            await run.ConfigureAwait(false);
        }
        finally
        {
            lock (_lock) _sessions.Remove(session);
            Changed();
            Log.Info("Browser disconnected: " + KindOf(client));
        }
    }

    private void Changed()
    {
        TaskCompletionSource old;
        lock (_lock) (old, _change) = (_change, new(TaskCreationOptions.RunContinuationsAsynchronously));
        old.TrySetResult();
    }

    /// <summary>The browser with this id, or any when the job came from none.</summary>
    public RelaySession? Find(string? client)
    {
        lock (_lock) return _sessions.LastOrDefault(s => s.IsOpen && (client == null || s.Client == client));
    }

    /// <summary>Whether this browser can work for a job from that one (null: from none). Another browser has another way into the
    /// internet and is no replacement, except the same one under a new id: its extension was removed and installed again.</summary>
    public bool CanServe(string client, string? wanted) => wanted == null || wanted == client || KindOf(wanted) == KindOf(client) && Find(wanted) == null;

    /// <summary>Waits for the job's own browser. When it does not come, takes one that can serve in its place.</summary>
    public async Task<RelaySession?> WaitAsync(string? client, TimeSpan limit, CancellationToken ct)
    {
        var until = Environment.TickCount64 + (long)limit.TotalMilliseconds;
        lock (_lock) _awaited.Add(client);
        try
        {
            while (true)
            {
                Task change;
                lock (_lock) change = _change.Task;
                if (Find(client) is { } session) return session;
                var left = until - Environment.TickCount64;
                if (left <= 0)
                {
                    lock (_lock) return _sessions.LastOrDefault(s => s.IsOpen && CanServe(s.Client, client));
                }
                await Task.WhenAny(change, Task.Delay((int)left, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
        finally { lock (_lock) _awaited.Remove(client); }
    }

    /// <summary>Something waits for this browser right now, or for any.</summary>
    public bool IsAwaited(string client)
    {
        lock (_lock) return _awaited.Any(wanted => CanServe(client, wanted));
    }

    public bool IsEmpty { get { lock (_lock) return _sessions.Count == 0; } }

    /// <summary>Lets browsers go that are not needed any more, so the helper process ends and the extension can sleep.</summary>
    public void CloseIdle(Func<string, bool> needed, TimeSpan idle)
    {
        List<RelaySession> sessions;
        lock (_lock) sessions = [.. _sessions];
        foreach (var s in sessions)
            if (s.IsOpen && s.IdleFor >= idle && !needed(s.Client)) s.Goodbye();
    }
}
