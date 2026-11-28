using System.Collections.Concurrent;

namespace Aster;

/// <summary>Decides which thread runs a ready actor, and when.</summary>
internal interface IScheduler : IDisposable
{
    void Schedule(ActorCell cell);
}

/// <summary>
/// Worker threads draining one shared run queue. Any worker can pick up any actor; the
/// scheduled flag in <see cref="ActorCell"/> keeps a single actor on one worker at a time.
/// </summary>
internal sealed class SharedQueueScheduler : IScheduler
{
    private readonly Queue<ActorCell> _runQueue = new();
    private readonly Thread[] _workers;
    private readonly int _throughput;
    private bool _stopping;

    public SharedQueueScheduler(int workerCount, int throughput)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(throughput, 1);
        _throughput = throughput;
        _workers = new Thread[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            _workers[i] = new Thread(Run) { IsBackground = true, Name = $"aster-worker-{i}" };
            _workers[i].Start();
        }
    }

    public void Schedule(ActorCell cell)
    {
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

    private void Run()
    {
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
        if (worker is not null && worker.Scheduler == this && worker.Current != cell)
        {
            worker.Deque.Push(cell);
        }
        else
        {
            _injected.Enqueue(cell);
        }

        WakeOne();
    }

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

            worker.Current = cell;
            cell.RunTurn(_throughput);
            worker.Current = null;
        }
    }

    private bool TryFindWork(Worker worker, out ActorCell cell)
    {
        if (++worker.Turns % InjectionCheckInterval == 0 && _injected.TryDequeue(out cell!))
        {
            return true;
        }

        return worker.Deque.TryPop(out cell) || _injected.TryDequeue(out cell!) || TrySteal(worker, out cell);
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
            Random = new Random(index);
            Thread = new Thread(() => scheduler.Run(this)) { IsBackground = true, Name = $"aster-worker-{index}" };
        }

        public WorkStealingScheduler Scheduler { get; }
        public WorkStealingDeque<ActorCell> Deque { get; } = new();
        public Random Random { get; }
        public Thread Thread { get; }
        public ActorCell? Current { get; set; }
        public int Turns { get; set; }
    }
}
