namespace Aster.Tests;

internal static class Mailboxes
{
    public static IMailbox Create(string kind) => kind switch
    {
        "lock" => new LockMailbox(),
        "mpsc" => new MpscMailbox(),
        "bounded" => new BoundedMailbox(64, OverflowPolicy.Block),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}

public class MailboxTests
{
    [Theory]
    [InlineData("lock")]
    [InlineData("mpsc")]
    [InlineData("bounded")]
    public void PopsInPushOrder(string kind)
    {
        var mailbox = Mailboxes.Create(kind);
        mailbox.Push("a");
        mailbox.Push("b");
        mailbox.Push("c");

        var popped = new List<object>();
        while (mailbox.TryPop(out var message))
        {
            popped.Add(message);
        }

        Assert.Equal(["a", "b", "c"], popped);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("mpsc")]
    [InlineData("bounded")]
    public void EmptyMailboxHasNothingToPop(string kind)
    {
        var mailbox = Mailboxes.Create(kind);

        Assert.False(mailbox.HasMessages);
        Assert.False(mailbox.TryPop(out _));
    }

    // The consumer pops while producers are still pushing, which is when the MPSC queue's
    // half-linked state shows up.
    [Theory]
    [InlineData("lock")]
    [InlineData("mpsc")]
    [InlineData("bounded")]
    public void ConcurrentProducersLoseNothingAndKeepTheirOrder(string kind)
    {
        const int producers = 4;
        const int perProducer = 100_000;
        var mailbox = Mailboxes.Create(kind);

        var threads = Enumerable.Range(0, producers)
            .Select(p => new Thread(() =>
            {
                for (var seq = 0; seq < perProducer; seq++)
                {
                    mailbox.Push((p, seq));
                }
            }))
            .ToList();
        threads.ForEach(t => t.Start());

        var next = new int[producers];
        var popped = 0;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var outOfOrder = 0;
        while (popped < producers * perProducer)
        {
            if (!mailbox.TryPop(out var message))
            {
                Assert.True(DateTime.UtcNow < deadline, $"lost messages: popped {popped} of {producers * perProducer}");
                Thread.SpinWait(1);
                continue;
            }

            var (producer, seq) = ((int, int))message;
            if (seq != next[producer])
            {
                outOfOrder++;
            }
            next[producer] = seq + 1;
            popped++;
        }

        threads.ForEach(t => t.Join());
        Assert.Equal(0, outOfOrder);
        Assert.False(mailbox.TryPop(out _));
    }
}
