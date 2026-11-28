using System.Collections.Concurrent;
using System.Diagnostics;

namespace Aster;

/// <summary>
/// The runtime's side of an actor: its mailboxes, its place in the hierarchy, and its lifecycle.
/// </summary>
/// <remarks>
/// <para>
/// Exclusivity protocol: a sender pushes the message and then tries to flip <c>_scheduled</c>
/// from 0 to 1. Only the sender that wins hands the cell to the scheduler, so a cell is in at
/// most one run queue and runs on at most one thread. After a turn, the worker clears the flag
/// and checks for work again. Without that check, a message pushed after the worker's last pop
/// but before the flag cleared would sit in the mailbox with nobody scheduling it.
/// </para>
/// <para>
/// Lifecycle work (start, failure, restart, stop, watch) travels as system messages in a separate
/// queue that every turn drains before touching user messages. They go through the same
/// scheduling, so they also run on one thread at a time, and the fields marked "turn-only" below
/// never need a lock.
/// </para>
/// </remarks>
internal sealed class ActorCell
{
    private abstract record SystemMessage;
    private sealed record Create : SystemMessage;
    private sealed record Resume : SystemMessage;
    private sealed record Restart(Exception Reason) : SystemMessage;
    private sealed record Terminate : SystemMessage;
    private sealed record Watch(ActorCell Watcher) : SystemMessage;
    private sealed record Failed(ActorCell Child, Exception Reason) : SystemMessage;
    private sealed record ChildTerminated(ActorCell Child) : SystemMessage;

    private enum State
    {
        Running,

        // Threw and is waiting for its parent's directive. Takes system messages, not user ones.
        Suspended,

        // Told its children to stop and is waiting for each to report back before its own PostStop.
        Stopping,

        Stopped,
    }

    private readonly Func<Actor> _factory;
    private readonly IMailbox _mailbox;
    private readonly ConcurrentQueue<SystemMessage> _systemMessages = new();
    private readonly IScheduler _scheduler;
    private readonly Action<Exception> _onError;
    private int _scheduled;

    // Set once on stop. Read by senders on any thread to turn late messages into dead letters.
    private int _terminated;

    // Turn-only state.
    private Actor _actor;
    private State _state = State.Running;
    private readonly List<ActorCell> _children = [];
    private readonly List<ActorCell> _watchers = [];
    private readonly Dictionary<ActorCell, List<long>> _restartTimes = [];

    public ActorCell(
        Func<Actor> factory, IMailbox mailbox, ActorSystem system, IScheduler scheduler,
        Action<Exception> onError, ActorCell? parent)
    {
        _factory = factory;
        _mailbox = mailbox;
        _scheduler = scheduler;
        _onError = onError;
        System = system;
        Parent = parent;
        Self = new ActorRef(this);
        _actor = NewInstance();

        // PreStart runs as the first thing in the actor's first turn, on a worker thread.
        Send(new Create());
    }

    public ActorRef Self { get; }

    public ActorSystem System { get; }

    public ActorCell? Parent { get; }

    // Scheduler bookkeeping for SchedulerStats. LastWorker is written at the start of a turn and
    // ScheduledFrom by whoever won the scheduled flag, so neither is ever written by two threads at once.
    public int LastWorker = -1;
    public int ScheduledFrom = -1;

    public void Enqueue(object message)
    {
        if (Volatile.Read(ref _terminated) == 1)
        {
            System.AddDeadLetter();
            return;
        }

        _mailbox.Push(message);
        TrySchedule();
    }

    public void Stop() => Send(new Terminate());

    public void AddWatcher(ActorCell watcher) => Send(new Watch(watcher));

    /// <summary>Only call from this actor's own turn (its Receive or a lifecycle hook).</summary>
    public ActorRef SpawnChild(Func<Actor> factory)
    {
        var child = System.CreateCell(factory, parent: this);
        _children.Add(child);
        return child.Self;
    }

