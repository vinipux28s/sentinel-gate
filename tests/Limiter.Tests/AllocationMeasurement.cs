namespace Limiter.Tests;

internal static class AllocationMeasurement
{
    internal static Task Run(Action measure) =>
        Task.Factory.StartNew(measure, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
