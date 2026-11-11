namespace Aster;

/// <summary>Sent to every watcher when the actor it watches has stopped.</summary>
public sealed record Terminated(ActorRef Actor);

/// <summary>What a parent tells a child that just threw from <c>Receive</c> (or a lifecycle hook).</summary>
public enum Directive
{
    /// <summary>Keep the same instance and its state, and carry on with the next message.</summary>
    Resume,

    /// <summary>Replace the instance with a fresh one from the factory. The mailbox is kept.</summary>
    Restart,

    /// <summary>Stop the child for good.</summary>
    Stop,
}

/// <summary>
/// How a parent handles a failing child. One-for-one: only the child that failed is affected,
/// never its siblings.
/// </summary>
public sealed class SupervisorStrategy
{
    /// <summary>Restart on any exception, at most 10 times a minute, with no delay.</summary>
    public static SupervisorStrategy Default { get; } = new();

    /// <summary>Picks a directive from the exception.</summary>
    public Func<Exception, Directive> Decider { get; init; } = _ => Directive.Restart;

    /// <summary>
    /// Restarts allowed within <see cref="Window"/>. One more failure past this stops the child,
    /// so a child that fails on every message can't restart forever.
    /// </summary>
    public int MaxRestarts { get; init; } = 10;

    public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Delay before the first restart in a window. It doubles for each further restart, up to
    /// <see cref="MaxBackoff"/>. Zero restarts straight away.
    /// </summary>
    public TimeSpan MinBackoff { get; init; } = TimeSpan.Zero;

    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);

    internal TimeSpan BackoffFor(int restartsSoFar)
    {
        if (MinBackoff <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        // 1st restart waits MinBackoff, 2nd waits 2x, 3rd 4x... capped at MaxBackoff.
        var factor = Math.Pow(2, Math.Min(restartsSoFar, 30));
        var delay = TimeSpan.FromTicks((long)Math.Min(MinBackoff.Ticks * factor, MaxBackoff.Ticks));
        return delay;
    }
}
