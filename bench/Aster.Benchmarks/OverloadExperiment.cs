using System.Diagnostics;
using System.Text.Json;

namespace Aster.Benchmarks;

// What each overflow policy does to latency when one actor gets more work than it can handle.
//
// A sender thread sends on a fixed schedule ("open loop"): message i is due at start + i / rate,
// whether or not the actor is keeping up. Latency is measured from that due time to when the actor
// starts the message. Measuring from the due time matters for the Block policy: if the sender is
// stuck waiting for room, its later messages go out late, and that lateness counts. Measuring from
// the actual send would hide it (the "coordinated omission" mistake).
//
// Run: dotnet run -c Release --project bench/Aster.Benchmarks -- overload out=<dir> [key=value ...]
internal static class OverloadExperiment
{
    private sealed record Settings(
        string[] Policies, double[] Loads, int Capacity, double ServiceMicros, double Seconds, double WarmupSeconds, int Runs);

    private sealed record Result(
        string Policy, double Load, int Run, long Due, long Accepted, long Dropped, long Failed,
        double SenderBehindMs, double P50Us, double P95Us, double P99Us, double P999Us, double MaxUs);

    public static void Run(string[] args)
    {
        var options = args.Select(a => a.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var settings = new Settings(
            Policies: Get(options, "policies", "unbounded,block,drop,fail").Split(','),
            Loads: Get(options, "loads", "0.8,1.5").Split(',').Select(double.Parse).ToArray(),
            Capacity: int.Parse(Get(options, "capacity", "1024")),
            ServiceMicros: double.Parse(Get(options, "service-us", "2")),
            Seconds: double.Parse(Get(options, "seconds", "5")),
            WarmupSeconds: double.Parse(Get(options, "warmup-seconds", "1")),
            Runs: int.Parse(Get(options, "runs", "3")));
        var outDir = options["out"];

        Console.WriteLine(settings);
        Console.WriteLine("policy     load  run       due   dropped    failed  behind_ms    p50_us    p99_us  p99.9_us    max_us");
        var results = new List<Result>();
        foreach (var load in settings.Loads)
        {
            foreach (var policy in settings.Policies)
            {
                for (var run = 1; run <= settings.Runs; run++)
                {
                    var r = RunOne(settings, policy, load, run);
                    results.Add(r);
                    Console.WriteLine(
                        $"{r.Policy,-9} {r.Load,5} {r.Run,4} {r.Due,9} {r.Dropped,9} {r.Failed,9} {r.SenderBehindMs,10:F1} " +
                        $"{r.P50Us,9:F1} {r.P99Us,9:F1} {r.P999Us,9:F1} {r.MaxUs,9:F1}");
                }
            }
        }

        File.WriteAllText(
            Path.Combine(outDir, "overload.json"),
            JsonSerializer.Serialize(new { settings, results }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static Result RunOne(Settings s, string policy, double load, int run)
    {
        var ticksPerMicro = Stopwatch.Frequency / 1_000_000.0;
        var serviceTicks = (long)(s.ServiceMicros * ticksPerMicro);
        // "Load" is relative to the nominal service rate: 1.0 means one message per service time.
        // Real capacity is a bit lower because the runtime adds its own cost per message.
        var ticksBetweenSends = s.ServiceMicros / load * ticksPerMicro;
        var due = (long)((s.WarmupSeconds + s.Seconds) * 1_000_000 * load / s.ServiceMicros);

        BoundedMailbox? bounded = policy switch
        {
            "unbounded" => null,
            "block" => new BoundedMailbox(s.Capacity, OverflowPolicy.Block),
            "drop" => new BoundedMailbox(s.Capacity, OverflowPolicy.Drop),
            "fail" => new BoundedMailbox(s.Capacity, OverflowPolicy.Fail),
            _ => throw new ArgumentOutOfRangeException(nameof(policy), policy, null),
        };

        using var system = new ActorSystem(new ActorSystemOptions
        {
            MailboxFactory = () => bounded ?? (IMailbox)new LockMailbox(),
        });

        var start = Stopwatch.GetTimestamp();
        var warmupEnd = start + (long)(s.WarmupSeconds * Stopwatch.Frequency);
        var worker = new SlowWorker(serviceTicks, warmupEnd, (int)due);
        var actor = system.Spawn(() => worker);

        long failed = 0;
        long lastDue = 0;
        for (long i = 0; i < due; i++)
        {
            lastDue = start + (long)(i * ticksBetweenSends);
            while (Stopwatch.GetTimestamp() < lastDue)
            {
                Thread.SpinWait(1);
            }

            try
            {
                actor.Tell(new Probe(lastDue));
            }
            catch (MailboxFullException)
            {
                failed++;
            }
        }
        var senderBehindMs = (Stopwatch.GetTimestamp() - lastDue) * 1000.0 / Stopwatch.Frequency;

        // Wait for the actor to work through whatever is still queued.
        var dropped = bounded?.Dropped ?? 0;
        var accepted = due - failed - dropped;
        while (worker.Processed < accepted)
        {
            Thread.Sleep(5);
        }

        var latencies = worker.MeasuredLatencies();
        Array.Sort(latencies);
        double Percentile(double p) =>
            latencies.Length == 0 ? 0 : latencies[Math.Min(latencies.Length - 1, (int)(p * latencies.Length))] / ticksPerMicro;

        return new Result(
            policy, load, run, due, accepted, dropped, failed, senderBehindMs,
            Percentile(0.50), Percentile(0.95), Percentile(0.99), Percentile(0.999),
            latencies.Length == 0 ? 0 : latencies[^1] / ticksPerMicro);
    }

    private static string Get(Dictionary<string, string> options, string key, string fallback) =>
        options.TryGetValue(key, out var value) ? value : fallback;

    private sealed record Probe(long DueTicks);

    // Busy-waits for a fixed service time per message, and records how long each message waited
    // between its due time and the start of its turn. Only messages due after warm-up are recorded.
    private sealed class SlowWorker(long serviceTicks, long warmupEnd, int capacity) : Actor
    {
        private readonly long[] _latencies = new long[capacity];
        private int _recorded;
        private long _processed;

        public long Processed => Interlocked.Read(ref _processed);

        public long[] MeasuredLatencies() => _latencies[.._recorded];

        protected override void Receive(object message)
        {
            var begin = Stopwatch.GetTimestamp();
            var probe = (Probe)message;
            if (probe.DueTicks >= warmupEnd)
            {
                _latencies[_recorded++] = begin - probe.DueTicks;
            }

            while (Stopwatch.GetTimestamp() - begin < serviceTicks)
            {
                Thread.SpinWait(1);
            }

            Interlocked.Increment(ref _processed);
        }
    }
}