    /// <summary>Handles pending system messages, then up to <paramref name="throughput"/> user messages.</summary>
    public void RunTurn(int throughput)
    {
        while (_systemMessages.TryDequeue(out var systemMessage))
        {
            Handle(systemMessage);
        }

        for (var i = 0; i < throughput && _state == State.Running && _mailbox.TryPop(out var message); i++)
        {
            try
            {
                _actor.Invoke(message);
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        if (_state is State.Stopping or State.Stopped)
        {
            DrainToDeadLetters();
        }

        // Read the state before clearing the flag: once it's clear, another worker may start a
        // turn and change it.
        var acceptsUserMessages = _state != State.Suspended;

        // Interlocked.Exchange is a full fence, so the checks below can't be reordered ahead of
        // clearing the flag. A plain store would allow exactly the lost wakeup described above.
        Interlocked.Exchange(ref _scheduled, 0);
        if (!_systemMessages.IsEmpty || (acceptsUserMessages && _mailbox.HasMessages))
        {
            // Go to the back of the run queue rather than keep running, so a busy actor
            // can't starve the others.
            TrySchedule();
        }
    }

    private void Handle(SystemMessage message)
    {
        switch (message)
        {
            case Create:
                Guard(_actor.InvokePreStart, onFailure: Fail);
                break;
            case Resume when _state == State.Suspended:
                _state = State.Running;
                break;
            case Restart restart when _state is State.Running or State.Suspended:
                DoRestart(restart.Reason);
                break;
            case Terminate:
                DoStop();
                break;
            case Watch watch when _state == State.Stopped:
                Notify(watch.Watcher);
                break;
            case Watch watch:
                _watchers.Add(watch.Watcher);
                break;
            case Failed failed when _state is not (State.Stopping or State.Stopped) && _children.Contains(failed.Child):
                Supervise(failed.Child, failed.Reason);
                break;
            case ChildTerminated terminated:
                _children.Remove(terminated.Child);
                _restartTimes.Remove(terminated.Child);
                if (_state == State.Stopping && _children.Count == 0)
                {
                    FinishStop();
                }

                break;
        }
    }

    private void Fail(Exception reason)
    {
        // Top-level actors have no parent to decide, so they keep the old behaviour: report the
        // error, drop the message, carry on.
        if (Parent is null)
        {
            _onError(reason);
            return;
        }

        _state = State.Suspended;
        Parent.Send(new Failed(this, reason));
    }

    private void Supervise(ActorCell child, Exception reason)
    {
        var strategy = _actor.Strategy;
        switch (strategy.Decider(reason))
        {
            case Directive.Resume:
                child.Send(new Resume());
                break;
            case Directive.Stop:
                child.Stop();
                break;
            case Directive.Restart:
                if (!_restartTimes.TryGetValue(child, out var times))
                {
                    _restartTimes[child] = times = [];
                }

                times.RemoveAll(t => Stopwatch.GetElapsedTime(t) > strategy.Window);
                if (times.Count >= strategy.MaxRestarts)
                {
                    child.Stop();
                    break;
                }

                var delay = strategy.BackoffFor(times.Count);
                times.Add(Stopwatch.GetTimestamp());
                if (delay == TimeSpan.Zero)
                {
                    child.Send(new Restart(reason));
                }
                else
                {
                    // The child stays suspended, holding its mailbox, until the delay is up.
                    System.Timers.Schedule(delay, () => child.Send(new Restart(reason)));
                }

                break;
        }
    }

    private void DoRestart(Exception reason)
    {
        Guard(() => _actor.InvokePreRestart(reason), onFailure: _onError);
        StopChildren();
        _actor = NewInstance();
        _state = State.Running;
        Guard(() => _actor.InvokePostRestart(reason), onFailure: Fail);
    }

    private void DoStop()
    {
        if (_state is State.Stopping or State.Stopped)
        {
            return;
        }

        Volatile.Write(ref _terminated, 1);
        DrainToDeadLetters();
        if (_children.Count == 0)
        {
            FinishStop();
            return;
        }

        // Children stay in the list until their ChildTerminated arrives; the last one finishes
        // the stop. A child that had already stopped still sends exactly one, so none is missed.
        _state = State.Stopping;
        foreach (var child in _children)
        {
            child.Stop();
        }
    }

    private void FinishStop()
    {
        _state = State.Stopped;
        _restartTimes.Clear();
        Guard(_actor.InvokePostStop, onFailure: _onError);

        foreach (var watcher in _watchers)
        {
            Notify(watcher);
        }
        _watchers.Clear();

        Parent?.Send(new ChildTerminated(this));
        DrainToDeadLetters();
    }

    private void StopChildren()
    {
        foreach (var child in _children)
        {
            child.Stop();
        }
        _children.Clear();
        _restartTimes.Clear();
    }

    private void Notify(ActorCell watcher) =>
        Guard(() => watcher.Enqueue(new Terminated(Self)), onFailure: _onError);

    private void DrainToDeadLetters()
    {
        while (_mailbox.TryPop(out _))
        {
            System.AddDeadLetter();
        }
    }

    private Actor NewInstance()
    {
        var actor = _factory();
        actor.Attach(this);
        return actor;
    }

    private static void Guard(Action action, Action<Exception> onFailure)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            onFailure(e);
        }
    }

    private void Send(SystemMessage message)
    {
        _systemMessages.Enqueue(message);
        TrySchedule();
    }

    private void TrySchedule()
    {
        if (Interlocked.CompareExchange(ref _scheduled, 1, 0) == 0)
        {
            _scheduler.Schedule(this);
        }
    }
}
