using Limiter.Core;
using Limiter.Proxy;

namespace Limiter.Demo;

public enum TrafficPreset { Steady, Burst, Spike }
public enum ChaosMode { Healthy, Failures, Slow }

public sealed record DemoConfig
{
    public RateAlgorithm Algorithm { get; init; }
    public int Rate { get; init; } = 5;
    public int Burst { get; init; } = 5;
    public int ErrorPercent { get; init; } = 50;
    public int SlowPercent { get; init; } = 50;
    public int SlowMs { get; init; } = 800;
    public int MinimumCalls { get; init; } = 4;
    public int OpenSeconds { get; init; } = 4;

    public bool Valid() => Enum.IsDefined(Algorithm) && Rate is >= 1 and <= 100 && Burst is >= 1 and <= 100 &&
        ErrorPercent is >= 1 and <= 100 && SlowPercent is >= 1 and <= 100 &&
        SlowMs is >= 50 and <= 3000 && MinimumCalls is >= 1 and <= 20 && OpenSeconds is >= 1 and <= 15;

    internal TrafficGate CreateGate(TimeProvider clock, ILogger logger) => TrafficGate.Create(new()
    {
        FailOpen = false,
        MetricsCacheDuration = TimeSpan.Zero,
        Rate = new()
        {
            Algorithm = Algorithm,
            Limit = Rate,
            Burst = Algorithm == RateAlgorithm.SlidingWindow ? 0 : Burst,
            ShardCount = 4,
            MaxKeysPerShard = 16,
            IdleTimeout = TimeSpan.FromSeconds(30)
        },
        Circuit = new()
        {
            ErrorPercent = ErrorPercent,
            SlowPercent = SlowPercent,
            MinimumCalls = MinimumCalls,
            SlowThreshold = TimeSpan.FromMilliseconds(SlowMs),
            OpenDuration = TimeSpan.FromSeconds(OpenSeconds)
        }
    }, clock, logger);
}

public readonly record struct DemoSnapshot(
    Telemetry Metrics, double HeapMb, bool Running, int RunMs, TrafficPreset Preset, ChaosMode Chaos, int InFlight);

/// <summary>Exact rolling one-second budget. Callers hold the session or registry lock.</summary>
internal sealed class RequestBudget(int limit)
{
    private readonly long[] _times = new long[limit];
    private int _filled, _next;

    public bool TrySpend(long ticks)
    {
        if (_filled == _times.Length && ticks - _times[_next] < TimeSpan.TicksPerSecond) return false;
        _times[_next] = ticks;
        if (_filled < _times.Length) _filled++;
        if (++_next == _times.Length) _next = 0;
        return true;
    }
}

public sealed class Sandbox
{
    public const int MaxSimulationRps = 100;
    public const int RunSeconds = 30;
    private const int MaxProbes = 10;
    private readonly Lock _sync = new();
    private readonly TimeProvider _clock;
    private readonly ILogger _log;
    private readonly long _birth;
    private readonly RequestBudget _traffic = new(MaxSimulationRps);
    private readonly RequestBudget _http = new(20);
    private readonly RequestBudget _controls = new(12);
    private readonly PriorityQueue<Pending, long> _pending = new(2 * MaxSimulationRps);
    private readonly record struct Pending(Admission Admission, bool Failed, TimeSpan Ttfb);

    private DemoConfig _config = new();
    private TrafficGate _gate;
    private TrafficPreset _preset;
    private ChaosMode _chaos;
    private long _start, _lastAction;
    private int _produced, _elapsedMs, _probes, _webCalls, _simCalls;
    private bool _running, _subscribed;
    private volatile bool _retired;

    public Sandbox(TimeProvider clock, ILogger log)
    {
        _clock = clock;
        _birth = clock.GetTimestamp();
        _log = log;
        _gate = _config.CreateGate(clock, log);
        ProbePathSelector = SelectProbePath;
    }

    internal Func<PathString> ProbePathSelector { get; }

    private long Now => _clock.GetElapsedTime(_birth).Ticks;
    public DemoConfig Config { get { lock (_sync) return _config; } }
    public bool Retired => _retired;

    public bool TryControl()
    {
        lock (_sync)
        {
            long now = Now;
            if (_retired || !_controls.TrySpend(now)) return false;
            _lastAction = now;
            return true;
        }
    }

