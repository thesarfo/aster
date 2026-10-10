namespace Aster;

/// <summary>
/// Base class for actors. The runtime calls <see cref="Receive"/> for one message at a time,
/// so actor state needs no locks.
/// </summary>
public abstract class Actor
{
    /// <summary>A reference to this actor, for passing to others as a reply address.</summary>
    protected ActorRef Self { get; private set; } = null!;

    /// <summary>The system this actor runs in.</summary>
    protected ActorSystem System { get; private set; } = null!;

    protected abstract void Receive(object message);

    internal void Attach(ActorRef self, ActorSystem system)
    {
        Self = self;
        System = system;
    }

    internal void Invoke(object message) => Receive(message);
}
