namespace Aster.Tests;

// With several workers, two threads can now race for the same actor. These tests use many actors
// and many senders so the workers really do run in parallel.
public class MultiWorkerTests
{
    private const int Workers = 4;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static Task Within(Task task) => task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

    private static ActorSystemOptions Options(string mailbox, SchedulerKind scheduler) =>
        new() { WorkerCount = Workers, Scheduler = scheduler, MailboxFactory = () => Mailboxes.Create(mailbox) };

    [Theory]
    [InlineData("lock", SchedulerKind.SharedQueue)]
    [InlineData("mpsc", SchedulerKind.SharedQueue)]
    [InlineData("bounded", SchedulerKind.SharedQueue)]
    [InlineData("lock", SchedulerKind.WorkStealing)]
    [InlineData("mpsc", SchedulerKind.WorkStealing)]
    [InlineData("bounded", SchedulerKind.WorkStealing)]
    public async Task NoActorRunsOnTwoWorkersAtOnce(string mailbox, SchedulerKind scheduler)
    {
        const int actors = 16;
        const int senders = 8;
        const int perSenderPerActor = 2_000;
        using var system = new ActorSystem(Options(mailbox, scheduler));

        var probes = Enumerable.Range(0, actors).Select(_ => new OverlapProbe(senders * perSenderPerActor)).ToList();
        var refs = probes.Select(probe => system.Spawn(() => probe)).ToList();

        RunSenders(senders, _ =>
        {
            for (var i = 0; i < perSenderPerActor; i++)
            {
                foreach (var actor in refs)
                {
                    actor.Tell(i);
                }
            }
        });

        await Within(Task.WhenAll(probes.Select(p => p.Done.Task)));
        Assert.All(probes, probe => Assert.False(probe.Overlapped));
    }

    [Theory]
    [InlineData("lock", SchedulerKind.SharedQueue)]
    [InlineData("mpsc", SchedulerKind.SharedQueue)]
    [InlineData("bounded", SchedulerKind.SharedQueue)]
    [InlineData("lock", SchedulerKind.WorkStealing)]
    [InlineData("mpsc", SchedulerKind.WorkStealing)]
    [InlineData("bounded", SchedulerKind.WorkStealing)]
    public async Task EachSendersMessagesArriveInOrder(string mailbox, SchedulerKind scheduler)
    {
        const int senders = 8;
        const int perSender = 20_000;
        using var system = new ActorSystem(Options(mailbox, scheduler));
        var checker = new OrderChecker(senders, perSender);
        var actor = system.Spawn(() => checker);

        RunSenders(senders, sender =>
        {
            for (var seq = 0; seq < perSender; seq++)
            {
                actor.Tell(new Numbered(sender, seq));
            }
        });

        await Within(checker.Done.Task);
        Assert.Equal(0, checker.OutOfOrder);
    }

    // Every message crosses to whichever worker is free, so a lost wakeup would leave the ball
    // stuck in a mailbox and the test would time out.
    [Theory]
    [InlineData("lock", SchedulerKind.SharedQueue)]
    [InlineData("mpsc", SchedulerKind.SharedQueue)]
    [InlineData("bounded", SchedulerKind.SharedQueue)]
    [InlineData("lock", SchedulerKind.WorkStealing)]
    [InlineData("mpsc", SchedulerKind.WorkStealing)]
    [InlineData("bounded", SchedulerKind.WorkStealing)]
    public async Task PingPongAcrossWorkersNeverStalls(string mailbox, SchedulerKind scheduler)
    {
        const int pairs = 8;
        const int roundTrips = 20_000;
        using var system = new ActorSystem(Options(mailbox, scheduler));

        var done = Enumerable.Range(0, pairs).Select(_ => new TaskCompletionSource()).ToList();
        foreach (var tcs in done)
        {
            var echo = system.Spawn(() => new Echo());
            var counter = system.Spawn(() => new Counter(echo, roundTrips, tcs));
            counter.Tell(Go.Instance);
        }

        await Within(Task.WhenAll(done.Select(d => d.Task)));
    }

    private static void RunSenders(int count, Action<int> send)
    {
        var threads = Enumerable.Range(0, count).Select(i => new Thread(() => send(i))).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
    }

    private sealed class OverlapProbe(int expected) : Actor
    {
        private int _inFlight;
        private int _processed;

        public bool Overlapped { get; private set; }
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void Receive(object message)
        {
            if (Interlocked.Increment(ref _inFlight) > 1)
            {
                Overlapped = true;
            }

            Thread.SpinWait(20);
            Interlocked.Decrement(ref _inFlight);

            if (++_processed == expected)
            {
                Done.SetResult();
            }
        }
    }

    private sealed record Numbered(int Sender, int Seq);

    private sealed class OrderChecker(int senders, int perSender) : Actor
    {
        private readonly int[] _next = new int[senders];
        private int _processed;

        public int OutOfOrder { get; private set; }
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void Receive(object message)
        {
            var (sender, seq) = (Numbered)message;
            if (seq != _next[sender])
            {
                OutOfOrder++;
            }
            _next[sender] = seq + 1;

            if (++_processed == senders * perSender)
            {
                Done.SetResult();
            }
        }
    }

    private sealed class Go
    {
        public static readonly Go Instance = new();
    }

    private sealed record Reply(ActorRef To);

    private sealed class Counter(ActorRef echo, int roundTrips, TaskCompletionSource done) : Actor
    {
        private int _remaining = roundTrips;

        protected override void Receive(object message)
        {
            if (message is not Go && --_remaining == 0)
            {
                done.SetResult();
                return;
            }

            echo.Tell(new Reply(Self));
        }
    }

    private sealed class Echo : Actor
    {
        protected override void Receive(object message) => ((Reply)message).To.Tell(message);
    }
}
