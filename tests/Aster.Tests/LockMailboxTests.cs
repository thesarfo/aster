namespace Aster.Tests;

public class LockMailboxTests
{
    [Fact]
    public void PopsInPushOrder()
    {
        var mailbox = new LockMailbox();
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

    [Fact]
    public void EmptyMailboxHasNothingToPop()
    {
        var mailbox = new LockMailbox();

        Assert.False(mailbox.HasMessages);
        Assert.False(mailbox.TryPop(out _));
    }
}
