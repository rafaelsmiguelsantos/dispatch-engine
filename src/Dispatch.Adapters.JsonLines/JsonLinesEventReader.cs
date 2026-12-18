using System.Runtime.CompilerServices;
using System.Text.Json;
using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Adapters.JsonLines;

/// <summary>Reads the file back, skipping repetitions: publishing is "at least once".</summary>
public static class JsonLinesEventReader
{
    public static async IAsyncEnumerable<DispatchEvent> ReadAsync(
        string path, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        HashSet<(OfferId, int)> seen = [];
        int number = 0;
        await foreach (string line in File.ReadLinesAsync(path, cancellationToken).ConfigureAwait(false))
        {
            number++;
            DispatchEvent item = Parse(line, path, number);
            if (seen.Add((item.Offer.Id, item.Offer.Version)))
            {
                yield return item;
            }
        }
    }

    private static DispatchEvent Parse(string line, string path, int number)
    {
        try
        {
            EventLine parsed = JsonSerializer.Deserialize<EventLine>(line, EventLine.Json)
                ?? throw new JsonException("The line is null.");
            return parsed.ToEvent();
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"{path}, line {number}: not an event.", exception);
        }
    }
}
