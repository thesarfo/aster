namespace Aster.Kv;

public sealed class KvStoreOptions
{
    public int Partitions { get; init; } = 8;

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Where each partition keeps its write-ahead log. Null keeps everything in memory only.
    /// Reopening a directory needs the same <see cref="Partitions"/>, or keys would land in the
    /// wrong partition.
    /// </summary>
    public string? Directory { get; init; }

    /// <summary>
    /// Whether a flush waits for the disk (fsync) or only hands the data to the OS. Without it, a
    /// process crash loses nothing acknowledged, but a power cut can.
    /// </summary>
    public bool SyncToDisk { get; init; } = true;

    /// <summary>
    /// A partition snapshots its data and empties its log once the log grows past this. Null
    /// means only when <see cref="KvStore.SnapshotAsync"/> asks.
    /// </summary>
    public long? SnapshotAfterBytes { get; init; } = 64 * 1024 * 1024;
}

/// <summary>
/// A key-value store split across partition actors. A key always maps to the same partition,
/// so operations on one key happen in the order they were sent; operations on different keys
/// can run in parallel on different workers.
/// </summary>
/// <remarks>
/// <para>
/// Values are copied on the way in and on the way out, so callers can reuse their buffers and
/// can't change stored data by accident.
/// </para>
/// <para>
/// With <see cref="KvStoreOptions.Directory"/> set, a put or delete completes only after it is in
/// the partition's log and flushed. Opening the store loads each partition's snapshot, if it has
/// one, and replays its log on top.
/// </para>
/// </remarks>
public sealed class KvStore : IDisposable, IAsyncDisposable
{
    private const string MetaFile = "store.meta";

    private readonly ActorRef[] _partitions;
    private readonly WriteAheadLog?[] _logs;
    private readonly TimeSpan _timeout;
    private int _disposed;

    public KvStore(ActorSystem system, KvStoreOptions? options = null)
    {
        options ??= new KvStoreOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Partitions, 1);
        _timeout = options.RequestTimeout;

        var datas = new Dictionary<string, byte[]>[options.Partitions];
        var logs = new WriteAheadLog?[options.Partitions];
        try
        {
            if (options.Directory is { } dir)
            {
                System.IO.Directory.CreateDirectory(dir);
                CheckPartitionCount(dir, options.Partitions);
            }

            for (var i = 0; i < options.Partitions; i++)
            {
                datas[i] = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                if (options.Directory is { } d)
                {
                    Snapshot.Load(SnapshotPath(d, i), datas[i]);
                    logs[i] = WriteAheadLog.Open(Path.Combine(d, $"partition-{i}.log"), datas[i], options.SyncToDisk);
                    DiscardedBytes += logs[i]!.DiscardedBytes;
                }
            }
        }
        catch
        {
            foreach (var log in logs)
            {
                log?.Dispose();
            }

            throw;
        }

        _logs = logs;
        _partitions = new ActorRef[options.Partitions];
        for (var i = 0; i < options.Partitions; i++)
        {
            var (data, log) = (datas[i], logs[i]);
            var snapshotPath = options.Directory is { } d ? SnapshotPath(d, i) : null;
            _partitions[i] = system.Spawn(() => new Partition(data, log, snapshotPath, options.SnapshotAfterBytes));
        }
    }

    /// <summary>Bytes of half-written records cut from the end of the logs when the store opened.</summary>
    public long DiscardedBytes { get; }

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

    internal long LogFlushes => _logs.Sum(log => log?.Flushes ?? 0);

    /// <summary>Snapshots every partition and empties its log. Does nothing without a directory.</summary>
    public Task SnapshotAsync() =>
        Task.WhenAll(_partitions.Select(p => p.Ask<Partition.Ack>(reply => new Partition.TakeSnapshot(reply), _timeout)));

    /// <summary>Flushes and closes every partition's log, then stops the partitions.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await Task.WhenAll(_partitions.Select(p => p.Ask<Partition.Ack>(reply => new Partition.Close(reply), _timeout)));
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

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

    private static string SnapshotPath(string dir, int partition) => Path.Combine(dir, $"partition-{partition}.snap");

    private static void CheckPartitionCount(string dir, int partitions)
    {
        var path = Path.Combine(dir, MetaFile);
        var expected = $"partitions={partitions}";
        if (!File.Exists(path))
        {
            File.WriteAllText(path, expected);
            return;
        }

        var actual = File.ReadAllText(path).Trim();
        if (actual != expected)
        {
            throw new InvalidOperationException(
                $"{dir} was created with {actual}, not {expected}. Keys would map to the wrong partitions.");
        }
    }

    private ActorRef PartitionFor(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _partitions[PartitionIndex(key)];
    }
}
