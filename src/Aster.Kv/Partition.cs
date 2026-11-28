namespace Aster.Kv;

/// <summary>
/// Owns one slice of the keys. Every read and write for those keys goes through this actor's
/// mailbox, so the dictionary needs no lock and a write is visible to every read queued after it.
/// </summary>
internal sealed class Partition : Actor
{
    private readonly Dictionary<string, byte[]> _data = new(StringComparer.Ordinal);

    public sealed record Get(string Key, ActorRef ReplyTo);

    public sealed record Put(string Key, byte[] Value, ActorRef ReplyTo);

    public sealed record Delete(string Key, ActorRef ReplyTo);

    public sealed record Found(byte[]? Value);

    public sealed class Ack
    {
        public static readonly Ack Instance = new();
    }

    protected override void Receive(object message)
    {
        switch (message)
        {
            case Get get:
                get.ReplyTo.Tell(new Found(_data.TryGetValue(get.Key, out var value) ? value : null));
                break;
            case Put put:
                _data[put.Key] = put.Value;
                put.ReplyTo.Tell(Ack.Instance);
                break;
            case Delete delete:
                delete.ReplyTo.Tell(_data.Remove(delete.Key));
                break;
        }
    }
}
