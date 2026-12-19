using System.Reflection;
using BenchmarkDotNet.Running;
using Dispatch.Domain;

namespace Dispatch.Benchmarks;

/// <summary>
/// Runs every benchmark a few times and fails if any of them allocates: "0 B" stops being a claim in
/// the README and starts breaking the build. It counts the bytes of its own thread, because
/// BenchmarkDotNet counts the whole process, where the runtime itself allocates now and then.
/// </summary>
internal static class AllocationCheck
{
    private const int WarmUpCalls = 10;
    private const int MeasuredCalls = 20;

    /// <summary>Returns the process exit code.</summary>
    public static int Run()
    {
        bool passed = true;
        foreach (Type type in new[] { typeof(MatchingBenchmarks), typeof(RoundBenchmarks) })
        {
            foreach (BenchmarkCase benchmark in BenchmarkConverter.TypeToBenchmarks(type).BenchmarksCases)
            {
                long bytes = Measure(benchmark);
                passed &= bytes == 0;
                Console.WriteLine($"{bytes,10} B in {MeasuredCalls} calls  {benchmark.Descriptor.WorkloadMethod.Name} {benchmark.Parameters.DisplayInfo}");
            }
        }

        Console.WriteLine(passed ? "Nothing allocates." : "FAILED: something allocates.");
        return passed ? 0 : 1;
    }

    private static long Measure(BenchmarkCase benchmark)
    {
        object instance = Activator.CreateInstance(benchmark.Descriptor.Type)!;
        foreach (var parameter in benchmark.Parameters.Items)
        {
            benchmark.Descriptor.Type.GetProperty(parameter.Name)!.SetValue(instance, parameter.Value);
        }

        benchmark.Descriptor.GlobalSetupMethod?.Invoke(instance, null);
        Action call = ToAction(benchmark.Descriptor.WorkloadMethod, instance);
        Repeat(call, WarmUpCalls);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Repeat(call, MeasuredCalls);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static void Repeat(Action call, int times)
    {
        for (int i = 0; i < times; i++)
        {
            call();
        }
    }

    // Typed delegates: calling through reflection would box the result and count as an allocation.
    private static Action ToAction(MethodInfo method, object instance)
    {
        if (method.ReturnType == typeof(int))
        {
            Func<int> run = method.CreateDelegate<Func<int>>(instance);
            return () => run();
        }

        if (method.ReturnType == typeof(ValueTask))
        {
            Func<ValueTask> run = method.CreateDelegate<Func<ValueTask>>(instance);
            return () => Finish(run());
        }

        if (method.ReturnType == typeof(ValueTask<AssignmentSummary>))
        {
            Func<ValueTask<AssignmentSummary>> run = method.CreateDelegate<Func<ValueTask<AssignmentSummary>>>(instance);
            return () => Finish(run());
        }

        throw new NotSupportedException($"{method.Name} returns {method.ReturnType}: add it here.");
    }

    private static void Finish(ValueTask pending)
    {
        EnsureSynchronous(pending.IsCompleted);
        pending.GetAwaiter().GetResult();
    }

    private static void Finish(ValueTask<AssignmentSummary> pending)
    {
        EnsureSynchronous(pending.IsCompleted);
        pending.GetAwaiter().GetResult();
    }

    private static void EnsureSynchronous(bool completed)
    {
        if (!completed)
        {
            throw new InvalidOperationException("The work left this thread, so its allocation cannot be counted.");
        }
    }
}
