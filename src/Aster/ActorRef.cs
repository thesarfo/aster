namespace Aster;

/// <summary>An address for an actor. Safe to share and to call from any thread.</summary>
public sealed class ActorRef
{
    private readonly ActorCell _cell;

    internal ActorRef(ActorCell cell) => _cell = cell;

    /// <summary>Sends a message without waiting for it to be processed.</summary>
    public void Tell(object message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _cell.Enqueue(message);
    }
}
