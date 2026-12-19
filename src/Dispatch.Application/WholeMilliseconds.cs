namespace Dispatch.Application;

internal static class WholeMilliseconds
{
    /// <summary>
    /// Databases keep less precision than .NET. Without this, what comes back would look different
    /// from what was sent.
    /// </summary>
    public static DateTimeOffset ToWholeMilliseconds(this DateTimeOffset time) =>
        time.AddTicks(-(time.Ticks % TimeSpan.TicksPerMillisecond));
}
