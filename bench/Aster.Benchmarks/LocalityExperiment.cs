using System.Diagnostics;
using System.Text.Json;

namespace Aster.Benchmarks;

// Under each scheduler: how often a message hand-off crosses to another worker, how often an actor
// runs somewhere other than where it last ran, and where workers find their work. Runs the same ring and fan-out as SchedulerBenchmark and reads the
// scheduler's counters around the measured passes.
//
// Run: dotnet run -c Release --project bench/Aster.Benchmarks -- locality out=<dir> [key=value ...]
internal static class LocalityExperiment
{
    private sealed record Result(
        string Scheduler, string Load, int Run, long Messages, double NsPerMessage,
        long Turns, double MigrationsPerTurn, double CrossWorkerHandoffsPerTurn, double StealsPerTurn, double InjectedPerTurn);

    public static void Run(string[] args)
    {
        var options = args.Select(a => a.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var workers = int.Parse(Get(options, "workers", "4"));
        var throughput = int.Parse(Get(options, "throughput", "1"));
        var runs = int.Parse(Get(options, "runs", "3"));
        var passes = int.Parse(Get(options, "passes", "20"));
        var outDir = options["out"];

        Console.WriteLine("scheduler     load      run  ns/msg     turns  migrate/turn  cross/turn  steal/turn  inject/turn");
        var results = new List<Result>();
        foreach (var load in new[] { "ring", "fan-out" })
        {
            foreach (var scheduler in new[] { SchedulerKind.SharedQueue, SchedulerKind.WorkStealing })
            {
                for (var run = 1; run <= runs; run++)
                {
                    var r = RunOne(scheduler, load, workers, throughput, passes, run);
                    results.Add(r);
                    Console.WriteLine(
                        $"{r.Scheduler,-13} {r.Load,-8} {r.Run,4} {r.NsPerMessage,7:F1} {r.Turns,9} " +
                        $"{r.MigrationsPerTurn,13:F3} {r.CrossWorkerHandoffsPerTurn,11:F3} {r.StealsPerTurn,11:F3} {r.InjectedPerTurn,12:F3}");
                }
            }
        }

        File.WriteAllText(
            Path.Combine(outDir, "locality.json"),
            JsonSerializer.Serialize(new { workers, throughput, runs, passes, results }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static Result RunOne(SchedulerKind scheduler, string load, int workers, int throughput, int passes, int run)
    {
        using var system = new ActorSystem(new ActorSystemOptions
        {
            WorkerCount = workers,
            Throughput = throughput,
            Scheduler = scheduler,
        });
        var workload = load == "ring" ? Ring(system) : FanOut(system);

        workload.Pass();
        var before = system.SchedulerStats;
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < passes; i++)
        {
            workload.Pass();
        }
        var elapsed = Stopwatch.GetElapsedTime(start);
        var stats = system.SchedulerStats - before;

        var messages = (long)workload.MessagesPerPass * passes;
        return new Result(
            scheduler.ToString(), load, run, messages, elapsed.TotalNanoseconds / messages, stats.Turns,
            (double)stats.Migrations / stats.Turns, (double)stats.CrossWorkerHandoffs / stats.Turns, (double)stats.Steals / stats.Turns,
            (double)stats.FromInjectionQueue / stats.Turns);
    }

    private sealed record Workload(int MessagesPerPass, Action Pass);

    private static Workload Ring(ActorSystem system)
    {
        const int actors = 1_000, tokens = 64, hops = 3_125;
        var nodes = Enumerable.Range(0, actors).Select(_ => new Node()).ToArray();
        var refs = nodes.Select(node => system.Spawn(() => node)).ToArray();
        var order = Enumerable.Range(0, actors).ToArray();
        new Random(42).Shuffle(order);
        for (var i = 0; i < actors; i++)
        {
            nodes[order[i]].Next = refs[order[(i + 1) % actors]];
        }

        var done = new CountdownEvent(tokens);
        var all = Enumerable.Range(0, tokens).Select(_ => new Token(done)).ToArray();
        return new Workload(tokens * hops, () =>
        {
            done.Reset();
            for (var t = 0; t < tokens; t++)
            {
                all[t].HopsLeft = hops;
                refs[t * actors / tokens].Tell(all[t]);
            }
            done.Wait();
        });
    }

    private static Workload FanOut(ActorSystem system)
    {
        const int children = 1_000, rounds = 20;
        var done = new CountdownEvent(children * rounds);
        var refs = Enumerable.Range(0, children)
            .Select(i => system.Spawn(() => new Child(i % 16 == 0 ? 1_600 : 100, done)))
            .ToArray();
        var parent = system.Spawn(() => new Parent(refs));
        return new Workload(children * rounds, () =>
        {
            done.Reset();
            parent.Tell(rounds);
            done.Wait();
        });
    }

    private static string Get(Dictionary<string, string> options, string key, string fallback) =>
        options.TryGetValue(key, out var value) ? value : fallback;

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

    private sealed class Parent(ActorRef[] children) : Actor
    {
        private static readonly object Work = new();

        protected override void Receive(object message)
        {
            var left = (int)message;
            foreach (var child in children)
            {
                child.Tell(Work);
            }

            if (left > 1)
            {
                Self.Tell(left - 1);
            }
        }
    }

    private sealed class Child(int spins, CountdownEvent done) : Actor
    {
        protected override void Receive(object message)
        {
            Thread.SpinWait(spins);
            done.Signal();
        }
    }
}
