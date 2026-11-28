using System.Collections.Concurrent;
using System.Diagnostics;

namespace Aster.Tests;

public class TimerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static Task Within(Task task) => task.WaitAsync(Timeout, TestContext.Current.CancellationToken);

    [Fact]
    public async Task ScheduleOnceFiresAfterTheDelayNotBefore()
    {
        using var system = new ActorSystem();
        var inbox = new Inbox(expected: 1);
        var actor = system.Spawn(() => inbox);

        var start = Stopwatch.GetTimestamp();
        system.ScheduleOnce(TimeSpan.FromMilliseconds(50), actor, "ping");

        await Within(inbox.Done.Task);
        Assert.True(Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(50));
        Assert.Equal(["ping"], inbox.Received);
    }

    [Fact]
    public async Task CancelledTimerNeverFires()
    {
        using var system = new ActorSystem();
        var inbox = new Inbox(expected: 1);
        var actor = system.Spawn(() => inbox);

        // One cancelled straight away (dropped before it reaches the wheel), one cancelled after
        // it's already sitting in a bucket.
        system.ScheduleOnce(TimeSpan.FromMilliseconds(30), actor, "cancelled early").Cancel();
        var late = system.ScheduleOnce(TimeSpan.FromMilliseconds(60), actor, "cancelled late");
        system.ScheduleOnce(TimeSpan.FromMilliseconds(90), actor, "kept");
        await Task.Delay(20, TestContext.Current.CancellationToken);
        late.Cancel();

        await Within(inbox.Done.Task);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(["kept"], inbox.Received);
    }

    // Cancelled timers used to stay in their bucket until the wheel next passed it, up to 512 ticks
    // later: about 25 s with a 50 ms tick. Now they leave on the wheel thread's next pass.
    [Fact]
    public async Task CancelledTimersLeaveTheWheelStraightAway()
    {
        const int timers = 10_000;
        using var system = new ActorSystem(SlowTicks);
        var handles = Enumerable.Range(0, timers)
            .Select(_ => system.Timers.Schedule(TimeSpan.FromHours(1), () => { }))
            .ToList();
        await WaitUntil(() => system.Timers.Waiting == timers);

        handles.ForEach(h => h.Cancel());

        await WaitUntil(() => system.Timers.Waiting == 0);
    }

    [Fact]
    public async Task CancellingAPeriodicTimerRemovesItsNextFiring()
    {
        using var system = new ActorSystem(SlowTicks);
        var timer = system.Timers.SchedulePeriodic(TimeSpan.FromMilliseconds(5), TimeSpan.FromMinutes(10), () => { });
        await WaitUntil(() => system.Timers.Waiting == 1);

        timer.Cancel();

        await WaitUntil(() => system.Timers.Waiting == 0);
    }

    private static readonly ActorSystemOptions SlowTicks = new() { TimerTick = TimeSpan.FromMilliseconds(50) };

    private static async Task WaitUntil(Func<bool> condition)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.True(Stopwatch.GetElapsedTime(start) < Timeout, "condition never became true");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task PeriodicTimerRepeatsOnScheduleUntilCancelled()
    {
        using var system = new ActorSystem();
        var inbox = new Inbox(expected: 5);
        var actor = system.Spawn(() => inbox);

        var start = Stopwatch.GetTimestamp();
        var timer = system.SchedulePeriodic(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20), actor, "tick");
        await Within(inbox.Done.Task);
        timer.Cancel();
        var countAtCancel = inbox.Received.Count;
        await Task.Delay(100, TestContext.Current.CancellationToken);

        // Five ticks, 20 ms apart, can't arrive before 100 ms.
        Assert.True(Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(100));
        // At most one tick can already be on its way when Cancel runs.
        Assert.InRange(inbox.Received.Count, countAtCancel, countAtCancel + 1);
    }

    [Fact]
    public async Task ManyTimersAllFireAndNoneFiresEarly()
    {
        const int count = 10_000;
        using var system = new ActorSystem();
        var early = 0;
        var fired = 0;
        // Async continuations, so the rest of the test doesn't run on the timer thread.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var random = new Random(7);
        var timers = system.Timers;

        for (var i = 0; i < count; i++)
        {
            // Up to 1.5 s, so some timers wrap around the 512-slot wheel more than once.
            var delay = TimeSpan.FromMilliseconds(random.Next(0, 1_500));
            var due = Stopwatch.GetTimestamp() + (long)(delay.TotalSeconds * Stopwatch.Frequency);
            timers.Schedule(delay, () =>
            {
                if (Stopwatch.GetTimestamp() < due)
                {
                    Interlocked.Increment(ref early);
                }

                if (Interlocked.Increment(ref fired) == count)
                {
                    done.SetResult();
                }
            });
        }

        await Within(done.Task);
        Assert.Equal(0, early);
    }

    [Fact]
    public async Task ZeroDelayFiresOnTheNextTick()
    {
        using var system = new ActorSystem();
        var inbox = new Inbox(expected: 1);
        var actor = system.Spawn(() => inbox);

        system.ScheduleOnce(TimeSpan.Zero, actor, "now");

        await Within(inbox.Done.Task);
    }

    // Regression: Dispose used to wait for the timer thread to exit, so disposing from a timer
    // callback waited on itself forever.
    [Fact]
    public void DisposingFromATimerCallbackDoesNotHang()
    {
        var system = new ActorSystem();
        var disposed = new ManualResetEventSlim();
        system.Timers.Schedule(TimeSpan.Zero, () =>
        {
            system.Dispose();
            disposed.Set();
        });

        Assert.True(disposed.Wait(Timeout, TestContext.Current.CancellationToken), "Dispose from the timer thread should return");
    }

    private sealed class Inbox(int expected) : Actor
    {
        public ConcurrentQueue<object> Received { get; } = new();
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void Receive(object message)
        {
            Received.Enqueue(message);
            if (Received.Count == expected)
            {
                Done.TrySetResult();
            }
        }
    }
}
