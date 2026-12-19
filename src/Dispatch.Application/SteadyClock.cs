namespace Dispatch.Application;

/// <summary>
/// Follows the system clock without ever jumping. Deadlines and the age of positions are differences of
/// time: if the system clock leaps half a minute, every offer expires and every courier disappears at
/// once. This one advances with the monotonic counter of the machine and corrects the difference little
/// by little, as NTP daemons do, so it never goes back and an hour always lasts about an hour.
/// </summary>
/// <param name="inner">The system clock and its monotonic counter.</param>
/// <param name="maxCorrection">
/// Largest correction, as a share of the time elapsed. At 0.05 a clock 30 s off is fixed in 10 minutes.
/// </param>
public sealed class SteadyClock(TimeProvider inner, double maxCorrection = 0.05) : TimeProvider
{
    private readonly Lock _gate = new();
    private DateTimeOffset _now = inner.GetUtcNow();
    private long _readAt = inner.GetTimestamp();

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    /// <summary>
    /// How far ahead of this clock the system clock is. Anything but a few milliseconds means that the
    /// system clock jumped.
    /// </summary>
    public TimeSpan Drift => inner.GetUtcNow() - GetUtcNow();

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            DateTimeOffset system = inner.GetUtcNow();
            long readAt = inner.GetTimestamp();
            TimeSpan elapsed = inner.GetElapsedTime(_readAt, readAt);
            DateTimeOffset expected = _now + elapsed;

            TimeSpan limit = elapsed * maxCorrection;
            TimeSpan difference = system - expected;
            TimeSpan correction = difference > limit ? limit : difference < -limit ? -limit : difference;

            (_now, _readAt) = (expected + correction, readAt);
            return _now;
        }
    }

    public override long GetTimestamp() => inner.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        inner.CreateTimer(callback, state, dueTime, period);
}
