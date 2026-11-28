using System.Collections.Concurrent;

namespace Aster;

/// <summary>Decides which thread runs a ready actor, and when.</summary>
internal interface IScheduler : IDisposable
{
    void Schedule(ActorCell cell);

    SchedulerStats Stats { get; }
}

/// <summary>
/// Counts since the system started. Each worker keeps its own, so reading them while actors
/// are running gives a slightly stale total.
/// </summary>
/// <param name="Migrations">Turns that ran on a different worker from the actor's previous turn.</param>
/// <param name="CrossWorkerHandoffs">Turns scheduled from inside one worker's turn and run on another worker.</param>
/// <param name="FromInjectionQueue">Work-stealing only: turns taken from the queue that outside threads and busy actors use.</param>
/// <param name="Steals">Work-stealing only: turns taken from another worker's deque.</param>
public readonly record struct SchedulerStats(
    long Turns, long Migrations, long CrossWorkerHandoffs, long FromInjectionQueue, long Steals)
{
    public static SchedulerStats operator -(SchedulerStats a, SchedulerStats b) => new(
        a.Turns - b.Turns, a.Migrations - b.Migrations, a.CrossWorkerHandoffs - b.CrossWorkerHandoffs,
        a.FromInjectionQueue - b.FromInjectionQueue, a.Steals - b.Steals);
}

/// <summary>Per-worker counters. Only the owning worker writes them.</summary>
internal sealed class WorkerCounters
{
    public long Turns;
    public long Migrations;
    public long CrossWorkerHandoffs;
    public long FromInjectionQueue;
    public long Steals;

    public void CountTurn(ActorCell cell, int worker)
    {
        Turns++;
        if (cell.ScheduledFrom >= 0 && cell.ScheduledFrom != worker)
        {
            CrossWorkerHandoffs++;
        }

        if (cell.LastWorker != worker)
        {
            if (cell.LastWorker >= 0)
            {
                Migrations++;
            }

            cell.LastWorker = worker;
        }
    }

    public static SchedulerStats Sum(IEnumerable<WorkerCounters> all)
    {
        long turns = 0, migrations = 0, handoffs = 0, injected = 0, steals = 0;
        foreach (var c in all)
        {
            turns += Volatile.Read(ref c.Turns);
            migrations += Volatile.Read(ref c.Migrations);
            handoffs += Volatile.Read(ref c.CrossWorkerHandoffs);
            injected += Volatile.Read(ref c.FromInjectionQueue);
            steals += Volatile.Read(ref c.Steals);
        }

        return new SchedulerStats(turns, migrations, handoffs, injected, steals);
    }
}

/// <summary>
/// Worker threads draining one shared run queue. Any worker can pick up any actor; the
/// scheduled flag in <see cref="ActorCell"/> keeps a single actor on one worker at a time.
/// </summary>
internal sealed class SharedQueueScheduler : IScheduler
{
    [ThreadStatic]
    private static SharedQueueScheduler? t_owner;

    [ThreadStatic]
    private static int t_index;

    private readonly Queue<ActorCell> _runQueue = new();
    private readonly Thread[] _workers;
    private readonly WorkerCounters[] _counters;
    private readonly int _throughput;
    private bool _stopping;

    public SharedQueueScheduler(int workerCount, int throughput)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(throughput, 1);
        _throughput = throughput;
        _workers = new Thread[workerCount];
        _counters = new WorkerCounters[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            var index = i;
            _counters[i] = new WorkerCounters();
            _workers[i] = new Thread(() => Run(index)) { IsBackground = true, Name = $"aster-worker-{i}" };
            _workers[i].Start();
        }
    }

    public SchedulerStats Stats => WorkerCounters.Sum(_counters);

    public void Schedule(ActorCell cell)
    {
        cell.ScheduledFrom = t_owner == this ? t_index : -1;
        lock (_runQueue)
        {
            _runQueue.Enqueue(cell);
            Monitor.Pulse(_runQueue);
        }
    }

    public void Dispose()
    {
        lock (_runQueue)
        {
            _stopping = true;
            Monitor.PulseAll(_runQueue);
        }

        foreach (var worker in _workers)
        {
            if (worker != Thread.CurrentThread)
            {
                worker.Join();
            }
        }
    }

    private void Run(int index)
    {
        t_owner = this;
        t_index = index;
        var counters = _counters[index];
        while (true)
        {
            ActorCell cell;
            lock (_runQueue)
            {
                while (_runQueue.Count == 0 && !_stopping)
                {
                    Monitor.Wait(_runQueue);
                }

                if (_stopping)
                {
                    return;
                }

                cell = _runQueue.Dequeue();
            }

            counters.CountTurn(cell, index);
            cell.RunTurn(_throughput);
        }
    }
}

/// <summary>
/// One deque per worker. An actor scheduled from inside a turn goes on that worker's own deque,
/// so the actor that was just sent a message usually runs next on the same core, with its state
/// still in cache. Idle workers steal from the far end of other workers' deques.
/// </summary>
/// <remarks>
/// <para>
/// Work from outside the workers (other threads, timers) goes through a shared injection queue.
/// So does an actor rescheduling itself at the end of a busy turn: popping it straight back off
/// our own deque would let it run forever while the actors behind it wait.
/// </para>
/// <para>
/// Every 61st turn a worker checks the injection queue before its own deque, so a worker whose
/// deque never empties still picks up outside work.
/// </para>
/// </remarks>
internal sealed class WorkStealingScheduler : IScheduler
{
    private const int SpinsBeforeSleep = 16;
    private const int InjectionCheckInterval = 61;

