using System.Text.Json;
using Dispatch.Application;

namespace Dispatch.Adapters.JsonLines;

/// <summary>
/// Appends events to a file, one JSON object per line. Nothing written is ever changed. Other
/// processes can read the file while it grows, but only one can write to it.
/// </summary>
public sealed class JsonLinesEventPublisher : IEventPublisher, IAsyncDisposable
{
    private readonly FileStream _lock;
    private readonly FileStream _file;

    public JsonLinesEventPublisher(string path)
    {
        // A file of its own says who is writing: on Linux only FileShare.None keeps others out, and on
        // the events file it would keep the readers out too. It stays behind, empty.
        _lock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            _file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            DropUnfinishedLine(_file);
        }
        catch
        {
            _file?.Dispose();
            _lock.Dispose();
            throw;
        }
    }

    public async ValueTask PublishAsync(IReadOnlyList<DispatchEvent> events, CancellationToken cancellationToken)
    {
        // The whole batch goes out in one write. It returns only after reaching the disk, because the
        // outbox forgets these events right after. The buffer lives as long as the batch.
        using var batch = new MemoryStream();
        foreach (DispatchEvent item in events)
        {
            JsonSerializer.Serialize(batch, EventLine.From(item), EventLine.Json);
            batch.WriteByte((byte)'\n');
        }

        long end = _file.Length;
        try
        {
            await _file.WriteAsync(batch.GetBuffer().AsMemory(0, (int)batch.Length), cancellationToken).ConfigureAwait(false);
            _file.Flush(flushToDisk: true);
        }
        catch
        {
            // The batch will come again: without this, half of it would stay in the middle of the file.
            _file.SetLength(end);
            _file.Position = end;
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _file.DisposeAsync().ConfigureAwait(false);
        await _lock.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// A crash can leave the last line cut short. It was never confirmed to the outbox, so it will be
    /// published again: dropping the piece loses nothing.
    /// </summary>
    private static void DropUnfinishedLine(FileStream file)
    {
        long end = file.Length;
        while (end > 0)
        {
            file.Position = end - 1;
            if (file.ReadByte() == '\n')
            {
                break;
            }

            end--;
        }

        file.SetLength(end);
        file.Position = end;
    }
}
