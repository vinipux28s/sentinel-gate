using System.Numerics;
using System.Runtime.InteropServices;

namespace Limiter.Core;

// Keep neighboring hot keys on distinct cache lines. A slot never escapes its shard.
[StructLayout(LayoutKind.Sequential, Size = 64)]
internal struct KeySlot
{
    internal ClientKey Key;
    internal long State;
    internal long LastSeen;
    internal int Pins;
    internal int Referenced;
    internal int Next;
    internal int Bucket;

    // -1 reserves a slot for replacement. No state can be recycled under a reader.
    internal bool TryPin()
    {
        int pins = Volatile.Read(ref Pins);
        while (pins >= 0)
        {
            int observed = Interlocked.CompareExchange(ref Pins, pins + 1, pins);
            if (observed == pins) return true;
            pins = observed;
        }
        return false;
    }

    internal bool Reserve() => Interlocked.CompareExchange(ref Pins, -1, 0) == 0;

    internal void Touch(long now)
    {
        long seen = Volatile.Read(ref LastSeen);
        while (now > seen)
        {
            long observed = Interlocked.CompareExchange(ref LastSeen, now, seen);
            if (observed == seen) break;
            seen = observed;
        }
        if (Volatile.Read(ref Referenced) == 0)
            Volatile.Write(ref Referenced, 1);
    }
}

/// <summary>
/// Preallocated, separate-chaining hash table. Only structural changes take the shard's
/// writer lock. Resident keys are pinned independently and decided by CAS.
/// </summary>
internal sealed class KeyShard
{
    private readonly Lock _writer = new();
    private readonly int[] _heads;
    private readonly KeySlot[] _slots;
    private readonly long _ttl;
    private int _count;
    private int _hand;
    private long _earliestExpiry = long.MaxValue;

    internal KeyShard(int capacity, long ttl)
    {
        _ttl = ttl;
        _heads = new int[BitOperations.RoundUpToPowerOf2((uint)capacity)];
        Array.Fill(_heads, -1);
        _slots = new KeySlot[capacity];
    }

    internal int Count => Volatile.Read(ref _count);

    internal int CountActive(long now)
    {
        int active = 0;
        int count = Count;
        for (int i = 0; i < count; i++)
            if (now - Volatile.Read(ref _slots[i].LastSeen) < _ttl) active++;
        return active;
    }

    internal RateLimitDecision Acquire(ClientKey key, uint hash, RateLimiter owner)
    {
        int bucket = (int)(hash & (uint)(_heads.Length - 1));
        int index = Volatile.Read(ref _heads[bucket]);
        // A concurrent unlink/relink can change the chain mid-walk. Bound traversal
        // and recheck under the writer lock on a miss, including the first insertion.
        for (int left = _slots.Length; index != -1 && left > 0; left--)
        {
            ref KeySlot slot = ref _slots[index];
            if (slot.TryPin())
            {
                try
                {
                    if (slot.Key == key)
                    {
                        // Only sample the clock once on a hit. Read the state first so
                        // this timestamp can never predate the observed refill anchor.
                        long state = Volatile.Read(ref slot.State);
                        long now = owner.Now;
                        if (now - Volatile.Read(ref slot.LastSeen) < _ttl)
                            return owner.Decide(ref slot, state, now);
                    }
                }
                finally { Interlocked.Decrement(ref slot.Pins); }
            }
            index = Volatile.Read(ref slot.Next);
        }

        ref KeySlot inserted = ref _slots[InsertOrPin(key, bucket, owner)];
        try { return owner.Decide(ref inserted, Volatile.Read(ref inserted.State), owner.Now); }
        finally { Interlocked.Decrement(ref inserted.Pins); }
    }

    private int InsertOrPin(ClientKey key, int bucket, RateLimiter owner)
    {
        SpinWait retry = default;
        while (true)
        {
            lock (_writer)
            {
                long now = owner.Now;
                int index = _heads[bucket];
                while (index >= 0 && _slots[index].Key != key) index = _slots[index].Next;

                if (index >= 0)
                {
                    ref KeySlot match = ref _slots[index];
                    if (now - Volatile.Read(ref match.LastSeen) < _ttl)
                    {
                        Interlocked.Increment(ref match.Pins);
                        match.Touch(now);
                        return index;
                    }
                    if (match.Reserve())
                    {
                        // A reader may have renewed the slot just before our reservation.
                        if (now - match.LastSeen >= _ttl)
                            match.State = owner.InitialState(now);
                        match.Touch(now);
                        Volatile.Write(ref match.Pins, 1);
                        return index;
                    }
                }
                else
                {
                    bool growing = _count < _slots.Length;
                    index = growing ? _count : ReserveVictim(now);
                    if (index >= 0)
                    {
                        ref KeySlot slot = ref _slots[index];
                        if (!growing) Unlink(index, slot.Bucket);
                        slot.Key = key;
                        slot.Bucket = bucket;
                        slot.State = owner.InitialState(now);
                        slot.LastSeen = now;
                        slot.Referenced = 1;
                        Volatile.Write(ref slot.Next, _heads[bucket]);
                        Volatile.Write(ref slot.Pins, 1);
                        Volatile.Write(ref _heads[bucket], index);
                        if (growing) Volatile.Write(ref _count, _count + 1);
                        _earliestExpiry = Math.Min(_earliestExpiry, now + _ttl);
                        return index;
                    }
                }
            }
            // All candidates in use. Let readers finish without blocking other misses.
            retry.SpinOnce();
        }
    }

    private int ReserveVictim(long now)
    {
        if (now >= _earliestExpiry)
        {
            long earliest = long.MaxValue;
            for (int i = 0; i < _slots.Length; i++)
            {
                int index = AdvanceHand();
                ref KeySlot slot = ref _slots[index];
                long expiry = Volatile.Read(ref slot.LastSeen) + _ttl;
                if (expiry <= now && slot.Reserve())
                {
                    expiry = slot.LastSeen + _ttl;
                    if (expiry <= now) return index;
                    Volatile.Write(ref slot.Pins, 0);
                }
                earliest = Math.Min(earliest, expiry);
            }
            // Hits can only push expiration later. Skip the scan until this lower bound.
            _earliestExpiry = earliest;
        }

        for (int i = 0; i < _slots.Length * 2; i++)
        {
            int index = AdvanceHand();
            ref KeySlot slot = ref _slots[index];
            if (Interlocked.Exchange(ref slot.Referenced, 0) == 0 && slot.Reserve())
                return index;
        }
        return -1;
    }

    private int AdvanceHand()
    {
        int index = _hand;
        if (++_hand == _slots.Length) _hand = 0;
        return index;
    }

    private void Unlink(int index, int bucket)
    {
        ref int link = ref _heads[bucket];
        while (link != index) link = ref _slots[link].Next;
        Volatile.Write(ref link, _slots[index].Next);
    }
}
