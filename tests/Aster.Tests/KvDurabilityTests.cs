using System.Text;
using Aster.Kv;

namespace Aster.Tests;

public sealed class KvDurabilityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"aster-kv-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (System.IO.Directory.Exists(_dir))
        {
            System.IO.Directory.Delete(_dir, recursive: true);
        }
    }

    private KvStoreOptions Options(int partitions = 4) => new() { Directory = _dir, Partitions = partitions };

    private static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);

    private static string? Text(byte[]? b) => b is null ? null : Encoding.UTF8.GetString(b);

    [Fact]
    public async Task DataSurvivesClosingAndReopening()
    {
        using (var system = new ActorSystem())
        await using (var store = new KvStore(system, Options()))
        {
            await store.PutAsync("a", Bytes("1"));
            await store.PutAsync("b", Bytes("2"));
            await store.PutAsync("a", Bytes("3"));
            await store.DeleteAsync("b");
        }

        using var system2 = new ActorSystem();
        await using var reopened = new KvStore(system2, Options());
        Assert.Equal("3", Text(await reopened.GetAsync("a")));
        Assert.Null(await reopened.GetAsync("b"));
        Assert.Equal(0, reopened.DiscardedBytes);
    }

    // The store is never closed: the actor system just goes away, like a killed process. Every
    // write that was acknowledged has to come back.
    [Fact]
    public async Task AcknowledgedWritesSurviveACrash()
    {
        var system = new ActorSystem(new ActorSystemOptions { WorkerCount = 4 });
        var store = new KvStore(system, Options());
        await Task.WhenAll(Enumerable.Range(0, 1_000).Select(i => store.PutAsync($"k{i}", Bytes($"v{i}"))));
        system.Dispose();

        using var system2 = new ActorSystem();
        await using var reopened = new KvStore(system2, Options());
        for (var i = 0; i < 1_000; i++)
        {
            Assert.Equal($"v{i}", Text(await reopened.GetAsync($"k{i}")));
        }
    }

    [Fact]
    public async Task AHalfWrittenRecordAtTheEndIsCutOff()
    {
        using (var system = new ActorSystem())
        await using (var store = new KvStore(system, Options(partitions: 1)))
        {
            await store.PutAsync("a", Bytes("1"));
        }

        // A header promising 100 bytes, then only 3 of them: what a crash mid-append leaves.
        var log = Path.Combine(_dir, "partition-0.log");
        await File.AppendAllBytesAsync(log, [100, 0, 0, 0, 1, 2, 3, 4, 9, 9, 9], TestContext.Current.CancellationToken);

        using (var system = new ActorSystem())
        await using (var store = new KvStore(system, Options(partitions: 1)))
        {
            Assert.Equal(11, store.DiscardedBytes);
            Assert.Equal("1", Text(await store.GetAsync("a")));
            await store.PutAsync("b", Bytes("2"));
        }

        using var system3 = new ActorSystem();
        await using var reopened = new KvStore(system3, Options(partitions: 1));
        Assert.Equal(0, reopened.DiscardedBytes);
        Assert.Equal("1", Text(await reopened.GetAsync("a")));
        Assert.Equal("2", Text(await reopened.GetAsync("b")));
    }

    [Fact]
    public async Task ARecordThatFailsItsChecksumStopsReplay()
    {
        using (var system = new ActorSystem())
        await using (var store = new KvStore(system, Options(partitions: 1)))
        {
            await store.PutAsync("a", Bytes("1"));
            await store.PutAsync("b", Bytes("2"));
        }

        var log = Path.Combine(_dir, "partition-0.log");
        var bytes = await File.ReadAllBytesAsync(log, TestContext.Current.CancellationToken);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(log, bytes, TestContext.Current.CancellationToken);

        using var system2 = new ActorSystem();
        await using var reopened = new KvStore(system2, Options(partitions: 1));
        Assert.Equal("1", Text(await reopened.GetAsync("a")));
        Assert.Null(await reopened.GetAsync("b"));
        Assert.True(reopened.DiscardedBytes > 0);
    }

    [Fact]
    public async Task ReopeningWithADifferentPartitionCountIsRefused()
    {
        using (var system = new ActorSystem())
        await using (new KvStore(system, Options(partitions: 4)))
        {
        }

        using var system2 = new ActorSystem();
        Assert.Throws<InvalidOperationException>(() => new KvStore(system2, Options(partitions: 8)));
    }

    // 2,000 puts in flight at once on one partition: group commit should cover many of them with
    // each flush, rather than flushing once per put.
    [Fact]
    public async Task ConcurrentWritesShareFlushes()
    {
        const int puts = 2_000;
        using var system = new ActorSystem(new ActorSystemOptions { WorkerCount = 4 });
        await using var store = new KvStore(system, Options(partitions: 1));

        await Task.WhenAll(Enumerable.Range(0, puts).Select(i => store.PutAsync($"k{i}", Bytes("v"))));

        Assert.True(store.LogFlushes < puts / 10, $"{store.LogFlushes} flushes for {puts} puts");
    }
}
