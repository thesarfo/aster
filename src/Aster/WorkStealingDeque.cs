namespace Aster;

/// <summary>
/// Chase and Lev's work-stealing deque. One owner thread pushes and pops at the bottom without
/// locks; any number of thieves take from the top with a single compare-and-swap.
/// </summary>
/// <remarks>
/// <para>
/// The only contested moment is when one item is left: the owner's pop and a thief's steal both
/// try to move <c>_top</c> past it, and the compare-and-swap decides who gets it.
/// </para>
/// <para>
/// The ring grows but never shrinks. A thief may still be reading the old ring after a grow;
/// that's fine, because the items it can reach were copied, not moved.
/// </para>
/// </remarks>
internal sealed class WorkStealingDeque<T> where T : class
{
    private long _top;
    private long _bottom;
    private T?[] _items;

    public WorkStealingDeque(int initialCapacity = 64)
    {
        if (initialCapacity < 2 || (initialCapacity & (initialCapacity - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialCapacity), "must be a power of two, at least 2");
        }

        _items = new T?[initialCapacity];
    }

    /// <summary>Owner only.</summary>
    public void Push(T item)
    {
        var bottom = _bottom;
        var top = Volatile.Read(ref _top);
        var items = _items;
        if (bottom - top >= items.Length)
        {
            items = Grow(items, top, bottom);
        }

        items[bottom & (items.Length - 1)] = item;
        Volatile.Write(ref _bottom, bottom + 1);
    }

    /// <summary>Owner only. Takes the most recently pushed item.</summary>
    public bool TryPop(out T item)
    {
        var bottom = _bottom - 1;
        var items = _items;

        // A full fence: the claim on the bottom slot must be visible to thieves before we read
        // _top, or a thief and the owner could both take the last item.
        Interlocked.Exchange(ref _bottom, bottom);
        var top = Volatile.Read(ref _top);

        if (top > bottom)
        {
            Volatile.Write(ref _bottom, bottom + 1);
            item = null!;
            return false;
        }

        item = items[bottom & (items.Length - 1)]!;
        if (top == bottom)
        {
            var won = Interlocked.CompareExchange(ref _top, top + 1, top) == top;
            Volatile.Write(ref _bottom, bottom + 1);
            if (!won)
            {
                item = null!;
                return false;
            }
        }

        return true;
    }

    /// <summary>Any thread. Takes the oldest item. False if empty or another thread got there first.</summary>
    public bool TrySteal(out T item)
    {
        var top = Volatile.Read(ref _top);
        Interlocked.MemoryBarrier();
        var bottom = Volatile.Read(ref _bottom);

        if (top >= bottom)
        {
            item = null!;
            return false;
        }

        var items = Volatile.Read(ref _items);
        item = items[top & (items.Length - 1)]!;
        if (Interlocked.CompareExchange(ref _top, top + 1, top) != top)
        {
            item = null!;
            return false;
        }

        return true;
    }

    /// <summary>Approximate when read by a thread other than the owner.</summary>
    public bool IsEmpty => Volatile.Read(ref _top) >= Volatile.Read(ref _bottom);

    private T?[] Grow(T?[] old, long top, long bottom)
    {
        var grown = new T?[old.Length * 2];
        for (var i = top; i < bottom; i++)
        {
            grown[i & (grown.Length - 1)] = old[i & (old.Length - 1)];
        }

        Volatile.Write(ref _items, grown);
        return grown;
    }
}
