namespace Limiter.Demo;

public sealed class SessionPool(TimeProvider clock, ILogger<SessionPool> logger) : BackgroundService
{
    public const int Capacity = 5;
    private readonly Lock _sync = new();
    private readonly Dictionary<Guid, Sandbox> _sessions = new(Capacity);
    private readonly RequestBudget _creation = new(10);
    private readonly long _origin = clock.GetTimestamp();

    public Sandbox? Open(ref Guid id)
    {
        lock (_sync)
        {
            if (_sessions.TryGetValue(id, out var existing)) return existing;
            if (_sessions.Count >= Capacity || !_creation.TrySpend(clock.GetElapsedTime(_origin).Ticks)) return null;
            id = Guid.NewGuid();
            var session = new Sandbox(clock, logger);
            _sessions.Add(id, session);
            return session;
        }
    }

    internal Sandbox? Find(Guid id)
    {
        lock (_sync) return _sessions.GetValueOrDefault(id);
    }

    public void Tick()
    {
        lock (_sync)
        {
            foreach (var (id, session) in _sessions)
            {
                if (session.RetireIfIdle()) _sessions.Remove(id);
                else session.Tick();
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken)) Tick();
    }
}
