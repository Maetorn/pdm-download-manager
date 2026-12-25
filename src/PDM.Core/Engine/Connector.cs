using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace PDM.Core.Engine;

/// <summary>
/// Connects to a server that has several addresses the way browsers do ("Happy Eyeballs", RFC 8305): an address that has
/// not answered after a quarter of a second gets company from the next one, and the first to answer is used. .NET itself
/// tries one after the other: on a network whose IPv6 leads nowhere, every site with an IPv6 address would seem dead in PDM
/// and work in the browser.
/// </summary>
public static class Connector
{
    /// <summary>How long an address is alone before the next one is tried beside it.</summary>
    public static readonly TimeSpan HeadStart = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan Remembered = TimeSpan.FromMinutes(10);

    /// <summary>Hosts that answered over the other protocol (IPv4 instead of IPv6) than the one Windows puts first, and until
    /// when that is remembered: a download opens many connections, and only the first should have to find out.</summary>
    private static readonly ConcurrentDictionary<string, (AddressFamily Family, long Until)> Others = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>For <see cref="SocketsHttpHandler.ConnectCallback"/>. The handler's connect timeout covers all attempts.</summary>
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var (host, port) = (context.DnsEndPoint.Host, context.DnsEndPoint.Port);
        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
        var usual = addresses[0].AddressFamily;
        AddressFamily? first = Others.TryGetValue(host, out var other) && other.Until > Environment.TickCount64 ? other.Family : null;

        var socket = await FirstAsync(Order(addresses, first ?? usual), (address, stop) => OpenAsync(address, port, stop), ct).ConfigureAwait(false);

        if (socket.AddressFamily == usual) Others.TryRemove(host, out _);
        else if (first == null)
        {
            if (Others.Count > 500) Others.Clear();
            Others[host] = (socket.AddressFamily, Environment.TickCount64 + (long)Remembered.TotalMilliseconds);
        }
        return new NetworkStream(socket, ownsSocket: true);
    }

    /// <summary>In another network other addresses may answer.</summary>
    public static void Forget() => Others.Clear();

    private static async Task<Socket> OpenAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>IPv6 and IPv4 in turn, beginning with <paramref name="first"/>; within each, the order Windows gives.</summary>
    public static List<IPAddress> Order(IReadOnlyCollection<IPAddress> addresses, AddressFamily first)
    {
        var front = new Queue<IPAddress>(addresses.Where(a => a.AddressFamily == first));
        var back = new Queue<IPAddress>(addresses.Where(a => a.AddressFamily != first));
        var result = new List<IPAddress>(addresses.Count);
        while (front.Count + back.Count > 0)
        {
            if (front.TryDequeue(out var a)) result.Add(a);
            if (back.TryDequeue(out var b)) result.Add(b);
        }
        return result;
    }

    /// <summary>The connection that is there first. The others are given up, and closed if they come about all the same.</summary>
    public static async Task<T> FirstAsync<T>(IReadOnlyList<IPAddress> addresses, Func<IPAddress, CancellationToken, Task<T>> open, CancellationToken ct) where T : IDisposable
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        List<Task<T>> attempts = [];
        Exception? error = null;
        try
        {
            for (var next = 0; next < addresses.Count || attempts.Count > 0;)
            {
                if (next < addresses.Count) attempts.Add(open(addresses[next++], stop.Token));
                // The next address has its turn when one has failed, or when this one has had its head start.
                var turn = next < addresses.Count ? Task.Delay(HeadStart, stop.Token) : null;
                var ended = await Task.WhenAny(turn == null ? attempts : [.. attempts, turn]).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (ended == turn) continue;
                var attempt = (Task<T>)ended;
                attempts.Remove(attempt);
                try { return await attempt.ConfigureAwait(false); }
                catch (Exception ex) { error = ex; }
            }
        }
        finally
        {
            stop.Cancel();
            foreach (var late in attempts)
                _ = late.ContinueWith(static t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); else _ = t.Exception; }, TaskScheduler.Default);
        }
        throw error ?? new SocketException((int)SocketError.HostNotFound);
    }
}
