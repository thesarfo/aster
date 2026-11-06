using BenchmarkDotNet.Attributes;

namespace Aster.Benchmarks;

// N actors pass one token around. Reported per hop. Stresses scheduling and cache locality
// more than ping-pong, because each hop touches a different actor's state.
[MemoryDiagnoser]
public class RingBenchmark
{
    private const int Size = 100;
    private const int Laps = 100;

    private ActorSystem _system = null!;
    private Node _first = null!;
    private ActorRef _second = null!;

    [GlobalSetup]
    public void Setup()
    {
        _system = new ActorSystem();
        var nodes = Enumerable.Range(0, Size).Select(_ => new Node()).ToList();
        var refs = nodes.Select(node => _system.Spawn(() => node)).ToList();
        for (var i = 0; i < Size; i++)
        {
            nodes[i].Next = refs[(i + 1) % Size];
        }

        _first = nodes[0];
        _first.Done = new ManualResetEventSlim();
        _second = refs[1];
    }

    [GlobalCleanup]
    public void Cleanup() => _system.Dispose();

    [Benchmark(OperationsPerInvoke = Size * Laps)]
    public void Hop()
    {
        _first.Arm(Laps);
        _second.Tell(Token.Instance);
        _first.Done!.Wait();
    }

    private sealed class Token
    {
        public static readonly Token Instance = new();
    }

    private sealed class Node : Actor
    {
        private int _lapsLeft;

        public ActorRef Next { get; set; } = null!;

        // Only the first node has this. It closes each lap and counts them down.
        public ManualResetEventSlim? Done { get; set; }

        public void Arm(int laps)
        {
            Done!.Reset();
            _lapsLeft = laps;
        }

        protected override void Receive(object message)
        {
            if (Done is not null && --_lapsLeft == 0)
            {
                Done.Set();
                return;
            }

            Next.Tell(message);
        }
    }
}
