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
