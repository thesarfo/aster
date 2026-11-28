using BenchmarkDotNet.Attributes;

namespace Aster.Benchmarks;

// Tokens hop around a ring of N actors on several workers. The ring visits actors in a shuffled
// order, so as N grows the next actor is less and less likely to be in cache. Reported per hop.
//
// Workers, throughput and scheduler come from ASTER_WORKERS, ASTER_THROUGHPUT and ASTER_SCHEDULER,
// so a run config can change them. Unset means 4 workers, throughput 1 and the shared queue.
[MemoryDiagnoser]
public class ActorCountBenchmark
{
    private const int Tokens = 64;
    private const int HopsPerToken = 3_125;

    [Params(10, 100, 1_000, 10_000, 100_000)]
    public int Actors { get; set; }

    private ActorSystem _system = null!;
    private Node[] _nodes = null!;
    private ActorRef[] _refs = null!;
    private Token[] _tokens = null!;
    private CountdownEvent _done = null!;

    [GlobalSetup]
    public void Setup()
    {
        _system = new ActorSystem(new ActorSystemOptions
        {
            WorkerCount = EnvInt("ASTER_WORKERS", 4),
            Throughput = EnvInt("ASTER_THROUGHPUT", 1),
            Scheduler = Enum.TryParse<SchedulerKind>(Environment.GetEnvironmentVariable("ASTER_SCHEDULER"), out var kind)
                ? kind
                : SchedulerKind.SharedQueue,
        });

        _nodes = new Node[Actors];
        _refs = new ActorRef[Actors];
        for (var i = 0; i < Actors; i++)
        {
            var node = new Node();
            _nodes[i] = node;
            _refs[i] = _system.Spawn(() => node);
        }

        // One cycle through every actor in a fixed random order (same seed every run).
        var order = Enumerable.Range(0, Actors).ToArray();
        new Random(42).Shuffle(order);
        for (var i = 0; i < Actors; i++)
        {
            _nodes[order[i]].Next = _refs[order[(i + 1) % Actors]];
        }

        _done = new CountdownEvent(Tokens);
        _tokens = Enumerable.Range(0, Tokens).Select(_ => new Token(_done)).ToArray();
    }

    [GlobalCleanup]
    public void Cleanup() => _system.Dispose();

    [Benchmark(OperationsPerInvoke = Tokens * HopsPerToken)]
    public void Hop()
    {
        _done.Reset();
        for (var t = 0; t < Tokens; t++)
        {
            _tokens[t].HopsLeft = HopsPerToken;
            // Spread the tokens out so they start on different actors.
            _refs[(int)((long)t * Actors / Tokens)].Tell(_tokens[t]);
        }
        _done.Wait();
    }

    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : fallback;

    // A token is only ever held by one actor, and handing it over goes through a mailbox, so
    // mutating it in place is safe.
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
}