    [ThreadStatic]
    private static Worker? t_worker;

    private readonly Worker[] _workers;
    private readonly ConcurrentQueue<ActorCell> _injected = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly int _throughput;
    private int _sleepers;
    private volatile bool _stopping;

    public WorkStealingScheduler(int workerCount, int throughput)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(throughput, 1);
        _throughput = throughput;
        _workers = new Worker[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            _workers[i] = new Worker(this, i);
        }

        foreach (var worker in _workers)
        {
            worker.Thread.Start();
        }
    }

    public void Schedule(ActorCell cell)
    {
        var worker = t_worker;
        var fromWorker = worker is not null && worker.Scheduler == this;
        cell.ScheduledFrom = fromWorker ? worker!.Index : -1;
        if (fromWorker && worker!.Current != cell)
        {
            worker.Deque.Push(cell);
        }
        else
        {
            _injected.Enqueue(cell);
        }

        WakeOne();
    }

    public SchedulerStats Stats => WorkerCounters.Sum(_workers.Select(w => w.Counters));

    public void Dispose()
    {
        _stopping = true;
        _wake.Release(_workers.Length);
        foreach (var worker in _workers)
        {
            if (worker.Thread != Thread.CurrentThread)
            {
                worker.Thread.Join();
            }
        }
    }

    private void Run(Worker worker)
    {
        t_worker = worker;
        while (!_stopping)
        {
            if (!TryFindWork(worker, out var cell) && !TrySpinForWork(worker, out cell))
            {
                Sleep();
                continue;
            }

            worker.Counters.CountTurn(cell, worker.Index);
            worker.Current = cell;
            cell.RunTurn(_throughput);
            worker.Current = null;
        }
    }

    private bool TryFindWork(Worker worker, out ActorCell cell)
    {
        if (++worker.Turns % InjectionCheckInterval == 0 && _injected.TryDequeue(out cell!))
        {
            worker.Counters.FromInjectionQueue++;
            return true;
        }

        if (worker.Deque.TryPop(out cell))
        {
            return true;
        }

        if (_injected.TryDequeue(out cell!))
        {
            worker.Counters.FromInjectionQueue++;
            return true;
        }

        if (TrySteal(worker, out cell))
        {
            worker.Counters.Steals++;
            return true;
        }

        return false;
    }

    private bool TrySteal(Worker thief, out ActorCell cell)
    {
        var start = thief.Random.Next(_workers.Length);
        for (var i = 0; i < _workers.Length; i++)
        {
            var victim = _workers[(start + i) % _workers.Length];
            if (victim != thief && victim.Deque.TrySteal(out cell))
            {
                return true;
            }
        }

        cell = null!;
        return false;
    }

    private bool TrySpinForWork(Worker worker, out ActorCell cell)
    {
        var spinner = new SpinWait();
        for (var i = 0; i < SpinsBeforeSleep; i++)
        {
            spinner.SpinOnce(sleep1Threshold: -1);
            if (TryFindWork(worker, out cell))
            {
                return true;
            }
        }

        cell = null!;
        return false;
    }

    // A sleeper announces itself before its last look at the queues, and a scheduler publishes
    // its work before looking for sleepers. Both sides use a full fence, so at least one of them
    // sees the other: either the sleeper finds the work, or the scheduler wakes it.
    private void Sleep()
    {
        Interlocked.Increment(ref _sleepers);
        if (_stopping || HasWork())
        {
            CancelSleep();
            return;
        }

        _wake.Wait();
    }

    private void CancelSleep()
    {
        while (true)
        {
            var sleepers = Volatile.Read(ref _sleepers);
            if (sleepers == 0)
            {
                // A scheduler already counted us out and released a wake-up for us. Take it,
                // or it would wake some later sleeper for no reason.
                _wake.Wait();
                return;
            }

            if (Interlocked.CompareExchange(ref _sleepers, sleepers - 1, sleepers) == sleepers)
            {
                return;
            }
        }
    }

    private void WakeOne()
    {
        Interlocked.MemoryBarrier();
        while (true)
        {
            var sleepers = Volatile.Read(ref _sleepers);
            if (sleepers == 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _sleepers, sleepers - 1, sleepers) == sleepers)
            {
                _wake.Release();
                return;
            }
        }
    }

    private bool HasWork()
    {
        if (!_injected.IsEmpty)
        {
            return true;
        }

        foreach (var worker in _workers)
        {
            if (!worker.Deque.IsEmpty)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class Worker
    {
        public Worker(WorkStealingScheduler scheduler, int index)
        {
            Scheduler = scheduler;
            Index = index;
            Random = new Random(index);
            Thread = new Thread(() => scheduler.Run(this)) { IsBackground = true, Name = $"aster-worker-{index}" };
        }

        public WorkStealingScheduler Scheduler { get; }
        public int Index { get; }
        public WorkerCounters Counters { get; } = new();
        public WorkStealingDeque<ActorCell> Deque { get; } = new();
        public Random Random { get; }
        public Thread Thread { get; }
        public ActorCell? Current { get; set; }
        public int Turns { get; set; }
    }
}