    public bool TrySubscribe()
    {
        lock (_sync)
        {
            if (_retired || _subscribed) return false;
            _subscribed = true;
            return true;
        }
    }

    public void Unsubscribe() { lock (_sync) _subscribed = false; }

    internal bool RetireIfIdle()
    {
        lock (_sync)
        {
            if (Now - _lastAction < 90 * TimeSpan.TicksPerSecond || _probes != 0) return false;
            _retired = true;
            StopLocked();
            return true;
        }
    }

    public bool Configure(DemoConfig config)
    {
        lock (_sync)
        {
            if (_retired || _running || _probes > 0 || !config.Valid()) return false;
            _gate = config.CreateGate(_clock, _log);
            _config = config;
            _produced = _elapsedMs = _webCalls = _simCalls = 0;
            return true;
        }
    }

    public void ChangeChaos(ChaosMode mode)
    {
        lock (_sync) _chaos = mode;
    }

    public bool Start(TrafficPreset preset)
    {
        lock (_sync)
        {
            if (_retired || _running || !Enum.IsDefined(preset)) return false;
            _preset = preset;
            _start = Now;
            _produced = _elapsedMs = 0;
            _running = true;
            return true;
        }
    }

    public void Stop() { lock (_sync) StopLocked(); }

    private void StopLocked()
    {
        _running = false;
        while (_pending.TryDequeue(out var pending, out _)) _gate.Abandon(pending.Admission);
    }

    internal bool TryProbe(out TrafficGate gate)
    {
        lock (_sync)
        {
            gate = _gate;
            long now = Now;
            if (_retired || _probes >= MaxProbes || !_http.TrySpend(now)) return false;
            _lastAction = now;
            _probes++;
            return true;
        }
    }

    internal PathString SelectProbePath()
    {
        lock (_sync)
        {
            return _chaos switch
            {
                ChaosMode.Slow => "/slow",
                ChaosMode.Failures when (++_webCalls & 1) == 1 => "/fail",
                _ => "/ok"
            };
        }
    }

    internal void EndProbe() { lock (_sync) _probes--; }

    // One bounded scheduler for every visitor. No per-request tasks or outbound load.
    public void Tick()
    {
        lock (_sync)
        {
            if (!_running) return;
            long now = Now;
            _elapsedMs = (int)Math.Min(RunSeconds * 1000, (now - _start) / TimeSpan.TicksPerMillisecond);
            if (_elapsedMs >= RunSeconds * 1000)
            {
                StopLocked();
                return;
            }
            while (_pending.TryPeek(out var item, out long due) && due <= now)
            {
                _pending.Dequeue();
                _gate.Complete(item.Admission, item.Failed, item.Ttfb);
            }
            int target = Target(_preset, _elapsedMs);
            // Drop missed work after a scheduler pause. Never replay an unbounded backlog.
            for (int i = Math.Max(_produced, target - MaxSimulationRps); i < target; i++)
            {
                if (!_traffic.TrySpend(now)) break;
                uint client = _preset == TrafficPreset.Steady ? 1u : (uint)(i % 4) + 1;
                var admission = _gate.Enter(ClientKey.FromIPv4(client));
                if (!admission.Admitted) continue;
                int sequence = ++_simCalls;
                bool failed = _chaos == ChaosMode.Failures && (sequence & 1) == 1;
                int ms = _chaos == ChaosMode.Slow ? 1500 : 7 + (sequence * 13 & 15);
                TimeSpan latency = TimeSpan.FromMilliseconds(ms);
                _pending.Enqueue(new(admission, failed, latency), now + latency.Ticks);
            }
            _produced = target;
        }
    }

    private static int Target(TrafficPreset preset, int ms)
    {
        int phase = ms % 5000;
        return preset switch
        {
            TrafficPreset.Steady => 1 + ms * 8 / 1000,
            TrafficPreset.Burst => (1 + ms / 1000) * 32,
            _ => ms / 5000 * 132 + (phase < 1000
                ? 1 + phase * 100 / 1000 : 101 + (phase - 1000) * 8 / 1000)
        };
    }

    public DemoSnapshot Snapshot()
    {
        lock (_sync)
        {
            return new(_gate.Snapshot(), GC.GetTotalMemory(false) / 1048576d, _running, _elapsedMs,
                _preset, _chaos, _pending.Count + _probes);
        }
    }
}
