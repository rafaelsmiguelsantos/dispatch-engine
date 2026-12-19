using System.Text;
using Dispatch.Adapters.JsonLines;
using Dispatch.Application;
using Dispatch.Domain;
using Xunit;

namespace Dispatch.Adapters.Tests;

public sealed class JsonLinesTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        File.Delete(_path);
        File.Delete(_path + ".lock");
    }

    [Fact]
    public async Task Events_survive_the_round_trip_and_reopening_appends()
    {
        DispatchEvent[] events = [.. Enumerable.Range(1, 5).Select(id => NewEvent(id))];
        await PublishAsync(events[..3]);
        await PublishAsync(events[3..]);

        Assert.Equal(events, await ReadAsync());
        Assert.Equal(5, (await File.ReadAllLinesAsync(_path, Token)).Length);
    }

    [Fact]
    public async Task Repeated_event_is_read_once()
    {
        DispatchEvent item = NewEvent(1);
        DispatchEvent next = item with { Id = 2, Offer = item.Offer with { Status = OfferStatus.Accepted, Version = 2 } };
        await PublishAsync(item, next, item);

        Assert.Equal([item, next], await ReadAsync());
    }

    [Fact]
    public async Task Line_cut_short_by_a_crash_is_dropped_and_published_again()
    {
        DispatchEvent first = NewEvent(1);
        DispatchEvent second = NewEvent(2);
        await PublishAsync(first, second);
        byte[] content = await File.ReadAllBytesAsync(_path, Token);
        await File.WriteAllBytesAsync(_path, content[..^20], Token);

        await PublishAsync(second);

        Assert.Equal([first, second], await ReadAsync());
        Assert.Equal(content, await File.ReadAllBytesAsync(_path, Token));
    }

    [Fact]
    public async Task File_can_be_read_while_it_grows_but_has_a_single_writer()
    {
        await using var publisher = new JsonLinesEventPublisher(_path);
        await publisher.PublishAsync([NewEvent(1)], Token);

        using (var reader = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Assert.True(reader.Length > 0);
        }

        Assert.Throws<IOException>(() => new JsonLinesEventPublisher(_path));
    }

    [Fact]
    public async Task Full_file_gives_way_to_a_new_one_and_only_the_latest_are_kept()
    {
        string folder = Directory.CreateTempSubdirectory("dispatch").FullName;
        try
        {
            string path = Path.Combine(folder, "events.jsonl");
            string other = Path.Combine(folder, "events.notes.jsonl");
            await File.WriteAllTextAsync(other, "someone else's", Token);

            for (int run = 0; run < 2; run++) // the numbers go on after a restart
            {
                await using var publisher = new JsonLinesEventPublisher(path, new FileRotation(MaxFileBytes: 1, MaxFiles: 2));
                for (long id = 1; id <= 3; id++)
                {
                    await publisher.PublishAsync([NewEvent((run * 3) + id)], Token);
                }
            }

            Assert.Equal(
                ["events.000004.jsonl", "events.000005.jsonl", "events.jsonl", "events.jsonl.lock", "events.notes.jsonl"],
                Directory.EnumerateFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            Assert.Equal([4, 5, 6], (await ReadAsync(Path.Combine(folder, "events.000004.jsonl")))
                .Concat(await ReadAsync(Path.Combine(folder, "events.000005.jsonl")))
                .Concat(await ReadAsync(path))
                .Select(item => item.Id));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Reader_holding_the_file_delays_the_rotation_but_loses_nothing()
    {
        string folder = Directory.CreateTempSubdirectory("dispatch").FullName;
        try
        {
            string path = Path.Combine(folder, "events.jsonl");
            await using (var publisher = new JsonLinesEventPublisher(path, new FileRotation(MaxFileBytes: 1)))
            {
                await publisher.PublishAsync([NewEvent(1)], Token);
                await using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    await publisher.PublishAsync([NewEvent(2)], Token);
                }

                await publisher.PublishAsync([NewEvent(3)], Token);
            }

            List<long> ids = [];
            foreach (string file in Directory.EnumerateFiles(folder, "*.jsonl").Order(StringComparer.Ordinal))
            {
                ids.AddRange((await ReadAsync(file)).Select(item => item.Id));
            }

            Assert.Equal([1, 2, 3], ids);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("{\"id\":1}")]
    [InlineData("null")]
    [InlineData("nonsense")]
    public async Task Damaged_line_is_reported_with_its_number(string line)
    {
        await PublishAsync(NewEvent(1));
        await File.AppendAllTextAsync(_path, line + "\n", Encoding.UTF8, Token);

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(ReadAsync);
        Assert.Contains("line 2", error.Message, StringComparison.Ordinal);
    }

    private static DispatchEvent NewEvent(long id)
    {
        var now = new DateTimeOffset(2026, 1, 1, 20, 0, 0, TimeSpan.Zero);
        return new(id, new Offer(new OfferId(Guid.NewGuid()), new OrderId(id), new CourierId(7), now.AddSeconds(30)), now);
    }

    private async Task PublishAsync(params DispatchEvent[] events)
    {
        await using var publisher = new JsonLinesEventPublisher(_path);
        await publisher.PublishAsync(events, Token);
    }

    private Task<List<DispatchEvent>> ReadAsync() => ReadAsync(_path);

    private static async Task<List<DispatchEvent>> ReadAsync(string path)
    {
        List<DispatchEvent> events = [];
        await foreach (DispatchEvent item in JsonLinesEventReader.ReadAsync(path, Token))
        {
            events.Add(item);
        }

        return events;
    }
}
