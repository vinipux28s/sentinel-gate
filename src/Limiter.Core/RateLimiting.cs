using System.Buffers.Binary;
using System.Net;
using System.Numerics;

namespace Limiter.Core;

/// <summary>Full 128-bit identity. IPv4 uses the IPv4-mapped IPv6 address space.</summary>
/// <param name="High">Most significant 64 address bits.</param>
/// <param name="Low">Least significant 64 address bits.</param>
public readonly record struct ClientKey(ulong High, ulong Low)
{
    /// <summary>Maps an IPv4 number (most significant octet first) to a client key.</summary>
    public static ClientKey FromIPv4(uint networkOrder) => new(0, 0xffff_0000_0000UL | networkOrder);

    /// <summary>Converts an IPv4 or IPv6 address to a key, ignoring the IPv6 scope ID.</summary>
    public static ClientKey FromAddress(IPAddress address) => FromAddress(address, 128);

    /// <summary>
    /// Converts an IPv4 or IPv6 address to a key, masking non-IPv4-mapped IPv6 addresses to the
    /// leading <paramref name="ipv6PrefixLength"/> bits (0–128) and ignoring the IPv6 scope ID.
    /// </summary>
    public static ClientKey FromAddress(IPAddress address, int ipv6PrefixLength)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (ipv6PrefixLength is < 0 or > 128)
            throw new ArgumentOutOfRangeException(nameof(ipv6PrefixLength));

        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out int length);
        if (length == 4)
            return FromIPv4(BinaryPrimitives.ReadUInt32BigEndian(bytes));

        ulong high = BinaryPrimitives.ReadUInt64BigEndian(bytes);
        ulong low = BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]);
        if (high == 0 && (low >> 32) == 0xffffUL)
            return new(0, low);

        if (ipv6PrefixLength == 128) return new(high, low);
        if (ipv6PrefixLength == 0) return default;
        if (ipv6PrefixLength == 64) return new(high, 0);
        if (ipv6PrefixLength < 64)
            return new(high & (~0UL << (64 - ipv6PrefixLength)), 0);
        return new(high, low & (~0UL << (128 - ipv6PrefixLength)));
    }

    // Hash only selects the shard and chain. Equality always compares both words.
    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine((uint)(High >> 32), (uint)High, (uint)(Low >> 32), (uint)Low);
}

/// <summary>Quota snapshot after one admission attempt.</summary>
/// <param name="IsAllowed">Whether the request consumed a permit.</param>
/// <param name="Limit">Immediate capacity, including any burst override.</param>
/// <param name="Remaining">Additional permits available immediately.</param>
/// <param name="RetryAfterMs">Milliseconds until another attempt can succeed, or zero on admission.</param>
/// <param name="ResetAfterMs">Milliseconds until full quota returns without further requests.</param>
public readonly record struct RateLimitDecision(
    bool IsAllowed, int Limit, int Remaining, long RetryAfterMs, long ResetAfterMs);

/// <summary>Controls admission independently for each client key.</summary>
public interface IRateLimiter
{
    /// <summary>Attempts to spend one permit without waiting for quota to replenish.</summary>
    RateLimitDecision TryAcquire(ClientKey key);
}

/// <summary>Method used to enforce the per-key quota.</summary>
public enum RateAlgorithm
{
    /// <summary>Generic cell rate algorithm with burst tolerance.</summary>
    Gcra,
    /// <summary>Spend whole tokens replenished at a fixed rate.</summary>
    TokenBucket,
    /// <summary>Combine the current count with a weighted previous window.</summary>
    SlidingWindow
}

/// <summary>Configures the per-client quota and bounded key store.</summary>
public sealed record RateLimitOptions
{
    /// <summary>Selects the admission algorithm. Defaults to GCRA.</summary>
    public RateAlgorithm Algorithm { get; init; } = RateAlgorithm.Gcra;
    /// <summary>Requests per period, from 1 through 65,535.</summary>
    public int Limit { get; init; } = 10;
    /// <summary>Quota interval, from one millisecond through one day.</summary>
    public TimeSpan Period { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Immediate capacity. Zero selects Limit. The sliding counter uses Limit only.</summary>
    public int Burst { get; init; }
    /// <summary>Number of independent key tables. Must be a power of two through 4,096.</summary>
    public int ShardCount { get; init; } = 64;
    /// <summary>Slots per table (default 1,024). Total slots across all tables cannot exceed 4,194,304.</summary>
    public int MaxKeysPerShard { get; init; } = 1024;
    /// <summary>Inactivity after which a key loses its quota history, at most seven days.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Maximum immediate admissions for a fresh key.</summary>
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
    public long Ticks => Math.Max(0L, provider.GetElapsedTime(_origin, provider.GetTimestamp()).Ticks);
}
