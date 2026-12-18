using System.Threading.Channels;
using Dispatch.Domain;

namespace Dispatch.Application;

/// <summary>
/// Absorbs the stream of positions. Many producers write to a bounded queue and a single consumer
/// applies the updates in order. When the queue is full producers wait, so memory stays bounded and
/// the pressure goes back to whoever is sending.
/// </summary>
public sealed class PositionIngestion
{
    private readonly IPositionStore _positions;
    private readonly Channel<PositionUpdate> _queue;

    public PositionIngestion(IPositionStore positions, int capacity)
    {
        _positions = positions;
        _queue = Channel.CreateBounded<PositionUpdate>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
    }

    /// <summary>Updates queued and not applied yet. Never above the capacity.</summary>
    public int Pending => _queue.Reader.Count;

    /// <summary>Queues an update, waiting for room if needed.</summary>
    public ValueTask EnqueueAsync(PositionUpdate update, CancellationToken cancellationToken) =>
        _queue.Writer.WriteAsync(update, cancellationToken);

    /// <summary>Queues an update only if there is room right now.</summary>
    public bool TryEnqueue(PositionUpdate update) => _queue.Writer.TryWrite(update);

    /// <summary>The single consumer. Call it once; it runs until cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (await _queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (!cancellationToken.IsCancellationRequested && _queue.Reader.TryRead(out PositionUpdate update))
            {
                _positions.Apply(update);
            }
        }
    }
}
