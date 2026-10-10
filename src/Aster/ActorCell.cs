namespace Aster;

/// <summary>
/// The runtime's side of an actor: its mailbox and whether it's waiting in a run queue.
/// </summary>
/// <remarks>
/// Exclusivity protocol: a sender pushes the message and then tries to flip <c>_scheduled</c>
/// from 0 to 1. Only the sender that wins hands the cell to the scheduler, so a cell is in at
/// most one run queue and runs on at most one thread. After a turn, the worker clears the flag
/// and checks the mailbox again. Without that check, a message pushed after the worker's last
/// pop but before the flag cleared would sit in the mailbox with nobody scheduling it.
/// </remarks>
internal sealed class ActorCell
{
    private readonly Actor _actor;
    private readonly IMailbox _mailbox;
    private readonly IScheduler _scheduler;
    private readonly Action<Exception> _onError;
    private int _scheduled;

    public ActorCell(Actor actor, IMailbox mailbox, IScheduler scheduler, Action<Exception> onError)
    {
        _actor = actor;
        _mailbox = mailbox;
        _scheduler = scheduler;
        _onError = onError;
    }

    public void Enqueue(object message)
    {
        _mailbox.Push(message);
        TrySchedule();
    }

    /// <summary>Processes up to <paramref name="throughput"/> messages. Called by one worker at a time.</summary>
    public void RunTurn(int throughput)
    {
        for (var i = 0; i < throughput && _mailbox.TryPop(out var message); i++)
        {
            try
            {
                _actor.Invoke(message);
            }
            catch (Exception e)
            {
                _onError(e);
            }
        }

        // Interlocked.Exchange is a full fence, so the emptiness check below can't be reordered
        // ahead of clearing the flag. A plain store would allow exactly the lost wakeup above.
        Interlocked.Exchange(ref _scheduled, 0);
        if (_mailbox.HasMessages)
        {
            // Go to the back of the run queue rather than keep running, so a busy actor
            // can't starve the others.
            TrySchedule();
        }
    }

    private void TrySchedule()
    {
        if (Interlocked.CompareExchange(ref _scheduled, 1, 0) == 0)
        {
            _scheduler.Schedule(this);
        }
    }
}
