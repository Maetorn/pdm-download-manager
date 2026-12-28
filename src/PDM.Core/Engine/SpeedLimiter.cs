using System.Diagnostics;

namespace PDM.Core.Engine;

/// <summary>Token bucket shared by all connections that should obey one limit.</summary>
public sealed class SpeedLimiter
{
    /// <summary>Most that is given out at once: about what one read from the network returns. The others miss whatever is taken
    /// beyond that until it comes back, and a part of it is lost when it comes back late.</summary>
    private const int MaxGrant = 64 * 1024;

    private readonly object _gate = new();
    private long _bytesPerSecond;
    private double _tokens;
    private long _last = Stopwatch.GetTimestamp();

    /// <summary>0 or less means unlimited.</summary>
    public long BytesPerSecond
    {
        get => Volatile.Read(ref _bytesPerSecond);
        set
        {
            lock (_gate)
            {
                _bytesPerSecond = Math.Max(0, value);
                _tokens = 0;
                _last = Stopwatch.GetTimestamp();
            }
        }
    }

    /// <summary>Gives back bytes taken but not used (a stricter limiter later in the chain allowed fewer, or the
    /// read returned less), so one download's own limit does not use up the shared limit.</summary>
    public void Refund(int bytes)
    {
        if (bytes <= 0) return;
        lock (_gate)
        {
            if (_bytesPerSecond > 0) _tokens += bytes;
        }
    }

    /// <summary>Waits until a useful portion may be read and returns how many bytes (≤ desired).</summary>
    public async ValueTask<int> AcquireAsync(int desired, CancellationToken ct)
    {
        while (true)
        {
            var rate = BytesPerSecond;
            if (rate <= 0) return desired;
            desired = Math.Min(desired, MaxGrant);
            double waitSeconds;
            lock (_gate)
            {
                var now = Stopwatch.GetTimestamp();
                var elapsed = (now - _last) / (double)Stopwatch.Frequency;
                _last = now;
                var burst = Math.Max(16 * 1024, rate / 4.0);
                _tokens = Math.Min(_tokens + elapsed * rate, burst);
                // Not every byte as soon as it may be read: each portion costs a read from the network, and with many connections
                // at the limit that kept whole processor cores busy.
                var chunk = Math.Min(desired, Math.Max(1024, rate / 20.0));
                if (_tokens >= chunk)
                {
                    var grant = (int)Math.Min(desired, _tokens);
                    _tokens -= grant;
                    return grant;
                }
                waitSeconds = (chunk - _tokens) / rate;
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0.005, 1.0)), ct).ConfigureAwait(false);
        }
    }
}
