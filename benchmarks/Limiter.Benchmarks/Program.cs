using BenchmarkDotNet.Running;
using Limiter.Benchmarks;

if (args is ["--profile"])
    MemoryProfile.Run();
else
    BenchmarkSwitcher.FromAssembly(typeof(HotPath).Assembly).Run(args);
