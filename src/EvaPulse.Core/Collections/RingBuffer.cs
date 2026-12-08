namespace EvaPulse.Core.Collections;

/// <summary>
/// Fixed-capacity circular buffer. When full, adding an item overwrites the oldest one,
/// so memory use is bounded by the capacity chosen at construction.
/// </summary>
/// <remarks>
/// Not thread-safe: the owner is responsible for synchronisation.
/// Index 0 is the oldest item, <c>Count - 1</c> the newest.
/// </remarks>
public sealed class RingBuffer<T>
{
    private readonly T[] _items;
    private int _start;
    private int _count;

    public RingBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _items = new T[capacity];
    }

    public int Capacity => _items.Length;

    public int Count => _count;

    public bool IsFull => _count == _items.Length;

    /// <summary>Total number of items ever overwritten because the buffer was full.</summary>
    public long OverwrittenCount { get; private set; }

    /// <summary>Gets the item at a logical index (0 = oldest).</summary>
    public T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return _items[(_start + index) % _items.Length];
        }
    }

    /// <summary>Replaces the item at a logical index (0 = oldest).</summary>
    public void ReplaceAt(int index, T item)
    {
        if ((uint)index >= (uint)_count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        _items[(_start + index) % _items.Length] = item;
    }

    /// <summary>Adds an item. Returns true when an older item was overwritten.</summary>
    public bool Add(T item)
    {
        if (_count < _items.Length)
        {
            _items[(_start + _count) % _items.Length] = item;
            _count++;
            return false;
        }

        _items[_start] = item;
        _start = (_start + 1) % _items.Length;
        OverwrittenCount++;
        return true;
    }

    /// <summary>Newest item. Throws when empty.</summary>
    public T Newest => _count > 0 ? this[_count - 1] : throw new InvalidOperationException("The buffer is empty.");

    /// <summary>Oldest item. Throws when empty.</summary>
    public T Oldest => _count > 0 ? this[0] : throw new InvalidOperationException("The buffer is empty.");

    public void Clear()
    {
        Array.Clear(_items);
        _start = 0;
        _count = 0;
        OverwrittenCount = 0;
    }

    /// <summary>Copies the items, oldest first, into a new array.</summary>
    public T[] ToArray()
    {
        var result = new T[_count];
        for (var i = 0; i < _count; i++)
        {
            result[i] = _items[(_start + i) % _items.Length];
        }

        return result;
    }
}
