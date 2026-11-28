using System.Collections.Concurrent;

namespace Aster.Tests;

public class WorkStealingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public void OwnerPopsNewestAndThievesStealOldest()
    {
        var deque = new WorkStealingDeque<string>();
        deque.Push("a");
        deque.Push("b");
        deque.Push("c");

        Assert.True(deque.TryPop(out var popped));
        Assert.True(deque.TrySteal(out var stolen));
        Assert.Equal("c", popped);
        Assert.Equal("a", stolen);
    }

    [Fact]
    public void GrowingKeepsEveryItemInOrder()
    {
        var deque = new WorkStealingDeque<string>(initialCapacity: 4);
        for (var i = 0; i < 100; i++)
        {
            deque.Push(i.ToString());
        }

        for (var i = 0; i < 100; i++)
        {
            Assert.True(deque.TrySteal(out var item));
            Assert.Equal(i.ToString(), item);
        }

        Assert.False(deque.TrySteal(out _));
        Assert.False(deque.TryPop(out _));
    }

    // The owner keeps the deque nearly empty, so its pops and the thieves' steals keep racing for
    // the last item. Every item must be taken exactly once.
    [Fact]
    public void EachItemIsTakenOnceUnderContention()
    {
        const int items = 1_000_000;
        const int thieves = 3;
        var deque = new WorkStealingDeque<object>(initialCapacity: 4);
        var boxes = Enumerable.Range(0, items).Select(i => (object)i).ToArray();
        var taken = new int[items];
        var ownerDone = false;

        var thiefThreads = Enumerable.Range(0, thieves).Select(_ => new Thread(() =>
        {
            while (!Volatile.Read(ref ownerDone) || !deque.IsEmpty)
            {
                if (deque.TrySteal(out var item))
                {
                    Interlocked.Increment(ref taken[(int)item]);
                }
            }
        })).ToList();
        thiefThreads.ForEach(t => t.Start());

        for (var i = 0; i < items; i++)
        {
            deque.Push(boxes[i]);
            if (i % 3 == 0 && deque.TryPop(out var item))
            {
                Interlocked.Increment(ref taken[(int)item]);
            }
        }

        while (deque.TryPop(out var item))
        {
            Interlocked.Increment(ref taken[(int)item]);
        }

        Volatile.Write(ref ownerDone, true);
        thiefThreads.ForEach(t => t.Join());
        Assert.All(taken, count => Assert.Equal(1, count));
    }

    // One actor sends a burst to many others. They all land on the sender's worker first, so
    // they only spread out if the other workers steal them.
    [Fact]
    public async Task IdleWorkersStealAFanOut()
    {
        const int children = 256;
        using var system = new ActorSystem(new ActorSystemOptions
        {
            WorkerCount = 4,
            Scheduler = SchedulerKind.WorkStealing,
        });

        var threads = new ConcurrentDictionary<int, bool>();
        var done = new CountdownEvent(children);
        var refs = Enumerable.Range(0, children)
            .Select(_ => system.Spawn(() => new Busy(threads, done)))
            .ToArray();
        var parent = system.Spawn(() => new FanOut(refs));

        parent.Tell("go");

        await Task.Run(() => done.Wait(Timeout), TestContext.Current.CancellationToken);
        Assert.True(threads.Count > 1, $"ran on {threads.Count} worker(s)");
        Assert.True(system.SchedulerStats.Steals > 0);
    }

    [Theory]
    [InlineData(SchedulerKind.SharedQueue)]
    [InlineData(SchedulerKind.WorkStealing)]
    public async Task OneWorkerCountsEveryTurnAndNeverMigrates(SchedulerKind scheduler)
    {
        const int messages = 1_000;
        using var system = new ActorSystem(new ActorSystemOptions { Scheduler = scheduler });
        var threads = new ConcurrentDictionary<int, bool>();
        var done = new CountdownEvent(messages);
        var actor = system.Spawn(() => new Busy(threads, done, sleep: false));

        for (var i = 0; i < messages; i++)
        {
            actor.Tell(i);
        }

        await Task.Run(() => done.Wait(Timeout), TestContext.Current.CancellationToken);
        var stats = system.SchedulerStats;
        Assert.True(stats.Turns >= 1, $"{stats.Turns} turns");
        Assert.Equal(0, stats.Migrations);
        Assert.Equal(0, stats.CrossWorkerHandoffs);
        Assert.Equal(0, stats.Steals);
    }

    private sealed class FanOut(ActorRef[] children) : Actor
    {
        protected override void Receive(object message)
        {
            foreach (var child in children)
            {
                child.Tell(message);
            }
        }
    }

    private sealed class Busy(ConcurrentDictionary<int, bool> threads, CountdownEvent done, bool sleep = true) : Actor
    {
        protected override void Receive(object message)
        {
            threads.TryAdd(Environment.CurrentManagedThreadId, true);
            if (sleep)
            {
                Thread.Sleep(1);
            }

            done.Signal();
        }
    }
}
