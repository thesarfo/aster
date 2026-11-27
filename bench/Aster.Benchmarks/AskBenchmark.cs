using BenchmarkDotNet.Attributes;

namespace Aster.Benchmarks;

// What an Ask costs compared with a plain Tell. Every Ask creates a reply address, a task, a
// timeout on the timer wheel (cancelled when the reply lands) and an await.
//
// One: a caller outside the actor system asks and waits, one at a time. This is the full round
//   trip, including waking a worker and resuming the caller on the thread pool.
// Concurrent: 1,000 asks in flight at once to 8 actors on 4 workers, reported per ask.
[MemoryDiagnoser]
public class AskBenchmark
{
    private const int InFlight = 1_000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private ActorSystem _system = null!;
    private ActorRef[] _actors = null!;
    private readonly Task<int>[] _tasks = new Task<int>[InFlight];

    [GlobalSetup]
    public void Setup()
    {
        _system = new ActorSystem(new ActorSystemOptions { WorkerCount = 4 });
        _actors = Enumerable.Range(0, 8).Select(_ => _system.Spawn(() => new Replier())).ToArray();
    }

    [GlobalCleanup]
    public void Cleanup() => _system.Dispose();

    [Benchmark]
    public Task<int> One() => _actors[0].Ask<int>(replyTo => new Get(replyTo), Timeout);

    [Benchmark(OperationsPerInvoke = InFlight)]
    public async Task Concurrent()
    {
        for (var i = 0; i < InFlight; i++)
        {
            _tasks[i] = _actors[i & 7].Ask<int>(replyTo => new Get(replyTo), Timeout);
        }

        await Task.WhenAll(_tasks);
    }

    private sealed record Get(ActorRef ReplyTo);

    private sealed class Replier : Actor
    {
        private static readonly object Answer = 42;

        protected override void Receive(object message) => ((Get)message).ReplyTo.Tell(Answer);
    }
}
