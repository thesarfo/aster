namespace Aster.Tests;

public class BoundedMailboxTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static Task Within(Task task) => task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

    [Fact]
    public void KeepsOrderAcrossWrapAround()
    {
        var mailbox = new BoundedMailbox(4, OverflowPolicy.Fail);
        var popped = new List<int>();

        // Push 3, pop 3, ten times: the ring's start keeps moving past the end of the 4-slot array.
        var next = 0;
        for (var round = 0; round < 10; round++)
        {
            for (var i = 0; i < 3; i++)
            {
                mailbox.Push(next++);
            }

            while (mailbox.TryPop(out var message))
            {
                popped.Add((int)message);
            }
        }

        Assert.Equal(Enumerable.Range(0, 30), popped);
    }

    [Fact]
    public void DropPolicyKeepsTheOldestAndCountsTheRest()
    {
        var mailbox = new BoundedMailbox(2, OverflowPolicy.Drop);
        for (var i = 0; i < 5; i++)
        {
            mailbox.Push(i);
        }

        Assert.Equal(3, mailbox.Dropped);
        Assert.True(mailbox.TryPop(out var first));
        Assert.True(mailbox.TryPop(out var second));
        Assert.False(mailbox.TryPop(out _));
        Assert.Equal([0, 1], new[] { (int)first, (int)second });
    }

    [Fact]
    public void FailPolicyThrowsAndLeavesTheMailboxIntact()
    {
        var mailbox = new BoundedMailbox(2, OverflowPolicy.Fail);
        mailbox.Push("a");
        mailbox.Push("b");

        Assert.Throws<MailboxFullException>(() => mailbox.Push("c"));
        Assert.True(mailbox.TryPop(out var first));
        Assert.Equal("a", first);
        mailbox.Push("c");
    }

    [Fact]
    public void BlockPolicyWaitsUntilThereIsRoom()
    {
        var mailbox = new BoundedMailbox(1, OverflowPolicy.Block);
        mailbox.Push("first");

        var sender = new Thread(() => mailbox.Push("second"));
        sender.Start();

        Assert.False(sender.Join(TimeSpan.FromMilliseconds(200)), "sender should be blocked on a full mailbox");
        Assert.True(mailbox.TryPop(out var popped));
        Assert.Equal("first", popped);
        Assert.True(sender.Join(Timeout), "sender should resume once a slot frees up");
        Assert.True(mailbox.TryPop(out popped));
        Assert.Equal("second", popped);
    }

    [Fact]
    public async Task DroppedAndProcessedAddUpUnderOverload()
    {
        const int sent = 10_000;
        var mailbox = new BoundedMailbox(16, OverflowPolicy.Drop);
        using var system = new ActorSystem(new ActorSystemOptions { MailboxFactory = () => mailbox });
        var gate = new ManualResetEventSlim();
        var slow = new GatedCounter(gate);
        var actor = system.Spawn(() => slow);

        // The actor is stuck on the gate, so everything past the first few messages overflows.
        for (var i = 0; i < sent; i++)
        {
            actor.Tell(i);
        }
        gate.Set();

        var expected = sent - (int)mailbox.Dropped;
        await Within(slow.WaitFor(expected));
        Assert.True(mailbox.Dropped > 0);
        Assert.Equal(sent, slow.Processed + mailbox.Dropped);
    }

    [Fact]
    public async Task FailPolicySurfacesToTheSender()
    {
        var mailbox = new BoundedMailbox(4, OverflowPolicy.Fail);
        using var system = new ActorSystem(new ActorSystemOptions { MailboxFactory = () => mailbox });
        var gate = new ManualResetEventSlim();
        var slow = new GatedCounter(gate);
        var actor = system.Spawn(() => slow);

        var accepted = 0;
        var rejected = 0;
        for (var i = 0; i < 100; i++)
        {
            try
            {
                actor.Tell(i);
                accepted++;
            }
            catch (MailboxFullException)
            {
                rejected++;
            }
        }
        gate.Set();

        await Within(slow.WaitFor(accepted));
        Assert.True(rejected > 0);
        Assert.Equal(accepted, slow.Processed);
    }

    // Blocks on the gate for its first message, then counts everything.
    private sealed class GatedCounter(ManualResetEventSlim gate) : Actor
    {
        private int _processed;

        public int Processed => Volatile.Read(ref _processed);

        public async Task WaitFor(int count)
        {
            while (Processed < count)
            {
                await Task.Delay(5);
            }

            // Give any extra (unexpected) messages a moment to show up before the caller asserts.
            await Task.Delay(50);
        }

        protected override void Receive(object message)
        {
            gate.Wait();
            // Interlocked so the test thread reading Processed sees the latest count.
            Interlocked.Increment(ref _processed);
        }
    }
}
