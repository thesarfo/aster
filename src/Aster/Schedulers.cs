namespace Aster;

/// <summary>Decides which thread runs a ready actor, and when.</summary>
internal interface IScheduler : IDisposable
{
    void Schedule(ActorCell cell);
}

/// <summary>One worker thread draining a shared run queue.</summary>
internal sealed class SingleThreadScheduler : IScheduler
{
    private readonly Queue<ActorCell> _runQueue = new();
    private readonly Thread _worker;
    private readonly int _throughput;
    private bool _stopping;

    public SingleThreadScheduler(int throughput)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(throughput, 1);
        _throughput = throughput;
        _worker = new Thread(Run) { IsBackground = true, Name = "aster-worker-0" };
        _worker.Start();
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
            Monitor.Pulse(_runQueue);
        }

        if (Thread.CurrentThread != _worker)
        {
            _worker.Join();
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
