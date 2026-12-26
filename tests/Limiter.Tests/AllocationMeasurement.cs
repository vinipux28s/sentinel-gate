namespace Limiter.Tests;

internal static class AllocationMeasurement
{
    internal static Task Run(Action measure) =>
        Task.Factory.StartNew(measure, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // Retire any open TLAB on the worker thread before reading the baseline counter.
    // Under Server GC, an external collection retiring an open TLAB attributes its
    // unused tail (up to 8 KiB) to GC.GetAllocatedBytesForCurrentThread().
    internal static long Start()
    {
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        return GC.GetAllocatedBytesForCurrentThread();
    }
}
