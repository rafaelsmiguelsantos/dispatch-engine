using Xunit;

namespace Dispatch.Simulator.Tests;

public sealed class CommandTests : IDisposable
{
    private static readonly string[] Small = ["--couriers", "20", "--stores", "5", "--orders-per-hour", "60"];

    private readonly string _folder = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task Without_arguments_shows_the_article_numbers()
    {
        (int code, string output, _) = await RunAsync();

        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(0, code);
        Assert.Contains("comida esperando: 9 min | espera dos entregadores: 4 min", lines[0], StringComparison.Ordinal);
        Assert.Contains("comida esperando: 0 min | espera dos entregadores: 2 min", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Recording_is_reproduced_and_never_overwritten()
    {
        Assert.Equal(0, (await RunAsync(["record", _folder, .. Small])).Code);
        (int code, string output, _) = await RunAsync("replay", _folder);

        Assert.Equal(0, code);
        Assert.Contains("Gravação reproduzida", output, StringComparison.Ordinal);
        Assert.Contains("Greedy", output, StringComparison.Ordinal);
        Assert.Equal(2, (await RunAsync(["record", _folder, .. Small])).Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replay_points_to_the_first_event_that_differs(bool cutShort)
    {
        await RunAsync(["record", _folder, .. Small]);
        string path = Path.Combine(_folder, "events.jsonl");
        string[] lines = await File.ReadAllLinesAsync(path, TestContext.Current.CancellationToken);
        lines[9] = lines[9].Replace("\"courierId\":", "\"courierId\":1", StringComparison.Ordinal);
        await File.WriteAllLinesAsync(path, cutShort ? lines[..9] : lines, TestContext.Current.CancellationToken);

        (int code, string output, _) = await RunAsync("replay", _folder);

        Assert.Equal(1, code);
        Assert.Contains("no evento 10:", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Comparison_writes_two_rows_per_load()
    {
        (int code, string output, _) = await RunAsync(
            "compare", "--couriers", "20", "--stores", "5", "--loads", "40,80", "--seeds", "2", "--minutes", "30");

        Assert.Equal(0, code);
        Assert.Equal(4, output.Split('\n').Count(line => line.Contains(" | Guloso | ", StringComparison.Ordinal) || line.Contains(" | Matching | ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("dance")]
    [InlineData("compare", "--seeds")]
    [InlineData("compare", "--seeds", "0")]
    [InlineData("compare", "--seeds", "many")]
    [InlineData("compare", "--sedes", "3")]
    [InlineData("compare", "--couriers", "0")]
    [InlineData("compare", "--loads", "999999")]
    [InlineData("replay", "no-such-folder")]
    public async Task Wrong_usage_is_explained(params string[] args)
    {
        (int code, _, string errors) = await RunAsync(args);

        Assert.Equal(2, code);
        Assert.NotEmpty(errors);
    }

    private static async Task<(int Code, string Output, string Errors)> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        int code = await Commands.RunAsync(args, output, errors, TestContext.Current.CancellationToken);
        return (code, output.ToString(), errors.ToString());
    }
}
