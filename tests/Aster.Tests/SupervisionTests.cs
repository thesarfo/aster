using System.Collections.Concurrent;
using System.Diagnostics;

namespace Aster.Tests;

public class SupervisionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static Task Within(Task task) => task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

    private static async Task Eventually(Func<bool> condition)
    {
        while (!condition())
        {
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task RestartReplacesTheInstanceAndKeepsTheMailbox()
    {
        using var system = new ActorSystem();
        var stats = new ChildStats();
        var supervisor = Spawn(system, SupervisorStrategy.Default, stats);

        supervisor.Tell(1);
        supervisor.Tell("boom");
        supervisor.Tell(2);
        supervisor.Tell(3);

        await Within(Eventually(() => stats.Processed == 3));
        Assert.Equal(2, stats.Instances);
        Assert.Equal(["pre-restart:boom", "post-restart:boom"], stats.Hooks);
        // The new instance starts from scratch: it only counts what it saw after the restart.
        Assert.Equal(2, stats.LastInstanceCount);
    }

    [Fact]
    public async Task ResumeKeepsTheInstanceAndItsState()
    {
        using var system = new ActorSystem();
        var stats = new ChildStats();
        var resume = new SupervisorStrategy { Decider = _ => Directive.Resume };
        var supervisor = Spawn(system, resume, stats);

        supervisor.Tell(1);
        supervisor.Tell("boom");
        supervisor.Tell(2);

        await Within(Eventually(() => stats.Processed == 2));
        Assert.Equal(1, stats.Instances);
        Assert.Equal(2, stats.LastInstanceCount);
    }

    [Fact]
    public async Task StopDirectiveStopsTheChild()
    {
        using var system = new ActorSystem();
        var stats = new ChildStats();
        var stop = new SupervisorStrategy { Decider = _ => Directive.Stop };
        var supervisor = new Supervisor(stop, () => new Child(stats));
        system.Spawn(() => supervisor).Tell("boom");

        await Within(supervisor.ChildTerminated.Task);
        Assert.Equal(1, stats.Instances);
        Assert.Contains("post-stop", stats.Hooks);
    }

    [Fact]
    public async Task ChildThatKeepsFailingIsStoppedAfterMaxRestarts()
    {
        using var system = new ActorSystem();
        var stats = new ChildStats();
        var limited = new SupervisorStrategy { MaxRestarts = 3, Window = TimeSpan.FromMinutes(1) };
        var supervisor = new Supervisor(limited, () => new Child(stats));
        var supervisorRef = system.Spawn(() => supervisor);

        for (var i = 0; i < 10; i++)
        {
            supervisorRef.Tell("boom");
        }

        await Within(supervisor.ChildTerminated.Task);
        // The first instance plus three restarts; the fourth failure stops it.
        Assert.Equal(4, stats.Instances);
    }

    [Fact]
    public async Task RestartsBackOffExponentially()
    {
        using var system = new ActorSystem();
        var stats = new ChildStats();
        var backoff = new SupervisorStrategy { MinBackoff = TimeSpan.FromMilliseconds(40), MaxRestarts = 3 };
        var supervisor = new Supervisor(backoff, () => new Child(stats));
        var supervisorRef = system.Spawn(() => supervisor);

        for (var i = 0; i < 10; i++)
        {
            supervisorRef.Tell("boom");
        }

        await Within(supervisor.ChildTerminated.Task);
        var starts = stats.StartTimes.ToArray();
        Assert.Equal(4, starts.Length);
        // Waits of 40, 80 and 160 ms between instances. Timers can fire a little early, so allow 10 ms.
        for (var i = 1; i < starts.Length; i++)
        {
            var gap = Stopwatch.GetElapsedTime(starts[i - 1], starts[i]).TotalMilliseconds;
            Assert.True(gap >= 40 * Math.Pow(2, i - 1) - 10, $"restart {i} came after {gap:F0} ms");
        }
    }

    // A child that fails on every tenth message, on 4 workers. Each failure loses exactly the
    // message that threw; everything else is processed, and nothing becomes a dead letter.
    [Fact]
    public async Task RestartsUnderLoadLoseOnlyTheFailingMessages()
    {
        const int sent = 10_000;
        using var system = new ActorSystem(new ActorSystemOptions { WorkerCount = 4 });
        var stats = new ChildStats();
        var unlimited = new SupervisorStrategy { MaxRestarts = int.MaxValue };
        var supervisor = Spawn(system, unlimited, stats);

        for (var i = 1; i <= sent; i++)
        {
            supervisor.Tell(i % 10 == 0 ? "boom" : i);
        }

        await Within(Eventually(() => stats.Processed == sent - sent / 10));
        Assert.Equal(sent / 10 + 1, stats.Instances);
        Assert.Equal(0, system.DeadLetters);
    }

    private static ActorRef Spawn(ActorSystem system, SupervisorStrategy strategy, ChildStats stats) =>
        system.Spawn(() => new Supervisor(strategy, () => new Child(stats)));

    // Shared across every instance of a child, so tests can see what happened across restarts.
    private sealed class ChildStats
    {
        private int _instances;
        private int _processed;
        private int _lastInstanceCount;

        public int Instances => Volatile.Read(ref _instances);
        public int Processed => Volatile.Read(ref _processed);
        public int LastInstanceCount => Volatile.Read(ref _lastInstanceCount);
        public ConcurrentQueue<string> Hooks { get; } = new();
        public ConcurrentQueue<long> StartTimes { get; } = new();

        public void Started()
        {
            Interlocked.Increment(ref _instances);
            StartTimes.Enqueue(Stopwatch.GetTimestamp());
        }

        public void Counted(int instanceCount)
        {
            Volatile.Write(ref _lastInstanceCount, instanceCount);
            Interlocked.Increment(ref _processed);
        }
    }

    // Throws on "boom", counts everything else.
    private sealed class Child(ChildStats stats) : Actor
    {
        private int _count;

        protected override void PreStart() => stats.Started();

        protected override void PreRestart(Exception reason) => stats.Hooks.Enqueue($"pre-restart:{reason.Message}");

        protected override void PostRestart(Exception reason)
        {
            stats.Hooks.Enqueue($"post-restart:{reason.Message}");
            base.PostRestart(reason);
        }

        protected override void PostStop() => stats.Hooks.Enqueue("post-stop");

        protected override void Receive(object message)
        {
            if (message is "boom")
            {
                throw new InvalidOperationException("boom");
            }

            stats.Counted(++_count);
        }
    }

    // Spawns one child with the given strategy, forwards every message to it, and watches it.
    private sealed class Supervisor(SupervisorStrategy strategy, Func<Actor> childFactory) : Actor
    {
        private ActorRef _child = null!;

        public TaskCompletionSource ChildTerminated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override SupervisorStrategy SupervisorStrategy => strategy;

        protected override void PreStart()
        {
            _child = SpawnChild(childFactory);
            Watch(_child);
        }

        protected override void Receive(object message)
        {
            if (message is Terminated)
            {
                ChildTerminated.TrySetResult();
                return;
            }

            _child.Tell(message);
        }
    }
}
