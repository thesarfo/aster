namespace Aster.Kv;

/// <summary>
/// Owns one slice of the keys. Every read and write for those keys goes through this actor's
/// mailbox, so the dictionary needs no lock and a write is visible to every read queued after it.
/// </summary>
/// <remarks>
/// <para>
/// With a log, writes use group commit. A write updates the dictionary, goes into the log, and
/// its reply is held. The first held reply queues a <see cref="FlushNow"/> to this actor, behind
/// whatever is already in the mailbox, so one flush covers every write that arrived meanwhile.
/// </para>
/// <para>
/// Reads that arrive while replies are held are held too, so a caller never sees a value that a
/// crash could still take back.
/// </para>
/// <para>
/// A snapshot writes the dictionary out and then empties the log, both in one turn, so no write
/// can land between the two. If a crash comes after the snapshot but before the log is emptied,
/// recovery replays those log records on top of the snapshot. That's harmless: each record sets
/// or removes a key outright, so applying them a second time gives the same result.
/// </para>
/// </remarks>
internal sealed class Partition(
    Dictionary<string, byte[]> data, WriteAheadLog? log, string? snapshotPath, long? snapshotAfterBytes) : Actor
{
    private readonly List<(ActorRef To, object Reply)> _held = [];
    private bool _flushQueued;
    private bool _closed;

    public sealed record Get(string Key, ActorRef ReplyTo);

    public sealed record Put(string Key, byte[] Value, ActorRef ReplyTo);

    public sealed record Delete(string Key, ActorRef ReplyTo);

    public sealed record Close(ActorRef ReplyTo);

    public sealed record TakeSnapshot(ActorRef ReplyTo);

    public sealed record Found(byte[]? Value);

    public sealed class Ack
    {
        public static readonly Ack Instance = new();
    }

    private sealed class FlushNow
    {
        public static readonly FlushNow Instance = new();
    }

    protected override void Receive(object message)
    {
        switch (message)
        {
            case Get get:
                Reply(get.ReplyTo, new Found(data.TryGetValue(get.Key, out var value) ? value : null));
                break;
            case Put put:
                data[put.Key] = put.Value;
                log?.AppendPut(put.Key, put.Value);
                Reply(put.ReplyTo, Ack.Instance, logged: log is not null);
                break;
            case Delete delete:
                var removed = data.Remove(delete.Key);
                if (removed)
                {
                    log?.AppendDelete(delete.Key);
                }

                Reply(delete.ReplyTo, removed, logged: removed && log is not null);
                break;
            case FlushNow:
                Flush();
                if (log is not null && log.Length >= snapshotAfterBytes)
                {
                    WriteSnapshot();
                }

                break;
            case TakeSnapshot snapshot:
                Flush();
                WriteSnapshot();
                snapshot.ReplyTo.Tell(Ack.Instance);
                break;
            case Close close:
                Flush();
                CloseLog();
                close.ReplyTo.Tell(Ack.Instance);
                Self.Stop();
                break;
        }
    }

    protected override void PostStop() => CloseLog();

    private void Reply(ActorRef to, object reply, bool logged = false)
    {
        if (!logged && _held.Count == 0)
        {
            to.Tell(reply);
            return;
        }

        _held.Add((to, reply));
        if (!_flushQueued)
        {
            _flushQueued = true;
            Self.Tell(FlushNow.Instance);
        }
    }

    private void Flush()
    {
        _flushQueued = false;
        if (_held.Count == 0)
        {
            return;
        }

        log?.Flush();
        foreach (var (to, reply) in _held)
        {
            to.Tell(reply);
        }

        _held.Clear();
    }

    private void WriteSnapshot()
    {
        if (log is null || snapshotPath is null)
        {
            return;
        }

        Snapshot.Write(snapshotPath, data);
        log.Reset();
    }

    private void CloseLog()
    {
        if (!_closed)
        {
            _closed = true;
            log?.Dispose();
        }
    }
}
