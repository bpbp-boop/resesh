using System.Text;
using Resesh.Core.Recording;
using Resesh.Core.Ssh;

namespace Resesh.Core.Tests;

/// <summary>Deterministic virtual-time tests exercising the <see cref="TimeProvider"/> seams on
/// <see cref="SshWatchdog"/> and <see cref="TerminalDiskRecorder"/> without wall-clock sleeps.</summary>
[Collection("ProcessState")]
public sealed class TimeProviderTests : IDisposable
{
    private readonly TimeProvider _originalWatchdogTime = SshWatchdog.Time;

    public void Dispose() => SshWatchdog.Time = _originalWatchdogTime;

    [Fact]
    public void SshWatchdog_CoalescesChecksOntoOneTimerAndStopsWhenLastUnregisters()
    {
        var clock = new FakeTimeProvider();
        SshWatchdog.Time = clock;

        var firstHits = 0;
        var secondHits = 0;
        var first = SshWatchdog.Register(() => firstHits++);
        var second = SshWatchdog.Register(() => secondHits++);

        Assert.Equal(1, clock.TimersCreated);
        Assert.Equal(1, clock.ActiveTimerCount);

        clock.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.Equal(0, firstHits);
        Assert.Equal(0, secondHits);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, firstHits);
        Assert.Equal(1, secondHits);

        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(2, firstHits);
        Assert.Equal(2, secondHits);

        first.Dispose();
        first.Dispose(); // idempotent
        Assert.Equal(1, clock.ActiveTimerCount);

        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(2, firstHits);
        Assert.Equal(3, secondHits);

        second.Dispose();
        Assert.Equal(0, clock.ActiveTimerCount);

        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(2, firstHits);
        Assert.Equal(3, secondHits);

