using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PDM.Core;
using PDM.Core.Engine;

namespace PDM.Tests;

internal static partial class Program
{
    private sealed class FakeConnection(IPAddress address) : IDisposable
    {
        public IPAddress Address => address;
        public volatile bool Closed;
        public void Dispose() => Closed = true;
    }

    /// <summary>What an address does: it answers after a time (never: -1) or refuses; a stubborn one does not notice that it is given up.</summary>
    private sealed record Behaviour(int AfterMs, bool Works = true, bool Stubborn = false);

    private static async Task TestConnector()
    {
        IPAddress six = IPAddress.Parse("2001:db8::1"), six2 = IPAddress.Parse("2001:db8::2"), four = IPAddress.Parse("192.0.2.1"), four2 = IPAddress.Parse("192.0.2.2");
        Eq("2001:db8::1 192.0.2.1 2001:db8::2 192.0.2.2", string.Join(' ', Connector.Order([six, six2, four, four2], AddressFamily.InterNetworkV6)), "IPv6 first");
        Eq("192.0.2.1 2001:db8::1 192.0.2.2 2001:db8::2", string.Join(' ', Connector.Order([six, six2, four, four2], AddressFamily.InterNetwork)), "IPv4 first");
        Eq("192.0.2.1 192.0.2.2", string.Join(' ', Connector.Order([four, four2], AddressFamily.InterNetworkV6)), "only IPv4");

        var gate = new object();
        List<FakeConnection> made = [];
        List<IPAddress> given = [];
        Dictionary<IPAddress, double> asked = [];
        async Task<(FakeConnection? Got, double Ms, Exception? Error)> RaceAsync(Behaviour first, Behaviour second, CancellationToken ct = default)
        {
            lock (gate) (made, given, asked) = ([], [], []);
            var clock = Stopwatch.StartNew();
            async Task<FakeConnection> OpenAsync(IPAddress address, CancellationToken stop)
            {
                lock (gate) asked[address] = clock.Elapsed.TotalMilliseconds;
                var how = address.Equals(six) ? first : second;
                try { await Task.Delay(how.AfterMs, how.Stubborn ? default : stop); }
                catch (OperationCanceledException) { lock (gate) given.Add(address); throw; }
                if (!how.Works) throw new SocketException((int)(address.Equals(six) ? SocketError.NetworkUnreachable : SocketError.ConnectionRefused));
                var connection = new FakeConnection(address);
                lock (gate) made.Add(connection);
                return connection;
            }
            try { return (await Connector.FirstAsync([six, four], OpenAsync, ct), clock.Elapsed.TotalMilliseconds, null); }
            catch (Exception ex) { return (null, clock.Elapsed.TotalMilliseconds, ex); }
        }

        var quick = await RaceAsync(new(20), new(0));
        Eq(six, quick.Got?.Address, "the first answers in time");
        Eq(1, asked.Count, "the second is not even asked");

        var dead = await RaceAsync(new(-1), new(20));
        Eq(four, dead.Got?.Address, "the first is dead");
        Assert(asked[four] is > 200 and < 1500 && dead.Ms < 2000, $"asked after {asked[four]:F0} ms, there after {dead.Ms:F0} ms");
        Assert(await Until(() => { lock (gate) return given.Contains(six); }), "the dead one is given up");

        var refused = await RaceAsync(new(0, Works: false), new(20));
        Eq(four, refused.Got?.Address, "the first refuses");
        Assert(asked[four] < 200, $"the second had to wait {asked[four]:F0} ms");

        var slow = await RaceAsync(new(600), new(-1));
        Eq(six, slow.Got?.Address, "the first is only slow, the second dead");

        var both = await RaceAsync(new(700, Stubborn: true), new(20));
        Eq(four, both.Got?.Address, "the second is quicker");
        Assert(!both.Got!.Closed, "the one in use stays open");
        Assert(await Until(() => { lock (gate) return made.Any(c => c.Address.Equals(six) && c.Closed); }), "the late one is closed again");

        var none = await RaceAsync(new(0, Works: false), new(0, Works: false));
        Assert(none.Error is SocketException { SocketErrorCode: SocketError.ConnectionRefused }, "both refuse: " + none.Error);

        using var cancel = new CancellationTokenSource(400);
        var cancelled = await RaceAsync(new(-1), new(-1), cancel.Token);
        Assert(cancelled.Error is OperationCanceledException oce && oce.CancellationToken == cancel.Token, "cancelled: " + cancelled.Error);
        Assert(await Until(() => { lock (gate) return given.Count == 2; }), "both are given up");
    }

    private static async Task TestConnectLocalhost()
    {
        // "localhost" also has an IPv6 address, at which nobody answers here. Windows says so only after two seconds.
        async Task<double> AskAsync(HttpClient own)
        {
            using var client = own; // like every download: one of its own
            var clock = Stopwatch.StartNew();
            using var answer = await client.GetAsync($"{_srv.BaseLocalhost}/file/1000");
            Eq(1000, (await answer.Content.ReadAsByteArrayAsync()).Length, "bytes");
            return clock.Elapsed.TotalMilliseconds;
        }
        var usual = await AskAsync(new HttpClient(new SocketsHttpHandler { UseProxy = false }));
        Connector.Forget(); // an earlier test may have asked
        List<double> times = [];
        for (var i = 0; i < 5; i++) times.Add(await AskAsync(HttpDownloader.CreateClient(null)));
        Note($"first answer after {times[0]:F0} ms, the next ones after {string.Join(", ", times.Skip(1).Select(t => t.ToString("F0")))} ms; .NET's own way: {usual:F0} ms");
        Assert(times[0] < 1500, "the first");
        Assert(times.Skip(1).Min() < 200, "the next ones know which address answers");
    }

    private static async Task TestLog()
    {
        var folder = Path.Combine(_work, "log-" + Guid.NewGuid().ToString("N")[..6]);
        Log.Init(folder);
        try
        {
            Log.Info("first");
            Log.Flush();
            var file = Directory.GetFiles(folder, "*.log").Single();
            double took;
            using (var scanner = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var clock = Stopwatch.StartNew();
                for (var i = 0; i < 300; i++) Log.Info($"line {i:000}");
                Log.Error("Something", new IOException("token=secret\r\nsecond line"));
                took = clock.Elapsed.TotalMilliseconds;
                await Task.Delay(300);
            }
            await Task.Run(Log.Flush).WaitAsync(TimeSpan.FromSeconds(5));
            var lines = File.ReadAllLines(file);
            Eq(302, lines.Length, "lines");
            for (var i = 0; i < 300; i++) Assert(lines[i + 1].EndsWith($"[INFO] line {i:000}"), $"order: {lines[i + 1]}");
            Assert(lines[301].EndsWith("[ERROR] Something: IOException: token=[redacted]"), "secrets: " + lines[301]);
            Note($"while something else had the file open, 301 lines took {took:F1} ms");
            Assert(took < 1000, "the caller had to wait");
        }
        finally { Log.Init(AppPaths.LogDir); }
    }
}
