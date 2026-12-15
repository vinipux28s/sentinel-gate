namespace Limiter.Tests;

internal sealed class ManualClock(long initial = 0) : TimeProvider
{
    private long _timestamp = initial;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Volatile.Read(ref _timestamp);
    public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("Unexpected wall-clock read");
    public void Advance(TimeSpan by) => Interlocked.Add(ref _timestamp, by.Ticks);
    public void AdvanceMs(int milliseconds) => Advance(TimeSpan.FromMilliseconds(milliseconds));
}
