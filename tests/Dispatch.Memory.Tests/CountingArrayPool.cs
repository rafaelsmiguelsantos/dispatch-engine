using System.Buffers;
using System.Runtime.InteropServices;

namespace Dispatch.Memory.Tests;

/// <summary>Counts rentals and returns, rejects foreign or double returns, and hands out dirty arrays.</summary>
internal sealed class CountingArrayPool<T> : ArrayPool<T>
    where T : struct
{
    private readonly HashSet<T[]> _outstanding = new(ReferenceEqualityComparer.Instance);

    public int Rented { get; private set; }

    public int Returned { get; private set; }

    public override T[] Rent(int minimumLength)
    {
        T[] array = new T[minimumLength + 7]; // like a real pool, longer than asked for
        MemoryMarshal.AsBytes(array.AsSpan()).Fill(0x5A);
        _outstanding.Add(array);
        Rented++;
        return array;
    }

    public override void Return(T[] array, bool clearArray = false)
    {
        if (!_outstanding.Remove(array))
        {
            throw new InvalidOperationException("Array returned twice, or not rented from this pool.");
        }

        MemoryMarshal.AsBytes(array.AsSpan()).Fill(0xA5); // exposes any use after return
        Returned++;
    }
}
