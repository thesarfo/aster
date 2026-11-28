namespace Aster.Tests;

// The long run: 100 million messages through many actors on several workers, checking the two
// promises the runtime makes. Takes minutes, so it only runs when asked:
//   dotnet test -c Release -- --explicit only
public class StressTests
{
    private const int Workers = 4;
    private const int Senders = 8;
    private const int Actors = 1_000;
    private const long TotalMessages = 100_000_000;

    // Senders pause while this many messages are queued, so mailboxes can't grow without bound.
    private const long MaxInFlight = 1_000_000;

    [Theory(Explicit = true)]
    [InlineData("lock", SchedulerKind.SharedQueue)]
    [InlineData("mpsc", SchedulerKind.SharedQueue)]
    [InlineData("lock", SchedulerKind.WorkStealing)]
    [InlineData("mpsc", SchedulerKind.WorkStealing)]
    public async Task HundredMillionMessagesKeepOrderAndExclusivity(string mailbox, SchedulerKind scheduler)
    {
        var options = new ActorSystemOptions
        {
            WorkerCount = Workers,
            Scheduler = scheduler,
            Throughput = 32,
            MailboxFactory = () => Mailboxes.Create(mailbox),
        };
        using var system = new ActorSystem(options);

        var inFlight = new InFlight();
        var checkers = Enumerable.Range(0, Actors).Select(_ => new Checker(inFlight)).ToList();
        var refs = checkers.Select(checker => system.Spawn(() => checker)).ToList();

        var perSender = TotalMessages / Senders;
        var threads = Enumerable.Range(0, Senders)
            .Select(sender => new Thread(() =>
            {
                // Each actor gets its own sequence from each sender, so order is checked per pair.
                var seqs = new int[Actors];
                for (long i = 0; i < perSender; i++)
                {
                    while (Interlocked.Read(ref inFlight.Count) >= MaxInFlight)
                    {
                        Thread.Yield();
                    }

                    var actor = (int)(i % Actors);
                    Interlocked.Increment(ref inFlight.Count);
                    refs[actor].Tell(new Numbered(sender, seqs[actor]++));
                }
            }))
            .ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        await inFlight.Drained.Task.WaitAsync(TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);
        Assert.Equal(TotalMessages, checkers.Sum(c => c.Processed));
        Assert.All(checkers, c => Assert.Equal(0, c.OutOfOrder));
        Assert.All(checkers, c => Assert.False(c.Overlapped));
    }

    private sealed record Numbered(int Sender, int Seq);

    private sealed class InFlight
    {
        public long Count;
        public long Done;
        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Checker(InFlight inFlight) : Actor
    {
        private readonly int[] _next = new int[Senders];
        private int _running;

        public long Processed { get; private set; }
        public int OutOfOrder { get; private set; }
        public bool Overlapped { get; private set; }

        protected override void Receive(object message)
        {
            if (Interlocked.Increment(ref _running) > 1)
            {
                Overlapped = true;
            }

            var (sender, seq) = (Numbered)message;
            if (seq != _next[sender])
            {
                OutOfOrder++;
            }
            _next[sender] = seq + 1;
            Processed++;

            Interlocked.Decrement(ref _running);
            Interlocked.Decrement(ref inFlight.Count);
            if (Interlocked.Increment(ref inFlight.Done) == TotalMessages)
            {
                inFlight.Drained.SetResult();
            }
        }
    }
}
