using Dispatch.Application;

namespace Dispatch.Simulator;

/// <summary>One scenario under both policies.</summary>
internal sealed record Pair(SimulationReport Greedy, SimulationReport Matching);

/// <summary>Runs several evenings under both policies. One evening alone can be luck.</summary>
internal static class Comparison
{
    public static async Task<Pair[]> RunAsync(Scenario scenario, int holdMinutes, int seeds, CancellationToken cancellationToken)
    {
        // Each run has its own engine and shares nothing, so they can go in parallel. Half of the
        // processors, to leave the computer usable.
        var reports = new SimulationReport[seeds * 2];
        await Parallel.ForAsync(
            0,
            reports.Length,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2),
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                Scenario evening = scenario with { Seed = scenario.Seed + (index / 2) };
                DispatchPolicy policy = index % 2 == 0 ? DispatchPolicy.Greedy : DispatchPolicy.Matching;
                reports[index] = await new Simulation(evening, new Rules(policy, holdMinutes)).RunAsync(token).ConfigureAwait(false);
            }).ConfigureAwait(false);

        return [.. Enumerable.Range(0, seeds).Select(seed => new Pair(reports[seed * 2], reports[(seed * 2) + 1]))];
    }
}
