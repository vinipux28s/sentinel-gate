using BenchmarkDotNet.Running;
using Limiter.Benchmarks;

if (args is ["--profile"])
    MemoryProfile.Run();
else if (args is ["--profile", var capacity])
    MemoryProfile.Run(int.Parse(capacity, System.Globalization.CultureInfo.InvariantCulture));
else
    BenchmarkSwitcher.FromAssembly(typeof(HotPath).Assembly).Run(args);
