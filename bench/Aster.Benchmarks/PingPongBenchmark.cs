using BenchmarkDotNet.Attributes;

namespace Aster.Benchmarks;

// Two actors, one message in flight. Reported per round trip. The ball is a single preallocated
// object, so Allocated shows only what the runtime itself allocates per message.
[MemoryDiagnoser]
public class PingPongBenchmark
{
    private const int RoundTrips = 10_000;

    private ActorSystem _system = null!;
    private Pinger _pinger = null!;
    private ActorRef _ping = null!;

    [GlobalSetup]
    public void Setup()
    {
        _system = new ActorSystem();
        var ponger = new Ponger();
        var pong = _system.Spawn(() => ponger);
        _pinger = new Pinger(pong);
        _ping = _system.Spawn(() => _pinger);
        ponger.Ping = _ping;
    }

    [GlobalCleanup]
    public void Cleanup() => _system.Dispose();

    [Benchmark(OperationsPerInvoke = RoundTrips)]
    public void RoundTrip()
    {
        _pinger.Arm(RoundTrips);
        _ping.Tell(Ball.Instance);
        _pinger.Done.Wait();
    }

    private sealed class Ball
    {
        public static readonly Ball Instance = new();
    }

    private sealed class Pinger(ActorRef pong) : Actor
    {
        private int _remaining;

        public ManualResetEventSlim Done { get; } = new();

        public void Arm(int roundTrips)
        {
            Done.Reset();
            _remaining = roundTrips;
        }

        protected override void Receive(object message)
        {
            // The first ball comes from the benchmark itself; every later one is a reply.
            if (--_remaining < 0)
            {
                Done.Set();
                return;
            }

            pong.Tell(Ball.Instance);
        }
    }

    private sealed class Ponger : Actor
    {
        public ActorRef Ping { get; set; } = null!;

        protected override void Receive(object message) => Ping.Tell(Ball.Instance);
    }
}
