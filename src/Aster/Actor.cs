namespace Aster;

/// <summary>
/// Base class for actors. The runtime calls <see cref="Receive"/> for one message at a time,
/// so actor state needs no locks.
/// </summary>
/// <remarks>
/// The factory passed to <c>Spawn</c> is called again on every restart, so it should build a new
/// instance each time. Returning the same instance means a restart keeps the old state.
/// </remarks>
public abstract class Actor
{
    private ActorCell _cell = null!;

    /// <summary>A reference to this actor, for passing to others as a reply address.</summary>
    protected ActorRef Self => _cell.Self;

    /// <summary>The actor that spawned this one, or null for a top-level actor.</summary>
    protected ActorRef? Parent => _cell.Parent?.Self;

    /// <summary>The system this actor runs in.</summary>
    protected ActorSystem System => _cell.System;

    /// <summary>How this actor handles its children's failures. Override to change it.</summary>
    protected virtual SupervisorStrategy SupervisorStrategy => SupervisorStrategy.Default;

    protected abstract void Receive(object message);

    /// <summary>Runs before the first message, on a worker thread.</summary>
    protected virtual void PreStart()
    {
    }

    /// <summary>Runs once when the actor stops. Messages still queued become dead letters.</summary>
    protected virtual void PostStop()
    {
    }

    /// <summary>Runs on the failed instance just before it's replaced. Its children are stopped after this.</summary>
    protected virtual void PreRestart(Exception reason)
    {
    }

    /// <summary>Runs on the new instance after a restart. Calls <see cref="PreStart"/> unless overridden.</summary>
    protected virtual void PostRestart(Exception reason) => PreStart();

    /// <summary>
    /// Spawns a child that this actor supervises. Call it from <see cref="Receive"/> or a
    /// lifecycle hook, not from the constructor.
    /// </summary>
    protected ActorRef SpawnChild<T>(Func<T> factory) where T : Actor => _cell.SpawnChild(factory);

    /// <summary>Delivers <see cref="Terminated"/> to this actor when <paramref name="other"/> stops.</summary>
    protected void Watch(ActorRef other) => other.Cell.AddWatcher(_cell);

    internal SupervisorStrategy Strategy => SupervisorStrategy;

    internal void Attach(ActorCell cell) => _cell = cell;

    internal void Invoke(object message) => Receive(message);

    internal void InvokePreStart() => PreStart();

    internal void InvokePostStop() => PostStop();

    internal void InvokePreRestart(Exception reason) => PreRestart(reason);

    internal void InvokePostRestart(Exception reason) => PostRestart(reason);
}
