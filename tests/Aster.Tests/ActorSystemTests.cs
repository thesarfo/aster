namespace Aster.Tests;

public class ActorSystemTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static Task Within(Task task) => task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

    [Fact]
    public async Task DeliversMessagesFromOneSenderInSendOrder()
    {
        const int count = 10_000;
        using var system = new ActorSystem();
        var recorder = new Recorder(count);
        var actor = system.Spawn(() => recorder);

        for (var i = 0; i < count; i++)
        {
            actor.Tell(i);
        }

        await Within(recorder.Done.Task);
        Assert.Equal(Enumerable.Range(0, count), recorder.Received.Cast<int>());
    }

    [Fact]
    public async Task NeverRunsOneActorOnTwoThreadsAtOnce()
    {
        const int senders = 4;
        const int perSender = 10_000;
        using var system = new ActorSystem();
        var probe = new ExclusivityProbe(senders * perSender);
        var actor = system.Spawn(() => probe);

        var threads = Enumerable.Range(0, senders)
            .Select(_ => new Thread(() =>
            {
                for (var i = 0; i < perSender; i++)
                {
                    actor.Tell(i);
                }
            }))
            .ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        await Within(probe.Done.Task);
        Assert.Equal(1, probe.MaxInFlight);
    }

    [Fact]
    public async Task PingPongCompletesEveryRoundTrip()
    {
        const int roundTrips = 100_000;
        using var system = new ActorSystem();
        var done = new TaskCompletionSource();
        var pong = system.Spawn(() => new Ponger());
        var ping = system.Spawn(() => new Pinger(pong, roundTrips, done));

        ping.Tell(Start.Instance);

        await Within(done.Task);
    }

    [Fact]
    public async Task TokenGoesRoundTheRingForEveryLap()
    {
        const int size = 100;
        const int laps = 1_000;
        using var system = new ActorSystem();
        var done = new TaskCompletionSource();

        var nodes = Enumerable.Range(0, size).Select(_ => new RingNode()).ToList();
        var refs = nodes.Select(node => system.Spawn(() => node)).ToList();
        for (var i = 0; i < size; i++)
        {
            nodes[i].Next = refs[(i + 1) % size];
        }
        nodes[0].Done = done;

        // The token starts just past node 0, so each arrival at node 0 is one finished lap.
        refs[1].Tell(new Token(laps));

        await Within(done.Task);
        Assert.Equal(laps, nodes[0].Seen);
        Assert.All(nodes.Skip(1), node => Assert.Equal(laps, node.Seen));
    }

    [Fact]
    public async Task ThrowingActorIsReportedAndOthersKeepRunning()
    {
        var errors = new List<Exception>();
        using var system = new ActorSystem(new ActorSystemOptions { OnError = e => errors.Add(e) });
        var thrower = new Recorder(1, throwOn: "boom");
        var bystander = new Recorder(1);
        var throwerRef = system.Spawn(() => thrower);
        var bystanderRef = system.Spawn(() => bystander);

        throwerRef.Tell("boom");
        throwerRef.Tell("after");
        bystanderRef.Tell("hello");

        await Within(Task.WhenAll(thrower.Done.Task, bystander.Done.Task));
        Assert.Single(errors);
        Assert.Equal(["after"], thrower.Received);
        Assert.Equal(["hello"], bystander.Received);
    }

    private sealed class Recorder(int expected, object? throwOn = null) : Actor
    {
        public List<object> Received { get; } = [];
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void Receive(object message)
        {
            if (message.Equals(throwOn))
            {
                throw new InvalidOperationException("boom");
            }

            Received.Add(message);
            if (Received.Count == expected)
            {
                Done.SetResult();
            }
        }
    }

    private sealed class ExclusivityProbe(int expected) : Actor
    {
        private int _inFlight;
        private int _processed;

        public int MaxInFlight { get; private set; }
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void Receive(object message)
        {
            var now = Interlocked.Increment(ref _inFlight);
            MaxInFlight = Math.Max(MaxInFlight, now);
            Thread.SpinWait(20);
            Interlocked.Decrement(ref _inFlight);

            if (++_processed == expected)
            {
                Done.SetResult();
            }
        }
    }

    private sealed record Start
    {
        public static readonly Start Instance = new();
    }

    private sealed record Ball(ActorRef ReplyTo);

    private sealed class Pinger(ActorRef pong, int roundTrips, TaskCompletionSource done) : Actor
    {
        private int _remaining = roundTrips;

        protected override void Receive(object message)
        {
            if (message is Ball && --_remaining == 0)
            {
                done.SetResult();
                return;
            }

            pong.Tell(new Ball(Self));
        }
    }

    private sealed class Ponger : Actor
    {
        protected override void Receive(object message)
        {
            if (message is Ball ball)
            {
                ball.ReplyTo.Tell(new Ball(Self));
            }
        }
    }

    private sealed record Token(int LapsLeft);

    private sealed class RingNode : Actor
    {
        public ActorRef Next { get; set; } = null!;
        public TaskCompletionSource? Done { get; set; }
        public int Seen { get; private set; }

        protected override void Receive(object message)
        {
            var token = (Token)message;
            Seen++;

            // Node 0 closes each lap, so it counts laps down.
            var lapsLeft = Done is null ? token.LapsLeft : token.LapsLeft - 1;
            if (Done is not null && lapsLeft == 0)
            {
                Done.SetResult();
                return;
            }

            Next.Tell(new Token(lapsLeft));
        }
    }
}
