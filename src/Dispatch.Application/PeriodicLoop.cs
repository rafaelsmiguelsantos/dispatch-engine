namespace Dispatch.Application;

/// <summary>Repeats a use case at a fixed interval until cancelled. A failure is reported and the loop goes on.</summary>
public static class PeriodicLoop
{
    public static async Task RunAsync(
        TimeSpan interval,
        TimeProvider clock,
        Func<CancellationToken, Task> action,
        Action<Exception> onFailure,
        CancellationToken cancellationToken)
    {
        // PeriodicTimer never overlaps ticks: if a run is late, missed ticks collapse into one.
        using var timer = new PeriodicTimer(interval, clock);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await action(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                onFailure(exception);
            }
        }
    }
}
