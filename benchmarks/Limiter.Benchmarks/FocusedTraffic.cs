using BenchmarkDotNet.Attributes;
using Limiter.Core;

namespace Limiter.Benchmarks;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, iterationCount: 7, invocationCount: 64)]
public class FocusedTraffic
{
    private const int Keys = 4096;
    private readonly ClientKey[] _trace = new ClientKey[Keys];
    private SteppingClock _clock = null!;
    private RateLimiter _limiter = null!;
    private int _expectedDenied;

    [Params(0, 50, 100)]
    public int DeniedPercent { get; set; }

    private sealed class SteppingClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void AdvanceMs(long ms) => _ticks += ms * TimeSpan.TicksPerMillisecond;
    }

    [GlobalSetup]
    public void Setup()
    {
        _clock = new SteppingClock();
        _expectedDenied = Keys * DeniedPercent / 100;
        var random = new Random(73);

        if (DeniedPercent == 100)
        {
            _limiter = new(new() { Limit = 1, Period = TimeSpan.FromDays(1), IdleTimeout = TimeSpan.FromDays(1) }, _clock);
            for (int i = 0; i < Keys; i++)
            {
                var key = ClientKey.FromIPv4((uint)i);
                _trace[i] = key;
                _limiter.TryAcquire(key);
            }
        }
        else if (DeniedPercent == 50)
        {
            // Single limiter, 2,048 distinct keys each appearing twice in shuffled order:
            // first visit in each 1 ms window admits, second visit denies (exact 50% mixed denials).
            _limiter = new(new() { Limit = 1, Period = TimeSpan.FromMilliseconds(1), IdleTimeout = TimeSpan.FromMinutes(2) }, _clock);
            int unique = Keys / 2;
            for (int i = 0; i < unique; i++)
            {
                var key = ClientKey.FromIPv4((uint)i);
                _trace[i * 2] = key;
                _trace[i * 2 + 1] = key;
                _limiter.TryAcquire(key);
            }
        }
        else
        {
            _limiter = new(new() { Limit = 1, Period = TimeSpan.FromMilliseconds(1), IdleTimeout = TimeSpan.FromMinutes(2) }, _clock);
            for (int i = 0; i < Keys; i++)
            {
                var key = ClientKey.FromIPv4((uint)i);
                _trace[i] = key;
                _limiter.TryAcquire(key);
            }
        }

        random.Shuffle(_trace);
    }

    [Benchmark(OperationsPerInvoke = Keys)]
    public void Uniform()
    {
        if (DeniedPercent != 100) _clock.AdvanceMs(1);
        int denied = 0;
        for (int i = 0; i < Keys; i++)
            if (!_limiter.TryAcquire(_trace[i]).IsAllowed) denied++;
        if (denied != _expectedDenied)
            throw new InvalidOperationException($"Unexpected traffic mix: expected {_expectedDenied} denials, got {denied}.");
    }
}
