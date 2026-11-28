namespace Aster;

/// <summary>An address for an actor. Safe to share and to call from any thread.</summary>
/// <remarks>
/// A ref usually points at an actor. The reply address that <see cref="Ask{T}"/> hands out is the
/// other kind: it points at a task, and the first message told to it completes that task.
/// </remarks>
public sealed class ActorRef
{
    private readonly ActorCell? _cell;
    private readonly TaskCompletionSource<object>? _reply;

    internal ActorRef(ActorCell cell) => _cell = cell;

    private ActorRef(TaskCompletionSource<object> reply) => _reply = reply;

    internal ActorCell Cell =>
        _cell ?? throw new InvalidOperationException("This is a reply address from Ask, not an actor.");

    /// <summary>
    /// Sends a message without waiting for it to be processed. With a full <see cref="BoundedMailbox"/>
    /// this may block, drop the message, or throw <see cref="MailboxFullException"/>, depending on its policy.
    /// Messages sent to a stopped actor are counted in <see cref="ActorSystem.DeadLetters"/> and dropped.
    /// </summary>
    public void Tell(object message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (_reply is not null)
        {
            // Only the first reply counts; later ones, or one after a timeout, are ignored.
            _reply.TrySetResult(message);
            return;
        }

        Cell.Enqueue(message);
    }

    /// <summary>
    /// Asks the actor to stop. It finishes the message it's on, stops its children and waits for
    /// them, then runs PostStop and notifies its watchers. Anything still in its mailbox becomes a
    /// dead letter.
    /// </summary>
    public void Stop() => Cell.Stop();

    /// <summary>
    /// Sends a message that carries a reply address, and waits for the reply.
    /// </summary>
    /// <param name="createMessage">Builds the message from the reply address, e.g. <c>replyTo => new GetCount(replyTo)</c>.</param>
    /// <param name="timeout">How long to wait. After this the task fails with <see cref="TimeoutException"/>.</param>
    /// <remarks>
    /// There's no implicit "sender" in this runtime, so the message has to carry the address the
    /// actor should reply to. The timeout runs on the system's timer wheel and is cancelled as soon
    /// as the reply arrives. Asking a stopped actor times out, because the message becomes a dead letter.
    /// </remarks>
    public Task<T> Ask<T>(Func<ActorRef, object> createMessage, TimeSpan timeout)
    {
        var reply = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = Cell.System.Timers.Schedule(
            timeout,
            () => reply.TrySetException(new TimeoutException($"No reply within {timeout.TotalMilliseconds} ms.")));

        try
        {
            Tell(createMessage(new ActorRef(reply)));
        }
        catch
        {
            timer.Cancel();
            throw;
        }

        return Await(reply.Task, timer);

        static async Task<T> Await(Task<object> task, Cancellable timer)
        {
            try
            {
                return (T)await task.ConfigureAwait(false);
            }
            finally
            {
                timer.Cancel();
            }
        }
    }
}
