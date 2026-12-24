namespace ANalyze.Web.Infrastructure;

/// <summary>
/// What the last few searches found, in memory: another page or order of a result then needs no new read of the whole table. Dropped
/// by anything that may change the index (a job's next step or end, any changing API request), and after <see cref="MaxAge"/>
/// anyway. Unlike <see cref="Caches"/> a value is never served stale. Only ids and numbers belong in here; rows are read when shown.
/// </summary>
public sealed class RecentResults
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

    /// <summary>All values together, in bytes.</summary>
    private const long MaxBytes = 32 << 20;

    private sealed record Item(object Key, object Value, long Bytes, long Version, DateTimeOffset At);

    private readonly LinkedList<Item> _items = new();
    private readonly Lock _lock = new();
    private long _version;

    public void Clear()
    {
        lock (_lock)
        {
            _version++;
            _items.Clear();
        }
    }

    /// <param name="key">Compared with Equals (a record or tuple).</param>
    /// <param name="find">The value and about how many bytes it takes; one that is too large to keep is still returned.</param>
    public async Task<T> GetAsync<T>(object key, Func<Task<(T Value, long Bytes)>> find)
        where T : class
    {
        long version;
        lock (_lock)
        {
            version = _version;
            for (var n = _items.First; n is not null; n = n.Next)
            {
                if (n.Value.Key.Equals(key) && n.Value.Value is T hit)
                {
                    _items.Remove(n);
                    if (DateTimeOffset.UtcNow - n.Value.At > MaxAge)
                    {
                        break;
                    }

                    _items.AddFirst(n);
                    return hit;
                }
            }
        }

        var at = DateTimeOffset.UtcNow;
        var (value, bytes) = await find();
        lock (_lock)
        {
            // Something changed while it was read: good enough for this request, not for later ones.
            if (version == _version && bytes <= MaxBytes / 2)
            {
                _items.AddFirst(new Item(key, value, bytes + 200, version, at));
                while (_items.Sum(i => i.Bytes) > MaxBytes)
                {
                    _items.RemoveLast();
                }
            }
        }

        return value;
    }
}
