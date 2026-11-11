namespace Aster;

/// <summary>What a bounded mailbox does with a message that arrives when it's full.</summary>
public enum OverflowPolicy
{
    /// <summary>
    /// The sender waits until there's room. Safe for senders outside the actor system. An actor
    /// that blocks on another actor's full mailbox holds a worker while it waits, so with few
    /// workers it can stop the very actor it's waiting on from running.
    /// </summary>
    Block,

    /// <summary>The message is thrown away and counted in <see cref="BoundedMailbox.Dropped"/>.</summary>
    Drop,

    /// <summary><see cref="ActorRef.Tell"/> throws <see cref="MailboxFullException"/>.</summary>
    Fail,
}

/// <summary>Thrown by <see cref="ActorRef.Tell"/> when the actor's mailbox is full and its policy is Fail.</summary>
public sealed class MailboxFullException() : InvalidOperationException("The actor's mailbox is full.");

/// <summary>
/// A fixed-size ring buffer behind a lock. When it's full, the overflow policy decides what
/// happens to the next message.
/// </summary>
public sealed class BoundedMailbox : IMailbox
{
    private readonly object?[] _items;
    private readonly OverflowPolicy _policy;
    private int _head;
    private int _count;
    private long _dropped;

    public BoundedMailbox(int capacity, OverflowPolicy policy)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _items = new object?[capacity];
        _policy = policy;
    }

    public int Capacity => _items.Length;

    /// <summary>Messages thrown away because the mailbox was full (Drop policy only).</summary>
    public long Dropped
    {
        get
        {
            lock (_items)
            {
                return _dropped;
            }
        }
    }

    public void Push(object message)
    {
        // Thrown here, after the lock is released. Building and unwinding an exception takes
        // microseconds, and holding the lock that long stops the actor from taking its next
        // message. The overload experiment caught this: with the throw inside the lock, the actor
        // slowed down so much that 74% of sends failed, against 41% dropped by the Drop policy.
        if (!TryAdd(message))
        {
            throw new MailboxFullException();
        }
    }

    /// <summary>Adds the message, or applies the policy. False means full under the Fail policy.</summary>
    private bool TryAdd(object message)
    {
        lock (_items)
        {
            while (_count == _items.Length)
            {
                switch (_policy)
                {
                    case OverflowPolicy.Block:
                        // Releases the lock while waiting; TryPop pulses when it frees a slot.
                        Monitor.Wait(_items);
                        continue;
                    case OverflowPolicy.Drop:
                        _dropped++;
                        return true;
                    default:
                        return false;
                }
            }

            _items[(_head + _count) % _items.Length] = message;
            _count++;
            return true;
        }
    }

    public bool TryPop(out object message)
    {
        lock (_items)
        {
            if (_count == 0)
            {
                message = null!;
                return false;
            }

            message = _items[_head]!;
            _items[_head] = null;
            _head = (_head + 1) % _items.Length;
            _count--;

            // Only wake senders when going from full to one free slot; otherwise nobody is waiting.
            if (_policy == OverflowPolicy.Block && _count == _items.Length - 1)
            {
                Monitor.PulseAll(_items);
            }

            return true;
        }
    }

    public bool HasMessages
    {
        get
        {
            lock (_items)
            {
                return _count > 0;
            }
        }
    }
}