        // Registering again after full drain spins up a fresh shared timer.
        using var third = SshWatchdog.Register(() => firstHits++);
        Assert.Equal(2, clock.TimersCreated);
        Assert.Equal(1, clock.ActiveTimerCount);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(3, firstHits);
    }

    [Fact]
    public void SshWatchdog_OneThrowingCheckDoesNotStopOtherChecks()
    {
        var clock = new FakeTimeProvider();
        SshWatchdog.Time = clock;

        var healthyHits = 0;
        using var throwing = SshWatchdog.Register(() => throw new InvalidOperationException("boom"));
        using var healthy = SshWatchdog.Register(() => healthyHits++);

        clock.Advance(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(2, healthyHits);
    }

    [Fact]
    public void TerminalDiskRecorder_CoalescesFlushesAndFlushesTailOnVirtualTimer()
    {
        var clock = new FakeTimeProvider();
        var castStream = new CountingStream();
        var plainStream = new CountingStream();
        var paths = new TerminalRecordingPaths("virtual.cast", "virtual.log");

        using var recorder = new TerminalDiskRecorder(
            paths,
            title: "demo",
            terminalType: "xterm-256color",
            width: 80,
            height: 24,
            startedAt: clock.GetUtcNow(),
            captureOffset: 0,
            open: p => p == paths.CastPath ? castStream : plainStream,
            timeProvider: clock);

        // Constructor flushes the asciicast header once.
        Assert.Equal(1, castStream.FlushCount);
        Assert.Equal(0, plainStream.FlushCount);

        recorder.Write(new TerminalRecordingEvent(0.01, "o", "first\r\n"));
        Assert.Equal(1, castStream.FlushCount);
        Assert.Equal(0, plainStream.FlushCount);

        clock.Advance(TimeSpan.FromMilliseconds(100));
        recorder.Write(new TerminalRecordingEvent(0.11, "o", "second\r\n"));
        Assert.Equal(1, castStream.FlushCount);

        clock.Advance(TimeSpan.FromMilliseconds(149));
        Assert.Equal(1, castStream.FlushCount);

        // At 250 ms the scheduled tail flush fires and flushes both streams.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, castStream.FlushCount);
        Assert.Equal(1, plainStream.FlushCount);

        // Writing again after >= 250 ms elapses flushes immediately inline.
        clock.Advance(TimeSpan.FromMilliseconds(300));
        recorder.Write(new TerminalRecordingEvent(0.55, "o", "third\r\n"));
        Assert.Equal(3, castStream.FlushCount);
        Assert.Equal(2, plainStream.FlushCount);

        var castText = Encoding.UTF8.GetString(castStream.ToArray());
        Assert.Contains("\"first\\r\\n\"", castText);
        Assert.Contains("\"second\\r\\n\"", castText);
        Assert.Contains("\"third\\r\\n\"", castText);
    }

    [Fact]
    public void TerminalDiskRecorder_BackgroundFlushFailureNotifiesCallbackAndPoisonsSubsequentWrites()
    {
        var clock = new FakeTimeProvider();
        var castStream = new CountingStream();
        var plainStream = new CountingStream();
        var paths = new TerminalRecordingPaths("fail.cast", "fail.log");
        Exception? reported = null;

        using var recorder = new TerminalDiskRecorder(
            paths,
            title: "demo",
            terminalType: null,
            width: 80,
            height: 24,
            startedAt: clock.GetUtcNow(),
            captureOffset: 0,
            failed: (_, ex) => reported = ex,
            open: p => p == paths.CastPath ? castStream : plainStream,
            timeProvider: clock);

        castStream.FailNextFlush = new IOException("disk full");
        recorder.Write(new TerminalRecordingEvent(0.01, "o", "hello\r\n"));
        Assert.Null(reported);

        clock.Advance(TimeSpan.FromMilliseconds(250));

        Assert.IsType<IOException>(reported);
        Assert.Equal("disk full", reported.Message);

        var subsequent = Assert.Throws<IOException>(() =>
            recorder.Write(new TerminalRecordingEvent(0.30, "o", "more\r\n")));
        Assert.Contains("disk full", subsequent.Message);
    }

    private sealed class CountingStream : MemoryStream
    {
        public int FlushCount { get; private set; }
        public IOException? FailNextFlush { get; set; }

        public override void Flush()
        {
            if (FailNextFlush is { } failure)
            {
                FailNextFlush = null;
                throw failure;
            }
            FlushCount++;
            base.Flush();
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

        public int TimersCreated { get; private set; }

        public int ActiveTimerCount
        {
            get
            {
                lock (_gate)
                    return _timers.Count(t => !t.Disposed);
            }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _now;
        }

        public override long GetTimestamp()
        {
            lock (_gate)
                return _now.UtcTicks;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                TimersCreated++;
                var timer = new FakeTimer(this, callback, state);
                timer.ScheduleLocked(_now, dueTime, period);
                _timers.Add(timer);
                return timer;
            }
        }

        public void Advance(TimeSpan delta)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);
            DateTimeOffset target;
            lock (_gate)
                target = _now + delta;

            while (true)
            {
                FakeTimer? next = null;
                DateTimeOffset fireAt = default;
                lock (_gate)
                {
                    foreach (var timer in _timers)
                    {
                        if (timer.Disposed || timer.NextFire is not { } due || due > target)
                            continue;
                        if (next is null || due < fireAt)
                        {
                            next = timer;
                            fireAt = due;
                        }
                    }

                    if (next is null)
                    {
                        _now = target;
                        return;
                    }

                    _now = fireAt;
                    next.AdvanceScheduleLocked(fireAt);
                }

                next.Callback(next.State);
            }
        }

        private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public DateTimeOffset? NextFire { get; private set; }
            public TimeSpan Period { get; private set; } = Timeout.InfiniteTimeSpan;
            public bool Disposed { get; private set; }

            public void ScheduleLocked(DateTimeOffset now, TimeSpan dueTime, TimeSpan period)
            {
                Period = period;
                NextFire = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
            }

            public void AdvanceScheduleLocked(DateTimeOffset firedAt)
            {
                NextFire = Period == Timeout.InfiniteTimeSpan || Period <= TimeSpan.Zero
                    ? null
                    : firedAt + Period;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    if (Disposed)
                        return false;
                    ScheduleLocked(owner._now, dueTime, period);
                    return true;
                }
            }

            public void Dispose()
            {
                lock (owner._gate)
                {
                    Disposed = true;
                    NextFire = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
