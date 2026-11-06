namespace Aster;

/// <summary>
/// An actor's message queue. Any thread may push; only the thread running the actor pops.
/// </summary>
public interface IMailbox
{
    void Push(object message);

    bool TryPop(out object message);

    /// <summary>Whether a pop would succeed right now. Called by the consumer only.</summary>
    bool HasMessages { get; }
}

/// <summary>The baseline mailbox: a queue behind a lock.</summary>
public sealed class LockMailbox : IMailbox
{
    private readonly Queue<object> _queue = new();

    public void Push(object message)
    {
        lock (_queue)
        {
            _queue.Enqueue(message);
        }
    }

    public bool TryPop(out object message)
    {
        lock (_queue)
        {
            return _queue.TryDequeue(out message!);
        }
    }

    public bool HasMessages
    {
        get
        {
            lock (_queue)
            {
                return _queue.Count > 0;
            }
        }
    }
}
