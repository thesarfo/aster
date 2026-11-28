namespace Aster.Kv;

public sealed class KvStoreOptions
{
    public int Partitions { get; init; } = 8;

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// A key-value store split across partition actors. A key always maps to the same partition,
/// so operations on one key happen in the order they were sent; operations on different keys
/// can run in parallel on different workers.
/// </summary>
/// <remarks>
/// Values are copied on the way in and on the way out, so callers can reuse their buffers and
/// can't change stored data by accident.
/// </remarks>
public sealed class KvStore : IDisposable
{
    private readonly ActorRef[] _partitions;
    private readonly TimeSpan _timeout;

    public KvStore(ActorSystem system, KvStoreOptions? options = null)
    {
        options ??= new KvStoreOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Partitions, 1);
        _timeout = options.RequestTimeout;
        _partitions = Enumerable.Range(0, options.Partitions).Select(_ => system.Spawn(() => new Partition())).ToArray();
    }

    public async Task<byte[]?> GetAsync(string key)
    {
        var found = await PartitionFor(key).Ask<Partition.Found>(reply => new Partition.Get(key, reply), _timeout);
        return found.Value?.ToArray();
    }

    public Task PutAsync(string key, ReadOnlySpan<byte> value)
    {
        var copy = value.ToArray();
        return PartitionFor(key).Ask<Partition.Ack>(reply => new Partition.Put(key, copy, reply), _timeout);
    }

    /// <summary>True if the key was there.</summary>
    public Task<bool> DeleteAsync(string key) =>
        PartitionFor(key).Ask<bool>(reply => new Partition.Delete(key, reply), _timeout);

    public void Dispose()
    {
        foreach (var partition in _partitions)
        {
            partition.Stop();
        }
    }

    internal int PartitionIndex(string key) => (int)(StableHash(key) % (uint)_partitions.Length);

    // FNV-1a over the UTF-16 code units. string.GetHashCode is randomized per process, and once
    // partitions keep logs on disk, a key has to land in the same partition after a restart.
    internal static uint StableHash(string key)
    {
        var hash = 2166136261u;
        foreach (var c in key)
        {
            hash = (hash ^ c) * 16777619u;
        }

        return hash;
    }

    private ActorRef PartitionFor(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _partitions[PartitionIndex(key)];
    }
}
