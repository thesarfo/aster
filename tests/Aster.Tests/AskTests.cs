namespace Aster.Tests;

public class AskTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static Task<T> Within<T>(Task<T> task) => task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AskReturnsTheReply()
    {
        using var system = new ActorSystem();
        var counter = system.Spawn(() => new Counter());
        counter.Tell(new Add(5));
        counter.Tell(new Add(7));

        var total = await Within(counter.Ask<int>(replyTo => new GetTotal(replyTo), TimeSpan.FromSeconds(1)));

        Assert.Equal(12, total);
    }

    [Fact]
    public async Task AskTimesOutWhenNobodyReplies()
    {
        using var system = new ActorSystem();
        var silent = system.Spawn(() => new Silent());

        var ask = silent.Ask<int>(replyTo => new GetTotal(replyTo), TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAsync<TimeoutException>(() => Within(ask));
    }

    [Fact]
    public async Task AskingAStoppedActorTimesOut()
    {
        using var system = new ActorSystem();
        var counter = system.Spawn(() => new Counter());
        counter.Stop();
        while (system.DeadLetters == 0)
        {
            // Wait until the stop has landed, so the ask can't sneak in first.
            counter.Tell(new Add(0));
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        var ask = counter.Ask<int>(replyTo => new GetTotal(replyTo), TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAsync<TimeoutException>(() => Within(ask));
    }

    [Fact]
    public async Task OnlyTheFirstReplyCounts()
    {
        using var system = new ActorSystem();
        var echo = system.Spawn(() => new RepliesTwice());

        var reply = await Within(echo.Ask<string>(replyTo => new GetTotal(replyTo), TimeSpan.FromSeconds(1)));

        Assert.Equal("first", reply);
    }

    [Fact]
    public async Task ThousandsOfConcurrentAsksAllComplete()
    {
        const int asks = 10_000;
        using var system = new ActorSystem(new ActorSystemOptions { WorkerCount = 4 });
        var counters = Enumerable.Range(0, 8).Select(_ => system.Spawn(() => new Counter())).ToList();
        foreach (var counter in counters)
        {
            counter.Tell(new Add(1));
        }

        var replies = await Within(Task.WhenAll(Enumerable.Range(0, asks).Select(i =>
            counters[i % counters.Count].Ask<int>(replyTo => new GetTotal(replyTo), TimeSpan.FromSeconds(5)))));

        Assert.All(replies, total => Assert.Equal(1, total));
    }

    private sealed record Add(int Amount);

    private sealed record GetTotal(ActorRef ReplyTo);

    private sealed class Counter : Actor
    {
        private int _total;

        protected override void Receive(object message)
        {
            switch (message)
            {
                case Add add:
                    _total += add.Amount;
                    break;
                case GetTotal get:
                    get.ReplyTo.Tell(_total);
                    break;
            }
        }
    }

    private sealed class Silent : Actor
    {
        protected override void Receive(object message)
        {
        }
    }

    private sealed class RepliesTwice : Actor
    {
        protected override void Receive(object message)
        {
            var get = (GetTotal)message;
            get.ReplyTo.Tell("first");
            get.ReplyTo.Tell("second");
        }
    }
}
