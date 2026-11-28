using System.Collections.Concurrent;

namespace Aster.Tests;

public class LifecycleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static Task Within(Task task) => task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

    private static Task<T> Within<T>(Task<T> task) => task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

    [Fact]
    public async Task PreStartRunsBeforeTheFirstMessage()
    {
        using var system = new ActorSystem();
        var log = new ConcurrentQueue<string>();
        var done = new TaskCompletionSource();
        var actor = system.Spawn(() => new Logger(log, done, expected: 1));

        actor.Tell("hello");

        await Within(done.Task);
        Assert.Equal(["start", "hello"], log);
    }

    [Fact]
    public async Task StopRunsPostStopOnceAndTurnsLaterMessagesIntoDeadLetters()
    {
        using var system = new ActorSystem();
        var log = new ConcurrentQueue<string>();
        var actor = system.Spawn(() => new Logger(log));

        actor.Stop();
        actor.Stop();
        await Within(Eventually(() => log.Contains("stop")));
        actor.Tell("too late");
        actor.Tell("also too late");

        Assert.Equal(1, log.Count(entry => entry == "stop"));
        Assert.DoesNotContain("too late", log);
        Assert.Equal(2, system.DeadLetters);
    }

    [Fact]
    public async Task StoppingAParentStopsItsChildren()
    {
        using var system = new ActorSystem();
        var log = new ConcurrentQueue<string>();
        var parent = system.Spawn(() => new Parent(() => new Logger(log, name: "child")));
        parent.Tell(new SpawnChildren(3));
        await Within(Eventually(() => log.Count(e => e == "child:start") == 3));

        parent.Stop();

        await Within(Eventually(() => log.Count(e => e == "child:stop") == 3));
    }

    // Each PostStop sleeps a little, so on 4 workers a parent that didn't wait would finish first.
    [Fact]
    public async Task AParentRunsPostStopOnlyAfterEveryChildHasStopped()
    {
        using var system = new ActorSystem(new ActorSystemOptions { WorkerCount = 4 });
        var log = new ConcurrentQueue<string>();
        var root = system.Spawn(() => new Tree("r", depth: 2, fanout: 3, log));
        await Within(Eventually(() => log.Count(e => e.EndsWith(":start")) == Tree.Size(2, 3)));

        root.Stop();

        await Within(Eventually(() => log.Contains("r:stop")));
        var stops = log.Where(e => e.EndsWith(":stop")).Select(e => e[..^":stop".Length]).ToList();
        Assert.Equal(Tree.Size(2, 3), stops.Count);
        foreach (var node in stops.Where(n => n != "r"))
        {
            var parent = node[..node.LastIndexOf('.')];
            Assert.True(stops.IndexOf(node) < stops.IndexOf(parent), $"{parent} stopped before its child {node}");
        }
    }

    [Fact]
    public async Task WatcherOfAParentHearsOnlyAfterTheWholeTreeHasStopped()
    {
        using var system = new ActorSystem(new ActorSystemOptions { WorkerCount = 4 });
        var log = new ConcurrentQueue<string>();
        var root = system.Spawn(() => new Tree("r", depth: 2, fanout: 3, log));
        await Within(Eventually(() => log.Count(e => e.EndsWith(":start")) == Tree.Size(2, 3)));
        var watcher = new Watcher();
        system.Spawn(() => watcher).Tell(new WatchThis(root));
        await Within(Eventually(() => watcher.Watching));

        root.Stop();

        await Within(watcher.Terminated.Task);
        Assert.Equal(Tree.Size(2, 3), log.Count(e => e.EndsWith(":stop")));
    }

    [Fact]
    public async Task WatcherIsToldWhenTheWatchedActorStops()
    {
        using var system = new ActorSystem();
        var watched = system.Spawn(() => new Logger(new ConcurrentQueue<string>()));
        var watcher = new Watcher();
        var watcherRef = system.Spawn(() => watcher);

        watcherRef.Tell(new WatchThis(watched));
        await Within(Eventually(() => watcher.Watching));
        watched.Stop();

        var terminated = await Within(watcher.Terminated.Task);
        Assert.Same(watched, terminated.Actor);
    }

    [Fact]
    public async Task WatchingAnAlreadyStoppedActorStillDeliversTerminated()
    {
        using var system = new ActorSystem();
        var log = new ConcurrentQueue<string>();
        var watched = system.Spawn(() => new Logger(log));
        watched.Stop();
        await Within(Eventually(() => log.Contains("stop")));

        var watcher = new Watcher();
        system.Spawn(() => watcher).Tell(new WatchThis(watched));

        var terminated = await Within(watcher.Terminated.Task);
        Assert.Same(watched, terminated.Actor);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        while (!condition())
        {
            await Task.Delay(5);
        }
    }

    private sealed class Logger(
        ConcurrentQueue<string> log, TaskCompletionSource? done = null, int expected = 0, string? name = null) : Actor
    {
        private int _received;

        private void Record(string entry) => log.Enqueue(name is null ? entry : $"{name}:{entry}");

        protected override void PreStart() => Record("start");

        protected override void PostStop() => Record("stop");

        protected override void Receive(object message)
        {
            Record((string)message);
            if (++_received == expected)
            {
                done?.SetResult();
            }
        }
    }

    private sealed record SpawnChildren(int Count);

    private sealed class Parent(Func<Actor> childFactory) : Actor
    {
        protected override void Receive(object message)
        {
            var spawn = (SpawnChildren)message;
            for (var i = 0; i < spawn.Count; i++)
            {
                SpawnChild(childFactory);
            }
        }
    }

    // Spawns `fanout` children per level, `depth` levels down. Names are paths like "r.0.2".
    private sealed class Tree(string name, int depth, int fanout, ConcurrentQueue<string> log) : Actor
    {
        public static int Size(int depth, int fanout) => depth == 0 ? 1 : 1 + fanout * Size(depth - 1, fanout);

        protected override void PreStart()
        {
            log.Enqueue($"{name}:start");
            for (var i = 0; depth > 0 && i < fanout; i++)
            {
                var childName = $"{name}.{i}";
                SpawnChild(() => new Tree(childName, depth - 1, fanout, log));
            }
        }

        protected override void PostStop()
        {
            Thread.Sleep(5);
            log.Enqueue($"{name}:stop");
        }

        protected override void Receive(object message)
        {
        }
    }

    private sealed record WatchThis(ActorRef Target);

    private sealed class Watcher : Actor
    {
        private volatile bool _watching;

        public bool Watching => _watching;

        public TaskCompletionSource<Terminated> Terminated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void Receive(object message)
        {
            switch (message)
            {
                case WatchThis watch:
                    Watch(watch.Target);
                    _watching = true;
                    break;
                case Terminated terminated:
                    Terminated.SetResult(terminated);
                    break;
            }
        }
    }
}
