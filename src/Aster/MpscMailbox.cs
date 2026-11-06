namespace Aster;

/// <summary>
/// Dmitry Vyukov's multi-producer single-consumer queue. Producers never lock and never retry:
/// each push is one atomic swap plus one store. The consumer never uses an atomic at all.
/// </summary>
/// <remarks>
/// <para>
/// The queue is a linked list with a permanent "stub" node at the consumer's end. A producer swaps
/// its node in as the new <c>_head</c>, then links the previous head to it. Between those two steps
/// the list is briefly broken: the consumer can't see the new node, or any node pushed after it,
/// until the link is written.
/// </para>
/// <para>
/// That gap is why <see cref="HasMessages"/> can say false while a push is in flight. It doesn't
/// cause a lost wakeup in <see cref="ActorCell"/>: the stalled producer finishes its link before it
/// tries to schedule the actor, so it either schedules the actor itself or sees that someone else
/// already has.
/// </para>
/// <para>
/// This version allocates a node per message. An intrusive version, where the message is the
/// node, would remove that, but needs a message base class.
/// </para>
/// </remarks>
public sealed class MpscMailbox : IMailbox
{
    private sealed class Node
    {
        public object? Message;
        public Node? Next;
    }

    // Producers swap here. Consumer never reads it.
    private Node _head;

    // Consumer only. Always points at the node before the next message (the stub at first).
    private Node _tail;

    public MpscMailbox()
    {
        var stub = new Node();
        _head = stub;
        _tail = stub;
    }

    public void Push(object message)
    {
        var node = new Node { Message = message };
        // Exchange is a full fence, so the Message write above is visible before the node is.
        var previous = Interlocked.Exchange(ref _head, node);
        Volatile.Write(ref previous.Next, node);
    }

    public bool TryPop(out object message)
    {
        var next = Volatile.Read(ref _tail.Next);
        if (next is null)
        {
            message = null!;
            return false;
        }

        // The popped node becomes the new stub. Clear its message so the GC can collect it.
        message = next.Message!;
        next.Message = null;
        _tail = next;
        return true;
    }

    public bool HasMessages => Volatile.Read(ref _tail.Next) is not null;
}
