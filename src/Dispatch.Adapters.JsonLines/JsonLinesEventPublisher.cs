using System.Globalization;
using System.Text.Json;
using Dispatch.Application;

namespace Dispatch.Adapters.JsonLines;

/// <summary>When the file is put aside for a new one, and how many old ones are kept.</summary>
/// <param name="MaxFileBytes">Size that closes a file. It can be exceeded by one batch.</param>
/// <param name="MaxFiles">Closed files kept. The oldest is deleted to make room.</param>
public sealed record FileRotation(long MaxFileBytes = 100 * 1024 * 1024, int MaxFiles = 10);

/// <summary>
/// Appends events to a file, one JSON object per line. Nothing written is ever changed. Other
/// processes can read the file while it grows, but only one can write to it.
/// </summary>
/// <remarks>
/// With a rotation, "events.jsonl" is always the current file and the closed ones become
/// "events.000001.jsonl", "events.000002.jsonl" and so on. Without one, the file grows forever.
/// </remarks>
public sealed class JsonLinesEventPublisher : IEventPublisher, IAsyncDisposable
{
    private readonly FileStream _lock;
    private readonly string _path;
    private readonly FileRotation? _rotation;
    private FileStream _file;

    public JsonLinesEventPublisher(string path, FileRotation? rotation = null)
    {
        (_path, _rotation) = (Path.GetFullPath(path), rotation);

        // A file of its own says who is writing: on Linux only FileShare.None keeps others out, and on
        // the events file it would keep the readers out too. It stays behind, empty.
        _lock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            _file = Open(_path);
        }
        catch
        {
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

        if (!_file.CanWrite)
        {
            _file = Open(_path); // somebody took the file in the middle of the last rotation
        }

        if (_rotation is not null && _file.Length >= _rotation.MaxFileBytes)
        {
            Rotate(_rotation);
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

    private static FileStream Open(string path)
    {
        var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            DropUnfinishedLine(file);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Numbers instead of dates: the order does not depend on the clock. On Windows a file somebody is
    /// reading cannot be renamed. Then the same file goes on, and the next batch tries again.
    /// </summary>
    private void Rotate(FileRotation rotation)
    {
        SortedDictionary<int, string> closed = FindClosed();
        int next = closed.Count == 0 ? 1 : closed.Keys.Max() + 1;
        _file.Dispose();
        try
        {
            File.Move(_path, NameOf(next.ToString("D6", CultureInfo.InvariantCulture)));
            foreach (string oldest in closed.Values.Take(closed.Count + 1 - rotation.MaxFiles))
            {
                File.Delete(oldest);
            }
        }
        catch (IOException)
        {
        }
        finally
        {
            _file = Open(_path);
        }
    }

    private SortedDictionary<int, string> FindClosed()
    {
        SortedDictionary<int, string> closed = [];
        string prefix = Path.GetFileNameWithoutExtension(_path) + ".";
        foreach (string path in Directory.EnumerateFiles(Path.GetDirectoryName(_path)!, Path.GetFileName(NameOf("*"))))
        {
            // Only names this class creates: anything else in the folder belongs to someone else.
            string number = Path.GetFileNameWithoutExtension(path)[prefix.Length..];
            if (number.Length >= 6 && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            {
                closed.Add(value, path);
            }
        }

        return closed;
    }

    private string NameOf(string number) => Path.ChangeExtension(_path, number + Path.GetExtension(_path));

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
