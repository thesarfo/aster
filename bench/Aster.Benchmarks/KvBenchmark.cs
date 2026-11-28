using Aster.Kv;
using BenchmarkDotNet.Attributes;

namespace Aster.Benchmarks;

// The actor-based KvStore against the obvious alternative: a dictionary split into 16 shards,
// each behind its own lock. Both run in memory only.
//
// Each invocation runs 100,000 operations, 90% reads and 10% writes, spread over a number of
// clients that each do their share one after another. Uniform spreads them over 10,000 keys;
// HotKeys sends every operation to the same 8 keys. Reported per operation.
//
// Store clients are async loops awaiting each call, so with 256 clients there are up to 256
// requests in flight. Map clients are the same loops calling the map directly.
[MemoryDiagnoser]
public class KvBenchmark
{
    private const int Operations = 100_000;
    private const int Keys = 10_000;
    private const int HotKeys = 8;
    private const int Shards = 16;

    public enum Workload
    {
        Uniform,
        HotKeys,
    }

    [Params("ShardedMap", "KvStore")]
    public string Store { get; set; } = "";

    [Params(Workload.Uniform, Workload.HotKeys)]
    public Workload Load { get; set; }

    [Params(4, 256)]
    public int Clients { get; set; }

    private readonly byte[] _value = new byte[16];
    private string[] _keys = null!;
    private int[][] _plans = null!;
    private ActorSystem? _system;
    private KvStore? _store;
    private ShardedMap? _map;

    [GlobalSetup]
    public void Setup()
    {
        _keys = Enumerable.Range(0, Keys).Select(i => $"key:{i}").ToArray();

        // Each client gets a fixed list of key indexes; a negative index means "write".
        var random = new Random(42);
        var keySpace = Load == Workload.Uniform ? Keys : HotKeys;
        _plans = Enumerable.Range(0, Clients)
            .Select(_ => Enumerable.Range(0, Operations / Clients)
                .Select(_ =>
                {
                    var key = random.Next(keySpace);
                    return random.Next(10) == 0 ? -key - 1 : key;
                })
                .ToArray())
            .ToArray();

        if (Store == "KvStore")
        {
            _system = new ActorSystem(new ActorSystemOptions
            {
                WorkerCount = 4,
                Throughput = 32,
                Scheduler = SchedulerKind.WorkStealing,
            });
            _store = new KvStore(_system, new KvStoreOptions { Partitions = Shards });
            Task.WhenAll(_keys.Select(k => _store.PutAsync(k, _value))).GetAwaiter().GetResult();
        }
        else
        {
            _map = new ShardedMap(Shards);
            foreach (var key in _keys)
            {
                _map.Put(key, _value);
            }
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _store?.Dispose();
        _system?.Dispose();
    }

    [Benchmark(OperationsPerInvoke = Operations)]
    public void Run()
    {
        var clients = _plans.Select(plan => _store is not null ? Task.Run(() => StoreClient(plan)) : Task.Run(() => MapClient(plan)));
        Task.WaitAll(clients.ToArray());
    }

    private async Task StoreClient(int[] plan)
    {
        foreach (var op in plan)
        {
            if (op < 0)
            {
                await _store!.PutAsync(_keys[-op - 1], _value);
            }
            else
            {
                await _store!.GetAsync(_keys[op]);
            }
        }
    }

    private void MapClient(int[] plan)
    {
        foreach (var op in plan)
        {
            if (op < 0)
            {
                _map!.Put(_keys[-op - 1], _value);
            }
            else
            {
                _map!.Get(_keys[op]);
            }
        }
    }

    // Copies values in and out, like KvStore, so the two do the same work per operation.
    private sealed class ShardedMap(int shards)
    {
        private readonly Dictionary<string, byte[]>[] _shards =
            Enumerable.Range(0, shards).Select(_ => new Dictionary<string, byte[]>(StringComparer.Ordinal)).ToArray();

        public byte[]? Get(string key)
        {
            var shard = ShardFor(key);
            lock (shard)
            {
                return shard.TryGetValue(key, out var value) ? value.ToArray() : null;
            }
        }

        public void Put(string key, byte[] value)
        {
            var copy = value.ToArray();
            var shard = ShardFor(key);
            lock (shard)
            {
                shard[key] = copy;
            }
        }

        private Dictionary<string, byte[]> ShardFor(string key) =>
            _shards[(int)(KvStoreHash(key) % (uint)_shards.Length)];

        // Same FNV-1a as KvStore, so both spread keys the same way.
        private static uint KvStoreHash(string key)
        {
            var hash = 2166136261u;
            foreach (var c in key)
            {
                hash = (hash ^ c) * 16777619u;
            }

            return hash;
        }
    }
}
