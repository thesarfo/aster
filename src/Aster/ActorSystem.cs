namespace Aster;

public sealed class ActorSystemOptions
{
    /// <summary>Worker threads sharing one run queue.</summary>
    public int WorkerCount { get; init; } = 1;

    /// <summary>Messages an actor may process per turn before it goes to the back of the run queue.</summary>
    public int Throughput { get; init; } = 1;

    /// <summary>Called when an actor's <c>Receive</c> throws. The message is dropped and the actor keeps running.</summary>
    public Action<Exception> OnError { get; init; } = e => Console.Error.WriteLine($"aster: actor failed: {e}");

    /// <summary>Creates the mailbox for each new actor.</summary>
    public Func<IMailbox> MailboxFactory { get; init; } = () => new LockMailbox();
}

/// <summary>Owns the worker threads and every actor spawned on them.</summary>
public sealed class ActorSystem : IDisposable
{
    private readonly ActorSystemOptions _options;
    private readonly IScheduler _scheduler;

    public ActorSystem(ActorSystemOptions? options = null)
    {
        _options = options ?? new ActorSystemOptions();
        _scheduler = new SharedQueueScheduler(_options.WorkerCount, _options.Throughput);
    }

    public ActorRef Spawn<T>(Func<T> factory) where T : Actor
    {
        var actor = factory();
        var cell = new ActorCell(actor, _options.MailboxFactory(), _scheduler, _options.OnError);
        var self = new ActorRef(cell);
        actor.Attach(self, this);
        return self;
    }

    /// <summary>Stops the workers. Messages still queued are not processed.</summary>
    public void Dispose() => _scheduler.Dispose();
}
