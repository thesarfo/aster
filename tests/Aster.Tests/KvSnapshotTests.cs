using System.Text;
using Aster.Kv;

namespace Aster.Tests;

public sealed class KvSnapshotTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"aster-kv-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (System.IO.Directory.Exists(_dir))
        {
            System.IO.Directory.Delete(_dir, recursive: true);
        }
    }

    private KvStoreOptions Options(long? snapshotAfterBytes = null) =>
        new() { Directory = _dir, Partitions = 1, SnapshotAfterBytes = snapshotAfterBytes };

    private string LogPath => Path.Combine(_dir, "partition-0.log");

    private string SnapshotPath => Path.Combine(_dir, "partition-0.snap");

    private static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);

    private static string? Text(byte[]? b) => b is null ? null : Encoding.UTF8.GetString(b);

    [Fact]
    public async Task ASnapshotEmptiesTheLogAndReopeningStartsFromIt()
    {
        using (var system = new ActorSystem())
        await using (var store = new KvStore(system, Options()))
        {
            await store.PutAsync("a", Bytes("1"));
            await store.PutAsync("b", Bytes("2"));
            await store.SnapshotAsync();
            Assert.Equal(0, new FileInfo(LogPath).Length);
        }

        using var system2 = new ActorSystem();
        await using var reopened = new KvStore(system2, Options());
        Assert.Equal("1", Text(await reopened.GetAsync("a")));
        Assert.Equal("2", Text(await reopened.GetAsync("b")));
    }

    [Fact]
    public async Task WritesAfterASnapshotAreReplayedOnTopOfIt()
    {
        using (var system = new ActorSystem())
        await using (var store = new KvStore(system, Options()))
        {
            await store.PutAsync("a", Bytes("1"));
            await store.PutAsync("b", Bytes("2"));
            await store.SnapshotAsync();
            await store.PutAsync("a", Bytes("3"));
            await store.DeleteAsync("b");
            await store.PutAsync("c", Bytes("4"));
        }

        using var system2 = new ActorSystem();
        await using var reopened = new KvStore(system2, Options());
        Assert.Equal("3", Text(await reopened.GetAsync("a")));
        Assert.Null(await reopened.GetAsync("b"));
        Assert.Equal("4", Text(await reopened.GetAsync("c")));
    }

    [Fact]
    public async Task TheLogStaysSmallWhenSnapshotsAreAutomatic()
    {
        using (var system = new ActorSystem())
        await using (var store = new KvStore(system, Options(snapshotAfterBytes: 4_096)))
        {
            for (var i = 0; i < 2_000; i++)
            {
                await store.PutAsync($"k{i % 100}", Bytes($"v{i}"));
            }

            Assert.True(File.Exists(SnapshotPath));
            Assert.True(new FileInfo(LogPath).Length < 8_192, $"log is {new FileInfo(LogPath).Length} bytes");
        }

        using var system2 = new ActorSystem();
        await using var reopened = new KvStore(system2, Options());
        for (var k = 0; k < 100; k++)
        {
            Assert.Equal($"v{1_900 + k}", Text(await reopened.GetAsync($"k{k}")));
        }
    }

    // The snapshot is written but the process dies before the log is emptied, so recovery finds
    // both and replays records the snapshot already holds.
    [Fact]
    public async Task ACrashBetweenSnapshotAndLogResetStillRecoversCorrectly()
    {
        using (var system = new ActorSystem())
        await using (var store = new KvStore(system, Options()))
        {
            await store.PutAsync("a", Bytes("1"));
            await store.PutAsync("b", Bytes("2"));
            await store.PutAsync("a", Bytes("3"));
            await store.DeleteAsync("b");
            await store.PutAsync("b", Bytes("5"));
        }

        var oldLog = await File.ReadAllBytesAsync(LogPath, TestContext.Current.CancellationToken);
        using (var system = new ActorSystem())
        await using (var store = new KvStore(system, Options()))
        {
            await store.SnapshotAsync();
        }

        await File.WriteAllBytesAsync(LogPath, oldLog, TestContext.Current.CancellationToken);

        using var system3 = new ActorSystem();
        await using var reopened = new KvStore(system3, Options());
        Assert.Equal("3", Text(await reopened.GetAsync("a")));
        Assert.Equal("5", Text(await reopened.GetAsync("b")));
    }

    [Fact]
    public async Task ADamagedSnapshotStopsTheStoreFromOpening()
    {
        using (var system = new ActorSystem())
        await using (var store = new KvStore(system, Options()))
        {
            await store.PutAsync("a", Bytes("1"));
            await store.SnapshotAsync();
        }

        var bytes = await File.ReadAllBytesAsync(SnapshotPath, TestContext.Current.CancellationToken);
        bytes[20] ^= 0xFF;
        await File.WriteAllBytesAsync(SnapshotPath, bytes, TestContext.Current.CancellationToken);

        using var system2 = new ActorSystem();
        Assert.Throws<InvalidDataException>(() => new KvStore(system2, Options()));
    }

    [Fact]
    public async Task AHalfWrittenSnapshotTempFileIsIgnored()
    {
        using (var system = new ActorSystem())
        await using (var store = new KvStore(system, Options()))
        {
            await store.PutAsync("a", Bytes("1"));
        }

        await File.WriteAllBytesAsync(SnapshotPath + ".tmp", [1, 2, 3], TestContext.Current.CancellationToken);

        using var system2 = new ActorSystem();
        await using var reopened = new KvStore(system2, Options());
        Assert.Equal("1", Text(await reopened.GetAsync("a")));
        Assert.False(File.Exists(SnapshotPath + ".tmp"));
    }
}
