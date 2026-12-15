using System.Buffers.Binary;
using System.Net;
using System.Numerics;

namespace Limiter.Core;

/// <summary>Full 128-bit identity. IPv4 uses the IPv4-mapped IPv6 address space.</summary>
public readonly record struct ClientKey(ulong High, ulong Low)
{
    public static ClientKey FromIPv4(uint networkOrder) => new(0, 0xffff_0000_0000UL | networkOrder);

    public static ClientKey FromAddress(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out int length);
        return length == 4
            ? FromIPv4(BinaryPrimitives.ReadUInt32BigEndian(bytes))
            : new(BinaryPrimitives.ReadUInt64BigEndian(bytes), BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]));
    }

    // Hash only selects the shard and chain. Equality always compares both words.
    public override int GetHashCode() => HashCode.Combine((uint)(High >> 32), (uint)High, (uint)(Low >> 32), (uint)Low);
}

public readonly record struct RateLimitDecision(
    bool IsAllowed, int Limit, int Remaining, long RetryAfterMs, long ResetAfterMs);

public interface IRateLimiter
{
    RateLimitDecision TryAcquire(ClientKey key);
}

public enum RateAlgorithm { Gcra, TokenBucket, SlidingWindow }

public sealed record RateLimitOptions
{
    public RateAlgorithm Algorithm { get; init; } = RateAlgorithm.Gcra;
    public int Limit { get; init; } = 10;
    public TimeSpan Period { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Immediate capacity. Zero selects Limit. The sliding counter uses Limit only.</summary>
    public int Burst { get; init; }
    public int ShardCount { get; init; } = 64;
    public int MaxKeysPerShard { get; init; } = 256;
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(2);

    public int Capacity => Algorithm == RateAlgorithm.SlidingWindow || Burst == 0 ? Limit : Burst;

    internal void Validate()
    {
        if (!Enum.IsDefined(Algorithm))
            throw new ArgumentOutOfRangeException(nameof(Algorithm));
        if (Limit is < 1 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(Limit));
        if (Burst is < 0 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(Burst));
        if (Period < TimeSpan.FromMilliseconds(1) || Period > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(Period));
        if (IdleTimeout <= TimeSpan.Zero || IdleTimeout > TimeSpan.FromDays(7))
            throw new ArgumentOutOfRangeException(nameof(IdleTimeout));
        if (!BitOperations.IsPow2(ShardCount) || ShardCount > 4096)
            throw new ArgumentOutOfRangeException(nameof(ShardCount));
        if (MaxKeysPerShard <= 0 || (long)MaxKeysPerShard * ShardCount > 4_194_304)
            throw new ArgumentOutOfRangeException(nameof(MaxKeysPerShard));
    }
}

internal readonly struct MonotonicClock(TimeProvider provider)
{
    private readonly long _origin = provider.GetTimestamp();
    public long Ticks => provider.GetElapsedTime(_origin, provider.GetTimestamp()).Ticks;
}
