using BenchmarkDotNet.Attributes;

namespace Aster.Benchmarks;

// K sender threads flood one actor. Shows how each mailbox holds up as more threads push into it
// at once. The total message count stays fixed, so the result is ns per message whatever K is.
//
// Throughput (messages per actor turn) comes from the ASTER_THROUGHPUT environment variable, so a
// run config can change it without new benchmark cases. Unset means 1.
[MemoryDiagnoser]
public class FanInBenchmark
{
    private const int TotalMessages = 40_000;

    [Params("lock", "mpsc")]
    public string Mailbox { get; set; } = "";

    [Params(1, 2, 4, 8)]
    public int Senders { get; set; }

    private ActorSystem _system = null!;
    private Receiver _receiver = null!;
    private ActorRef _target = null!;
    private Barrier _start = null!;
    private Thread[] _threads = null!;
    private volatile bool _stopping;

    [GlobalSetup]
    public void Setup()
    {
        _system = new ActorSystem(new ActorSystemOptions
        {
            Throughput = int.Parse(Environment.GetEnvironmentVariable("ASTER_THROUGHPUT") ?? "1"),
            MailboxFactory = Mailbox switch
            {
                "lock" => () => new LockMailbox(),
                "mpsc" => () => new MpscMailbox(),
                _ => throw new ArgumentOutOfRangeException(nameof(Mailbox), Mailbox, null),
            },
        });
        _receiver = new Receiver();
        _target = _system.Spawn(() => _receiver);

        // Sender threads live for the whole run and wait at the barrier between invocations,
        // so thread start-up isn't part of the measurement.
        _start = new Barrier(Senders + 1);
        var perSender = TotalMessages / Senders;
        _threads = Enumerable.Range(0, Senders)
            .Select(_ => new Thread(() =>
            {
                while (true)
                {
                    _start.SignalAndWait();
                    if (_stopping)
                    {
                        return;
                    }

                    for (var i = 0; i < perSender; i++)
                    {
                        _target.Tell(Message.Instance);
                    }
                }
            }) { IsBackground = true })
            .ToArray();
        foreach (var thread in _threads)
        {
            thread.Start();
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _stopping = true;
        _start.SignalAndWait();
        foreach (var thread in _threads)
        {
            thread.Join();
        }
        _system.Dispose();
    }

    [Benchmark(OperationsPerInvoke = TotalMessages)]
    public void Send()
    {
        _receiver.Arm(TotalMessages);
        _start.SignalAndWait();
        _receiver.Done.Wait();
    }

    private sealed class Message
    {
        public static readonly Message Instance = new();
    }

    private sealed class Receiver : Actor
    {
        private int _remaining;

        public ManualResetEventSlim Done { get; } = new();

        public void Arm(int messages)
        {
            Done.Reset();
            _remaining = messages;
        }

        protected override void Receive(object message)
        {
            if (--_remaining == 0)
            {
                Done.Set();
            }
        }
    }
}
