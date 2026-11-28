using System.Collections.Concurrent;
using System.Diagnostics;

namespace Aster;

/// <summary>A handle to a scheduled timer. Cancelling is safe from any thread, and idempotent.</summary>
public sealed class Cancellable
{
    private readonly TimerWheel? _wheel;
    private int _cancelled;

    public Cancellable()
    {
    }

    internal Cancellable(TimerWheel wheel) => _wheel = wheel;

    public bool IsCancelled => Volatile.Read(ref _cancelled) == 1;

    // The entry this handle currently points at. A periodic timer gets a new one each firing.
    // Wheel-thread only.
    internal TimerWheel.Entry? Current { get; set; }

    public void Cancel()
    {
        if (Interlocked.Exchange(ref _cancelled, 1) == 0)
        {
            _wheel?.Cancelled(this);
        }
    }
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
/// Each bucket is a doubly linked list, so a cancelled timer is unlinked on the wheel thread's
/// next pass instead of waiting up to a full lap (512 ticks) for the wheel to reach its bucket.
/// An <c>Ask</c> cancels its timer almost every time, so at high ask rates that lap is a lot of
/// dead entries kept alive.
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

    internal sealed class Entry(long deadlineTick, Action action, Cancellable handle)
    {
        public long DeadlineTick { get; } = deadlineTick;
        public Action Action { get; } = action;
        public Cancellable Handle { get; } = handle;
        public Entry? Prev { get; set; }
        public Entry? Next { get; set; }
        public bool Placed { get; set; }
        public int Bucket { get; set; }
    }

    private readonly Entry?[] _wheel = new Entry?[Buckets];
    private readonly ConcurrentQueue<Cancellable> _cancelled = new();
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly long _stopwatchTicksPerTick;
    private readonly Action<Exception> _onError;
    private readonly Thread _thread;

    // Guarded by lock (_pending). Other threads only ever touch this list.
    private readonly List<Entry> _pending = [];
    private bool _stopping;

    // Wheel-thread only, apart from tests reading Waiting.
    private long _processedTick;
    private int _waiting;

    public TimerWheel(TimeSpan tick, Action<Exception> onError)
    {
        _stopwatchTicksPerTick = Math.Max(1, (long)(tick.TotalSeconds * Stopwatch.Frequency));
        _onError = onError;
        _thread = new Thread(Run) { IsBackground = true, Name = "aster-timer" };
        _thread.Start();
    }

    /// <summary>Timers sitting in a bucket. Cancelled ones leave on the wheel thread's next pass.</summary>
    internal int Waiting => Volatile.Read(ref _waiting);

    public Cancellable Schedule(TimeSpan delay, Action action)
    {
        var handle = new Cancellable(this);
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
        var handle = new Cancellable(this);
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

    internal void Cancelled(Cancellable handle) => _cancelled.Enqueue(handle);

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
                        Monitor.Wait(_pending);
                    }
                    else
                    {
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

            while (_cancelled.TryDequeue(out var handle))
            {
                if (handle.Current is { Placed: true } placed)
                {
                    Unlink(placed);
                }
            }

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
        var index = (int)(tick & Mask);
        var head = _wheel[index];
        entry.Next = head;
        if (head is not null)
        {
            head.Prev = entry;
        }

        _wheel[index] = entry;
        entry.Bucket = index;
        entry.Placed = true;
        entry.Handle.Current = entry;
        _waiting++;
    }

    private void Unlink(Entry entry)
    {
        if (entry.Prev is not null)
        {
            entry.Prev.Next = entry.Next;
        }
        else
        {
            _wheel[entry.Bucket] = entry.Next;
        }

        if (entry.Next is not null)
        {
            entry.Next.Prev = entry.Prev;
        }

        entry.Prev = entry.Next = null;
        entry.Placed = false;
        if (entry.Handle.Current == entry)
        {
            entry.Handle.Current = null;
        }

        _waiting--;
    }

    private void Expire(long tick)
    {
        var entry = _wheel[tick & Mask];
        while (entry is not null)
        {
            var next = entry.Next;
            if (entry.Handle.IsCancelled)
            {
                // Cancelled after this pass drained the queue. Its queued handle finds it
                // already unlinked and does nothing.
                Unlink(entry);
            }
            else if (entry.DeadlineTick <= tick)
            {
                Unlink(entry);
                try
                {
                    entry.Action();
                }
                catch (Exception e)
                {
                    _onError(e);
                }
            }

            entry = next;
        }
    }
}
