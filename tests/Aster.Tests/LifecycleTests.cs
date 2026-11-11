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

    // Records lifecycle events and messages, prefixed with its name if it has one.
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
