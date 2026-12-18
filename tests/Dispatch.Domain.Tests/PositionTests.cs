using Xunit;

namespace Dispatch.Domain.Tests;

public sealed class PositionTests
{
    private static readonly DateTimeOffset Noon = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1, 11, 0, true)] // same session, next reading
    [InlineData(1, 10, 5, false)] // same session, repeated
    [InlineData(1, 9, 5, false)] // same session, arrived late, even with a newer clock
    [InlineData(2, 1, 1, true)] // new session restarts the sequence
    [InlineData(2, 99, -1, false)] // leftover of another session
    public void Newer_reading_wins(long session, long sequence, int secondsLater, bool expected)
    {
        var update = new PositionUpdate(new CourierId(7), session, sequence, default, Noon.AddSeconds(secondsLater));

        Assert.Equal(expected, update.Supersedes(knownSession: 1, knownSequence: 10, knownMeasuredAt: Noon));
    }

    [Theory]
    [InlineData(-23.55, -46.63, true)]
    [InlineData(90.1, 0, false)]
    [InlineData(0, -180.1, false)]
    [InlineData(double.NaN, 0, false)]
    public void Coordinates_are_checked(double latitude, double longitude, bool expected) =>
        Assert.Equal(expected, new GeoPoint(latitude, longitude).IsValid);
}
