using BenchmarkDotNet.Attributes;

namespace Aster.Benchmarks;

// Shared run queue against work stealing, on two kinds of load.
//
// Ring: 64 tokens hop around a ring of 1,000 actors. Work starts spread out and stays spread out,
// so every worker always has something to do. Reported per hop.
//
// FanOut: one actor sends a round of work to 1,000 children, then the next round, 20 rounds in all.
// Every message starts on the parent's worker, and one child in 16 does 16 times the work of the
// rest. Reported per child message.
//
// FanOutLight: the same, with a tenth of the work per child, so scheduling cost is a bigger share.
//
// Workers and throughput come from ASTER_WORKERS and ASTER_THROUGHPUT. Unset means 4 workers and
// throughput 1.
[MemoryDiagnoser]
public class SchedulerBenchmark
{
    private const int RingActors = 1_000;
    private const int Tokens = 64;
    private const int HopsPerToken = 3_125;

    private const int Children = 1_000;
    private const int Rounds = 20;
    private const int LightSpins = 100;
    private const int HeavySpins = LightSpins * 16;
    private const int SpinDivisorForLight = 10;

    [Params(SchedulerKind.SharedQueue, SchedulerKind.WorkStealing)]
    public SchedulerKind Scheduler { get; set; }

    private ActorSystem _system = null!;
    private CountdownEvent _done = null!;

    private ActorRef[] _ring = null!;
    private Token[] _tokens = null!;

    private ActorRef _parent = null!;

    [GlobalSetup(Target = nameof(Ring))]
    public void SetupRing()
    {
        _system = NewSystem();
        var nodes = Enumerable.Range(0, RingActors).Select(_ => new Node()).ToArray();
        _ring = nodes.Select(node => _system.Spawn(() => node)).ToArray();

        var order = Enumerable.Range(0, RingActors).ToArray();
        new Random(42).Shuffle(order);
        for (var i = 0; i < RingActors; i++)
        {
            nodes[order[i]].Next = _ring[order[(i + 1) % RingActors]];
        }

        _done = new CountdownEvent(Tokens);
        _tokens = Enumerable.Range(0, Tokens).Select(_ => new Token(_done)).ToArray();
    }

    [GlobalSetup(Target = nameof(FanOut))]
    public void SetupFanOut() => SetupFanOut(spinDivisor: 1);

    [GlobalSetup(Target = nameof(FanOutLight))]
    public void SetupFanOutLight() => SetupFanOut(SpinDivisorForLight);

    private void SetupFanOut(int spinDivisor)
    {
        _system = NewSystem();
        _done = new CountdownEvent(Children * Rounds);
        var children = Enumerable.Range(0, Children)
            .Select(i => _system.Spawn(() => new Worker((i % 16 == 0 ? HeavySpins : LightSpins) / spinDivisor, _done)))
            .ToArray();
        _parent = _system.Spawn(() => new Parent(children));
    }

    [GlobalCleanup]
    public void Cleanup() => _system.Dispose();

    [Benchmark(OperationsPerInvoke = Tokens * HopsPerToken)]
    public void Ring()
    {
        _done.Reset();
        for (var t = 0; t < Tokens; t++)
        {
            _tokens[t].HopsLeft = HopsPerToken;
            _ring[t * RingActors / Tokens].Tell(_tokens[t]);
        }
        _done.Wait();
    }

    [Benchmark(OperationsPerInvoke = Children * Rounds)]
    public void FanOut()
    {
        _done.Reset();
        _parent.Tell(new Round(Rounds));
        _done.Wait();
    }

    [Benchmark(OperationsPerInvoke = Children * Rounds)]
    public void FanOutLight() => FanOut();

    private ActorSystem NewSystem() => new(new ActorSystemOptions
    {
        WorkerCount = EnvInt("ASTER_WORKERS", 4),
        Throughput = EnvInt("ASTER_THROUGHPUT", 1),
        Scheduler = Scheduler,
    });

    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : fallback;

    private sealed class Token(CountdownEvent done)
    {
        public int HopsLeft;

        public void Finish() => done.Signal();
    }

    private sealed class Node : Actor
    {
        public ActorRef Next { get; set; } = null!;

        protected override void Receive(object message)
        {
            var token = (Token)message;
            if (--token.HopsLeft == 0)
            {
                token.Finish();
                return;
            }

            Next.Tell(token);
        }
    }

    private sealed record Round(int Left);

    private sealed class Work
    {
        public static readonly Work Instance = new();
    }

    private sealed class Parent(ActorRef[] children) : Actor
    {
        protected override void Receive(object message)
        {
            var round = (Round)message;
            foreach (var child in children)
            {
                child.Tell(Work.Instance);
            }

            if (round.Left > 1)
            {
                Self.Tell(new Round(round.Left - 1));
            }
        }
    }

    private sealed class Worker(int spins, CountdownEvent done) : Actor
    {
        protected override void Receive(object message)
        {
            Thread.SpinWait(spins);
            done.Signal();
        }
    }
}
