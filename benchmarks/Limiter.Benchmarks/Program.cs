using BenchmarkDotNet.Running;
using Limiter.Benchmarks;

var cpu = OperatingSystem.IsLinux() ? File.ReadLines("/proc/cpuinfo").FirstOrDefault(line => line.StartsWith("model name") || line.StartsWith("CPU part")) : null;
var affinity = OperatingSystem.IsLinux() ? File.ReadLines("/proc/self/status").First(line => line.StartsWith("Cpus_allowed:")) : "unknown";
Console.Error.WriteLine($"{cpu ?? "CPU unknown"} {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} CPUs={Environment.ProcessorCount} {affinity}");
if (Environment.ProcessorCount < 2) Console.Error.WriteLine("Warning: contention measurements have fewer than two logical CPUs.");

if (args is ["--returns"])
    ReturningClients.Report();
else if (args is ["--ecosystem-churn"])
    EcosystemChurn.Report();
else if (args is ["--profile"])
    MemoryProfile.Run();
else if (args is ["--profile", var capacity])
    MemoryProfile.Run(int.Parse(capacity, System.Globalization.CultureInfo.InvariantCulture));
else
    BenchmarkSwitcher.FromAssembly(typeof(HotPath).Assembly).Run(args);
