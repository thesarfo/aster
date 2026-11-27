namespace Aster;

public sealed class ActorSystemOptions
{
    /// <summary>Worker threads sharing one run queue.</summary>
    public int WorkerCount { get; init; } = 1;

    /// <summary>Messages an actor may process per turn before it goes to the back of the run queue.</summary>
    public int Throughput { get; init; } = 1;

    /// <summary>
    /// Called when a top-level actor throws (children are handled by their parent's
    /// <see cref="SupervisorStrategy"/>), and when a lifecycle hook like PostStop throws.
    /// The message is dropped and the actor keeps running.
    /// </summary>
    public Action<Exception> OnError { get; init; } = e => Console.Error.WriteLine($"aster: actor failed: {e}");

    /// <summary>Creates the mailbox for each new actor.</summary>
    public Func<IMailbox> MailboxFactory { get; init; } = () => new LockMailbox();

    /// <summary>Resolution of the timer wheel. Timers fire no earlier than asked, and usually within a tick or two after.</summary>
    public TimeSpan TimerTick { get; init; } = TimeSpan.FromMilliseconds(1);
}

/// <summary>Owns the worker threads and every actor spawned on them.</summary>
public sealed class ActorSystem : IDisposable
{
    private readonly ActorSystemOptions _options;
    private readonly IScheduler _scheduler;
    private long _deadLetters;

    public ActorSystem(ActorSystemOptions? options = null)
    {
        _options = options ?? new ActorSystemOptions();
        _scheduler = new SharedQueueScheduler(_options.WorkerCount, _options.Throughput);
        Timers = new TimerWheel(_options.TimerTick, _options.OnError);
    }

    /// <summary>Messages sent to actors that had already stopped.</summary>
    public long DeadLetters => Interlocked.Read(ref _deadLetters);

    /// <summary>Spawns a top-level actor. The factory is called again on every restart.</summary>
    public ActorRef Spawn<T>(Func<T> factory) where T : Actor => CreateCell(factory, parent: null).Self;

    internal ActorCell CreateCell(Func<Actor> factory, ActorCell? parent) =>
        new(factory, _options.MailboxFactory(), this, _scheduler, _options.OnError, parent);

    internal void AddDeadLetter() => Interlocked.Increment(ref _deadLetters);

    internal TimerWheel Timers { get; }

    /// <summary>Sends <paramref name="message"/> to <paramref name="target"/> once, after <paramref name="delay"/>.</summary>
    public Cancellable ScheduleOnce(TimeSpan delay, ActorRef target, object message) =>
        Timers.Schedule(delay, () => target.Tell(message));

    /// <summary>
    /// Sends <paramref name="message"/> to <paramref name="target"/> after <paramref name="initialDelay"/>,
    /// then every <paramref name="interval"/> until cancelled. The same message object is sent each time.
    /// </summary>
    public Cancellable SchedulePeriodic(TimeSpan initialDelay, TimeSpan interval, ActorRef target, object message) =>
        Timers.SchedulePeriodic(initialDelay, interval, () => target.Tell(message));

    /// <summary>Stops the timers and the workers. Messages still queued are not processed.</summary>
    public void Dispose()
    {
        Timers.Dispose();
        _scheduler.Dispose();
    }
}
