using BenchmarkDotNet.Running;
using Dispatch.Benchmarks;

BenchmarkSwitcher.FromAssembly(typeof(MatchingBenchmarks).Assembly).Run(args);
