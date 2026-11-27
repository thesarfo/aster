using System.Diagnostics;

namespace Aster;

/// <summary>A handle to a scheduled timer. Cancelling is safe from any thread, and idempotent.</summary>
public sealed class Cancellable
{
    private int _cancelled;

    public bool IsCancelled => Volatile.Read(ref _cancelled) == 1;

    public void Cancel() => Volatile.Write(ref _cancelled, 1);
}

/// <summary>
/// A hashed wheel timer: a ring of buckets, one per tick, and one thread that walks the ring.
/// </summary>
/// <remarks>
/// <para>
/// A timer due at tick T goes in bucket T mod 512. Each tick the thread visits one bucket and fires
/// the timers in it whose deadline has come. A timer more than 512 ticks away just waits in its
/// bucket for another lap. Adding a timer and cancelling one are both O(1), which is the point:
/// an <c>Ask</c> adds a timer for its timeout and almost always cancels it soon after.
/// </para>
/// <para>
/// Timers fire on the wheel thread, never early, and typically within a tick or two late.
/// Callbacks should be short, like a <c>Tell</c>; a slow one delays every other timer.
/// </para>
/// </remarks>
internal sealed class TimerWheel : IDisposable
{
    private const int Buckets = 512;
    private const int Mask = Buckets - 1;

    private sealed record Entry(long DeadlineTick, Action Action, Cancellable Handle);

    private readonly List<Entry>[] _wheel = Enumerable.Range(0, Buckets).Select(_ => new List<Entry>()).ToArray();
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly long _stopwatchTicksPerTick;
    private readonly Action<Exception> _onError;
    private readonly Thread _thread;

    // Guarded by lock (_pending). Other threads only ever touch this list.
    private readonly List<Entry> _pending = [];
    private bool _stopping;

    // Wheel-thread only.
    private long _processedTick;
    private int _waiting;

    public TimerWheel(TimeSpan tick, Action<Exception> onError)
    {
        _stopwatchTicksPerTick = Math.Max(1, (long)(tick.TotalSeconds * Stopwatch.Frequency));
        _onError = onError;
        _thread = new Thread(Run) { IsBackground = true, Name = "aster-timer" };
        _thread.Start();
    }

    public Cancellable Schedule(TimeSpan delay, Action action)
    {
        var handle = new Cancellable();
        Add(new Entry(DeadlineFor(delay), action, handle));
        return handle;
    }

    /// <summary>
    /// Fires every <paramref name="interval"/>. Each deadline is the previous deadline plus the
    /// interval, not "now" plus the interval, so a late firing doesn't push the rest later.
    /// </summary>
    public Cancellable SchedulePeriodic(TimeSpan initialDelay, TimeSpan interval, Action action)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        var handle = new Cancellable();
        var step = Math.Max(1, TicksFor(interval));

        void Fire(long deadline)
        {
            action();
            var next = deadline + step;
            Add(new Entry(next, () => Fire(next), handle));
        }

        var first = DeadlineFor(initialDelay);
        Add(new Entry(first, () => Fire(first), handle));
        return handle;
    }

    public void Dispose()
    {
        lock (_pending)
        {
            _stopping = true;
            Monitor.Pulse(_pending);
        }

        // A timer callback can end up disposing the system (say, by completing a task whose
        // continuation runs inline). Joining our own thread would wait forever.
        if (Thread.CurrentThread != _thread)
        {
            _thread.Join();
        }
    }

    private void Add(Entry entry)
    {
        lock (_pending)
        {
            _pending.Add(entry);
            Monitor.Pulse(_pending);
        }
    }

    private long CurrentTick() => (Stopwatch.GetTimestamp() - _start) / _stopwatchTicksPerTick;

    // Rounds up, so a timer never fires before its delay is up.
    private long TicksFor(TimeSpan delay) =>
        (long)Math.Ceiling(delay.TotalSeconds * Stopwatch.Frequency / _stopwatchTicksPerTick);

    private long DeadlineFor(TimeSpan delay) => CurrentTick() + 1 + Math.Max(0, TicksFor(delay));

    private void Run()
    {
        var adds = new List<Entry>();
        while (true)
        {
            lock (_pending)
            {
                if (_pending.Count == 0 && !_stopping)
                {
                    if (_waiting == 0)
                    {
                        // Nothing scheduled: sleep until someone adds a timer.
                        Monitor.Wait(_pending);
                    }
                    else
                    {
                        // Sleep until the next tick starts, or until a new timer arrives.
                        var nextTickAt = _start + (_processedTick + 1) * _stopwatchTicksPerTick;
                        var sleep = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), nextTickAt);
                        if (sleep > TimeSpan.Zero)
                        {
                            Monitor.Wait(_pending, sleep);
                        }
                    }
                }

                if (_stopping)
                {
                    return;
                }

                adds.AddRange(_pending);
                _pending.Clear();
            }

            foreach (var entry in adds)
            {
                Place(entry);
            }
            adds.Clear();

            var now = CurrentTick();
            while (_processedTick < now)
            {
                _processedTick++;
                Expire(_processedTick);
            }
        }
    }

    private void Place(Entry entry)
    {
        if (entry.Handle.IsCancelled)
        {
            return;
        }

        // A deadline that has already passed goes in the next bucket to be visited.
        var tick = Math.Max(entry.DeadlineTick, _processedTick + 1);
        _wheel[tick & Mask].Add(entry);
        _waiting++;
    }

    private void Expire(long tick)
    {
        var bucket = _wheel[tick & Mask];
        // Walk backwards so removing by swapping in the last element doesn't skip anything.
        for (var i = bucket.Count - 1; i >= 0; i--)
        {
            var entry = bucket[i];
            var cancelled = entry.Handle.IsCancelled;
            if (!cancelled && entry.DeadlineTick > tick)
            {
                continue;
            }

            bucket[i] = bucket[^1];
            bucket.RemoveAt(bucket.Count - 1);
            _waiting--;

            if (!cancelled)
            {
                try
                {
                    entry.Action();
                }
                catch (Exception e)
                {
                    _onError(e);
                }
            }
        }
    }
}
