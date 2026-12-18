using System.Text.Json;
using System.Text.Json.Serialization;
using Dispatch.Adapters.JsonLines;
using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Simulator;

/// <summary>
/// A run kept in a folder: the scenario that produced it and the events that came out. Changing a
/// rule is only meaningful once the known run can be reproduced to the last event.
/// </summary>
internal static class Recording
{
    private const string ScenarioFile = "scenario.json";
    private const string EventsFile = "events.jsonl";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() },
    };

    public static async Task<SimulationReport> RecordAsync(
        string folder, Scenario scenario, Rules rules, CancellationToken cancellationToken)
    {
        string events = Path.Combine(folder, EventsFile);
        if (File.Exists(events))
        {
            throw new ArgumentException($"{folder} already has a recording.");
        }

        scenario.Validate();
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(
            Path.Combine(folder, ScenarioFile),
            JsonSerializer.Serialize(new RecordedRun(rules, scenario), Json),
            cancellationToken).ConfigureAwait(false);

        // In memory first, then in a single write: waiting for the disk at every second simulated
        // would take longer than the simulation.
        var run = new CollectingPublisher();
        SimulationReport report = await new Simulation(scenario, rules, run).RunAsync(cancellationToken).ConfigureAwait(false);
        await using var file = new JsonLinesEventPublisher(events);
        await file.PublishAsync(run.Events, cancellationToken).ConfigureAwait(false);
        return report;
    }

    /// <summary>Runs the recorded scenario again and compares event by event.</summary>
    public static async Task<Replay> ReplayAsync(string folder, CancellationToken cancellationToken)
    {
        string text = await File.ReadAllTextAsync(Path.Combine(folder, ScenarioFile), cancellationToken).ConfigureAwait(false);
        RecordedRun recorded = JsonSerializer.Deserialize<RecordedRun>(text, Json)
            ?? throw new InvalidDataException($"{folder} has no scenario.");

        var run = new CollectingPublisher();
        SimulationReport report = await new Simulation(recorded.Scenario, recorded.Rules, run)
            .RunAsync(cancellationToken)
            .ConfigureAwait(false);

        int position = 0;
        await foreach (DispatchEvent expected in JsonLinesEventReader
            .ReadAsync(Path.Combine(folder, EventsFile), cancellationToken)
            .ConfigureAwait(false))
        {
            DispatchEvent? actual = position < run.Events.Count ? run.Events[position] : null;
            if (actual is null || Comparable(actual.Value) != Comparable(expected))
            {
                return new Replay(recorded.Scenario, recorded.Rules, report, new Difference(position + 1, expected, actual));
            }

            position++;
        }

        Difference? extra = position < run.Events.Count ? new Difference(position + 1, null, run.Events[position]) : null;
        return new Replay(recorded.Scenario, recorded.Rules, report, extra);
    }

    /// <summary>Offer ids are random on purpose. Everything else has to match.</summary>
    private static DispatchEvent Comparable(DispatchEvent item) => item with { Offer = item.Offer with { Id = default } };

    private sealed record RecordedRun(Rules Rules, Scenario Scenario);

    private sealed class CollectingPublisher : IEventPublisher
    {
        public List<DispatchEvent> Events { get; } = [];

        public ValueTask PublishAsync(IReadOnlyList<DispatchEvent> events, CancellationToken cancellationToken)
        {
            Events.AddRange(events);
            return ValueTask.CompletedTask;
        }
    }
}

/// <param name="Scenario">The recorded scenario.</param>
/// <param name="Rules">The recorded rules.</param>
/// <param name="Report">The result of the new run.</param>
/// <param name="Difference">The first event that did not match, or null if the run was reproduced.</param>
internal sealed record Replay(Scenario Scenario, Rules Rules, SimulationReport Report, Difference? Difference);

/// <summary>One side is null when that run ended first.</summary>
internal sealed record Difference(int Position, DispatchEvent? Expected, DispatchEvent? Actual);
