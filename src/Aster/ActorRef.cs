namespace Aster;

/// <summary>An address for an actor. Safe to share and to call from any thread.</summary>
public sealed class ActorRef
{
    internal ActorRef(ActorCell cell) => Cell = cell;

    internal ActorCell Cell { get; }

    /// <summary>
    /// Sends a message without waiting for it to be processed. With a full <see cref="BoundedMailbox"/>
    /// this may block, drop the message, or throw <see cref="MailboxFullException"/>, depending on its policy.
    /// Messages sent to a stopped actor are counted in <see cref="ActorSystem.DeadLetters"/> and dropped.
    /// </summary>
    public void Tell(object message)
    {
        ArgumentNullException.ThrowIfNull(message);
        Cell.Enqueue(message);
    }

    /// <summary>
    /// Asks the actor to stop. It finishes the message it's on, stops its children, runs
    /// PostStop and notifies its watchers. Anything still in its mailbox becomes a dead letter.
    /// </summary>
    public void Stop() => Cell.Stop();
}
