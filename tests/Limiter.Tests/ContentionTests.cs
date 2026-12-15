using Limiter.Core;

namespace Limiter.Tests;

internal static class Contention
{
    internal static async Task Run(Action<int> body, int workers = 64)
    {
        using var start = new Barrier(workers);
        var tasks = new Task[workers];
        for (int i = 0; i < tasks.Length; i++)
        {
            int id = i;
            tasks[i] = Task.Factory.StartNew(() =>
            {
                if (!start.SignalAndWait(TimeSpan.FromSeconds(30))) throw new TimeoutException("Worker barrier");
                body(id);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromMinutes(1));
    }
}

public sealed class ContentionTests
{
    [Theory]
    [InlineData(RateAlgorithm.Gcra, 1)]
    [InlineData(RateAlgorithm.TokenBucket, 1)]
    [InlineData(RateAlgorithm.SlidingWindow, 1)]
    [InlineData(RateAlgorithm.Gcra, 256)]
    [InlineData(RateAlgorithm.TokenBucket, 256)]
    [InlineData(RateAlgorithm.SlidingWindow, 256)]
    public async Task SixtyFourThreadsShareExactlyOneQuotaPerKey(RateAlgorithm algorithm, int keys)
    {
        const int limit = 257;
        var accepted = new int[keys];
        var limiter = new RateLimiter(new() { Algorithm = algorithm, Limit = limit }, new ManualClock());
        await Contention.Run(id =>
        {
            for (int i = 0; i < 8192; i++)
            {
                int index = (i + id) % keys;
                if (limiter.TryAcquire(ClientKey.FromIPv4((uint)index)).IsAllowed)
                    Interlocked.Increment(ref accepted[index]);
            }
        });
        Assert.All(accepted, count => Assert.Equal(limit, count));
        Assert.Equal(keys, limiter.ResidentKeys);
    }

    [Fact]
    public async Task ConcurrentEvictionsCannotAliasUnrelatedKeysOrBreakTheCap()
    {
        var limiter = new RateLimiter(new() { ShardCount = 4, MaxKeysPerShard = 4, Limit = 1 }, new ManualClock());
        int duplicates = 0;
        await Contention.Run(id =>
        {
            for (int i = 0; i < 2000; i++)
            {
                var key = new ClientKey((ulong)id, (uint)i);
                if (!limiter.TryAcquire(key).IsAllowed) Interlocked.Increment(ref duplicates);
            }
        });
        Assert.Equal(0, duplicates);
        Assert.Equal(16, limiter.ResidentKeys);
    }
}
