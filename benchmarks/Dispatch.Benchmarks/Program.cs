using BenchmarkDotNet.Running;
using Dispatch.Benchmarks;

if (args is ["--check-allocation"])
{
    return AllocationCheck.Run();
}

BenchmarkSwitcher.FromAssembly(typeof(MatchingBenchmarks).Assembly).Run(args);
return 0;
