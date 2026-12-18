namespace Dispatch.Domain;

public readonly record struct CourierId(long Value);

/// <summary>
/// One position reading. The sequence restarts whenever the courier's app opens a new session,
/// so it only orders readings of the same session; across sessions the measurement time decides.
/// </summary>
public readonly record struct PositionUpdate(
    CourierId Courier,
    long Session,
    long Sequence,
    GeoPoint Position,
    DateTimeOffset MeasuredAt)
{
    /// <summary>True when this reading is newer than the one already known for the same courier.</summary>
    public bool Supersedes(long knownSession, long knownSequence, DateTimeOffset knownMeasuredAt) =>
        Session == knownSession ? Sequence > knownSequence : MeasuredAt > knownMeasuredAt;
}
