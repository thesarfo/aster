using System.Text;
using Aster.Kv;

namespace Aster.Tests;

public class KvStoreTests
{
    private static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);

    private static string? Text(byte[]? b) => b is null ? null : Encoding.UTF8.GetString(b);

    [Fact]
    public async Task PutThenGetReturnsTheValue()
    {
        using var system = new ActorSystem();
        using var store = new KvStore(system);

        await store.PutAsync("a", Bytes("1"));

        Assert.Equal("1", Text(await store.GetAsync("a")));
    }

    [Fact]
    public async Task MissingKeyReturnsNull()
    {
        using var system = new ActorSystem();
        using var store = new KvStore(system);

        Assert.Null(await store.GetAsync("nope"));
    }

    [Fact]
    public async Task PutOverwritesAndDeleteRemoves()
    {
        using var system = new ActorSystem();
        using var store = new KvStore(system);

        await store.PutAsync("a", Bytes("1"));
        await store.PutAsync("a", Bytes("2"));
        Assert.Equal("2", Text(await store.GetAsync("a")));

        Assert.True(await store.DeleteAsync("a"));
        Assert.False(await store.DeleteAsync("a"));
        Assert.Null(await store.GetAsync("a"));
    }

    [Fact]
    public async Task ChangingABufferAfterwardsDoesNotChangeTheStoredValue()
    {
        using var system = new ActorSystem();
        using var store = new KvStore(system);
        var buffer = Bytes("abc");

        await store.PutAsync("a", buffer);
        buffer[0] = (byte)'x';
        var read = await store.GetAsync("a");
        read![1] = (byte)'x';

        Assert.Equal("abc", Text(await store.GetAsync("a")));
    }

    // Writes from many tasks land on every partition at once, across 4 workers. Each key is
    // written by one task only, so every last write must be the one read back.
    [Fact]
    public async Task ConcurrentWritersAcrossPartitionsAreAllKept()
    {
        const int writers = 8;
        const int keysPerWriter = 2_000;
        using var system = new ActorSystem(new ActorSystemOptions { WorkerCount = 4, Scheduler = SchedulerKind.WorkStealing });
        using var store = new KvStore(system, new KvStoreOptions { Partitions = 16 });

        await Task.WhenAll(Enumerable.Range(0, writers).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < keysPerWriter; i++)
            {
                await store.PutAsync($"{w}:{i}", Bytes("first"));
                await store.PutAsync($"{w}:{i}", Bytes($"{w}-{i}"));
            }
        })));

        for (var w = 0; w < writers; w++)
        {
            for (var i = 0; i < keysPerWriter; i++)
            {
                Assert.Equal($"{w}-{i}", Text(await store.GetAsync($"{w}:{i}")));
            }
        }
    }

    [Fact]
    public void KeysSpreadOverEveryPartition()
    {
        using var system = new ActorSystem();
        using var store = new KvStore(system, new KvStoreOptions { Partitions = 8 });

        var counts = new int[8];
        for (var i = 0; i < 8_000; i++)
        {
            counts[store.PartitionIndex($"user:{i}")]++;
        }

        Assert.All(counts, c => Assert.InRange(c, 800, 1_200));
    }

    // Pinned so a change to the hash, which would send keys to the wrong partition's log after an
    // upgrade, fails here first.
    [Fact]
    public void TheHashIsTheSameInEveryProcess()
    {
        Assert.Equal(2166136261u, KvStore.StableHash(""));
        Assert.Equal(0xE40C292Cu, KvStore.StableHash("a"));
    }
}
