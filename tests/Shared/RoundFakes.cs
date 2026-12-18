using Dispatch.Application;
using Dispatch.Domain;

namespace Dispatch.Tests.Shared;

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>Answers from a fixed matrix; <paramref name="before"/> runs first, to fail, wait or cancel.</summary>
internal sealed class StubTravelTimes(int[] travel, Func<CancellationToken, Task>? before = null) : ITravelTimeProvider
{
    public ValueTask FillTravelSecondsAsync(
        ReadOnlyMemory<GeoPoint> couriers,
        ReadOnlyMemory<GeoPoint> stores,
        Memory<int> travelSeconds,
        CancellationToken cancellationToken)
    {
        if (before is not null)
        {
            return new ValueTask(FillLaterAsync(travelSeconds, cancellationToken));
        }

        travel.CopyTo(travelSeconds);
        return ValueTask.CompletedTask;
    }

    private async Task FillLaterAsync(Memory<int> travelSeconds, CancellationToken cancellationToken)
    {
        await before!(cancellationToken);
        travel.CopyTo(travelSeconds);
    }
}
