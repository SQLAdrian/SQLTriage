/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-session-sampler (step 2a), the subscription and loop rows (brief section 5: V1 to V8d, V11, B1, B2; second
/// stop ruling B12: O1 to O6, delivery in publish order, one at a time, through a queue capped at
/// <see cref="LiveSessionSampler.DeliveryQueueCap"/>) on
/// <see cref="LiveSessionSampler"/>, with no server: the batch reader and the clock are the class's own seams (the house
/// pattern, ResourceHistoryCollectorTests). The batch a seam returns is the REAL NEW2022 capture
/// (<see cref="LiveSampleFixtures"/>) with its server clock set from the manual clock, so "seconds since previous" is the
/// clock's. A manual clock moves only when a test advances it, so every count here is exact.
/// </summary>
public sealed class LiveSessionSamplerTests : IDisposable
{
    private readonly ManualClock _clock = new();
    private readonly Lines _log = new();
    private readonly LiveSessionSampler _sampler;
    private int _batches;
    private readonly LiveBatch _real = LiveSampleFixtures.Batch("new2022", 1);
    private Func<int, Task>? _duringBatch;
    private Func<int, Exception?>? _fail;

    public LiveSessionSamplerTests()
    {
        _sampler = new LiveSessionSampler(_log) { Clock = _clock };
        _sampler.ReadBatchForTests = async (_, _, _) =>
        {
            var n = Interlocked.Increment(ref _batches);
            if (_duringBatch != null) await _duringBatch(n);
            if (_fail?.Invoke(n) is { } ex) throw ex;
            var now = _clock.UtcNow;
            return _real with { ServerUtc = now, ServerLocal = now.AddHours(13) };
        };
        // Step 2b: the capture's rows carry statement keys, so a tick may run a text batch; this seam answers it with no
        // server (it never reaches SqlClient).
        _sampler.ReadTextForTests = (_, keys, _) => Task.FromResult(new LiveTextBatch(
            keys.Select(k => new LiveHandleText(k.Handle, "SELECT 1;")).ToList(), new LiveOwnCost(1, 0, 1)));
    }

    public void Dispose() => _sampler.Dispose();

    // ── helpers ──

    internal sealed class ManualClock : ILiveClock
    {
        private readonly object _g = new();
        private DateTime _now = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
        private readonly List<(DateTime Due, TaskCompletionSource Tcs)> _waiters = new();
        public int DelayCalls;

        public DateTime UtcNow { get { lock (_g) return _now; } }

        public int Pending { get { lock (_g) return _waiters.Count; } }

        public Task Delay(TimeSpan delay, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            (DateTime, TaskCompletionSource) entry;
            lock (_g)
            {
                DelayCalls++;
                if (delay <= TimeSpan.Zero) { tcs.SetResult(); return tcs.Task; }
                entry = (_now + delay, tcs);
                _waiters.Add(entry);
            }
            ct.Register(() => { lock (_g) _waiters.Remove(entry); tcs.TrySetCanceled(ct); });
            return tcs.Task;
        }

        public void Advance(TimeSpan by)
        {
            List<TaskCompletionSource> due;
            lock (_g)
            {
                _now += by;
                due = _waiters.Where(w => w.Due <= _now).Select(w => w.Tcs).ToList();
                _waiters.RemoveAll(w => w.Due <= _now);
            }
            foreach (var t in due) t.TrySetResult();
        }
    }

    private sealed class Lines : ILogger<LiveSessionSampler>
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Text)> All = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => All.Enqueue((logLevel, formatter(state, exception)));
    }

    private sealed class Viewer
    {
        public readonly ConcurrentQueue<LiveSample> Got = new();
        public volatile bool Watching = true;
        public Func<LiveSample, Task>? Then;
        public Task Take(LiveSample s) { Got.Enqueue(s); return Then?.Invoke(s) ?? Task.CompletedTask; }
    }

    private LiveSessionSampler.Subscription Sub(Viewer v, int tick, string server = "MSI\\NEW2022") =>
        _sampler.Subscribe(LiveSampleFixtures.Target(server), tick, () => v.Watching, v.Take);

    private LiveSessionSampler.Subscription Sub(Held v, int tick) =>
        _sampler.Subscribe(LiveSampleFixtures.Target("MSI\\NEW2022"), tick, () => true, v.Take);

    /// <summary>
    /// Rows O1 to O6: a subscriber whose callback can be held on one sample (a TaskCompletionSource, never a sleep) or
    /// throw on one, and which records the most callbacks it ever saw running at once.
    /// </summary>
    private sealed class Held
    {
        public readonly ConcurrentQueue<LiveSample> Got = new();
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int HoldOn;    // the sample number (1-based) the callback is held on; 0 = none
        public int ThrowOn;   // the sample number the callback throws on; 0 = none
        private int _calls, _running, _maxRunning;
        public int Calls => Volatile.Read(ref _calls);
        public int MaxRunning => Volatile.Read(ref _maxRunning);

        public async Task Take(LiveSample s)
        {
            var n = Interlocked.Increment(ref _calls);
            var now = Interlocked.Increment(ref _running);
            int seen;
            while (now > (seen = Volatile.Read(ref _maxRunning)) && Interlocked.CompareExchange(ref _maxRunning, now, seen) != seen) { }
            try
            {
                Got.Enqueue(s);
                if (n == ThrowOn) throw new InvalidOperationException("boom");
                if (n == HoldOn) await Release.Task;
                await Task.Yield();
            }
            finally { Interlocked.Decrement(ref _running); }
        }
    }

    /// <summary>Publishes samples 2 to <paramref name="last"/>: one batch per tick; returns once the loop waits again after the last.</summary>
    private async Task PublishUpTo(int last, int tick = 2)
    {
        for (int i = Batches + 1; i <= last; i++)
        {
            await Parked();
            _clock.Advance(TimeSpan.FromSeconds(tick));
            await Until(() => Batches == i, $"batch {i}");
        }
        await Parked();   // the loop published the last sample and waits again: Publish returned
    }

    private List<LiveSample> Ring => _sampler.GetRing("MSI\\NEW2022").ToList();

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("waited 10 s for: " + what);
            await Task.Delay(5);
        }
    }

    /// <summary>
    /// Lets the loop settle into its next wait before the test moves the clock: a wait is pending and no new wait was
    /// registered for 30 ms (a woken loop cancels its wait and registers a new one).
    /// </summary>
    private async Task Parked(int moreThanDelayCalls = -1)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref _clock.DelayCalls) <= moreThanDelayCalls)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("waited 10 s for the woken loop to wait again");
            await Task.Delay(5);
        }
        while (true)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("waited 10 s for the loop to wait again");
            var calls = Volatile.Read(ref _clock.DelayCalls);
            if (_clock.Pending >= 1)
            {
                await Task.Delay(60);
                if (Volatile.Read(ref _clock.DelayCalls) == calls && _clock.Pending >= 1) return;
            }
            else await Task.Delay(5);
        }
    }

    private int Batches => Volatile.Read(ref _batches);

    // ── V rows ──

    [Fact]
    public async Task V1_no_subscriber_no_batch()
    {
        await Task.Delay(100);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(100);
        Assert.Equal(0, Batches);
        Assert.Equal(0, _sampler.LoopCount);
    }

    [Fact]
    public async Task V2_the_first_subscriber_starts_the_loop_and_its_first_sample_has_no_rates()
    {
        var v = new Viewer();
        using var s = Sub(v, 5);
        await Until(() => v.Got.Count == 1, "the first sample");
        Assert.Equal(1, Batches);
        Assert.Equal(1, _sampler.LoopCount);
        var first = v.Got.Single();
        Assert.Equal(LiveSampleKind.Data, first.Kind);
        Assert.Null(first.SecondsSincePrevious);
        Assert.All(first.Rows, r => Assert.Null(r.CpuMsPerSecond));
        await Parked();
        _clock.Advance(TimeSpan.FromSeconds(5));
        await Until(() => v.Got.Count == 2, "the second sample");
        Assert.Equal(5.0, v.Got.Last().SecondsSincePrevious);
    }

    [Fact]
    public async Task V3_V4_a_second_subscriber_at_tick_2_shares_the_loop_and_its_leaving_returns_the_tick_to_5()
    {
        var a = new Viewer();
        using var sa = Sub(a, 5);
        await Until(() => Batches == 1, "batch 1");
        await Parked();
        var b = new Viewer();
        var calls = _clock.DelayCalls;
        var sb = Sub(b, 2);
        await Parked(calls);                       // woken: it re-read the tick and waits again                       // woken, re-read the tick, waiting again
        Assert.Equal(1, _sampler.LoopCount);       // S2: still one loop
        _clock.Advance(TimeSpan.FromSeconds(2));
        await Until(() => Batches == 2, "batch 2 at tick 2");
        await Until(() => a.Got.Count == 2 && b.Got.Count == 1, "both got batch 2");
        Assert.Same(a.Got.Last(), b.Got.Last());   // one sample, shared
        await Parked();
        calls = _clock.DelayCalls;
        sb.Dispose();                              // V4: back to 5, and no extra batch on leaving
        await Parked(calls);
        Assert.Equal(2, Batches);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await Task.Delay(100);
        Assert.Equal(2, Batches);
        _clock.Advance(TimeSpan.FromSeconds(3));
        await Until(() => Batches == 3, "batch 3 at tick 5");
    }

    [Fact]
    public async Task V5_the_last_subscriber_leaving_mid_batch_lets_it_finish_starts_no_more_and_drops_the_ring()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var v = new Viewer();
        var s = Sub(v, 2);
        await Until(() => v.Got.Count == 1, "batch 1");
        Assert.Single(_sampler.GetRing("MSI\\NEW2022"));
        await Parked();
        _duringBatch = n => n == 2 ? gate.Task : Task.CompletedTask;
        _clock.Advance(TimeSpan.FromSeconds(2));
        await Until(() => Batches == 2, "batch 2 started");
        s.Dispose();
        gate.SetResult();
        await Until(() => _sampler.LoopCount == 0, "the loop ended");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Task.Delay(100);
        Assert.Equal(2, Batches);
        Assert.Empty(_sampler.GetRing("MSI\\NEW2022"));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    [InlineData(60)]
    public void V6_a_tick_that_is_not_2_5_10_or_30_throws(int tick)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Sub(new Viewer(), tick));
        Assert.Equal(0, _sampler.LoopCount);
    }

    [Fact]
    public async Task V7_a_callback_that_throws_or_is_slow_holds_neither_the_loop_nor_another_subscriber()
    {
        var thrower = new Viewer { Then = _ => throw new InvalidOperationException("boom") };
        var stuck = new Viewer { Then = _ => new TaskCompletionSource().Task };
        var fine = new Viewer();
        using var s1 = Sub(thrower, 2);
        using var s2 = Sub(stuck, 2);
        using var s3 = Sub(fine, 2);
        for (int i = 1; i <= 3; i++)
        {
            await Until(() => fine.Got.Count >= i, $"sample {i} to the third subscriber");
            await Parked();
            _clock.Advance(TimeSpan.FromSeconds(2));
        }
        await Until(() => fine.Got.Count >= 4, "sample 4");
        Assert.True(thrower.Got.Count >= 3);
        // B12: one subscriber's samples arrive one at a time, so the stuck callback holds only its own later samples
        // (queued, row O2); the loop and the other subscribers go on.
        Assert.Single(stuck.Got);
        Assert.Equal(1, _sampler.LoopCount);
    }

    [Fact]
    public async Task V8_V8b_V8c_nobody_watching_runs_no_batch_publishes_one_paused_sample_keeps_the_ring_and_resumes()
    {
        var v = new Viewer();
        using var s = Sub(v, 2);
        await Until(() => Batches == 1, "batch 1");
        await Parked();
        v.Watching = false;   // the connection dropped, the tab hid, or 10 minutes passed with no click
        for (int i = 0; i < 30; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(2));
            await Parked();
        }
        Assert.Equal(1, Batches);
        Assert.Single(v.Got, x => x.Kind == LiveSampleKind.Paused);
        Assert.Single(_sampler.GetRing("MSI\\NEW2022"));   // kept
        v.Watching = true;    // a click
        _clock.Advance(LiveSessionSampler.PausedPoll);
        await Until(() => Batches == 2, "sampling resumed");
        await Until(() => v.Got.Count(x => x.Kind == LiveSampleKind.Data) == 2, "the resumed sample");
        var resumed = v.Got.Last(x => x.Kind == LiveSampleKind.Data);
        Assert.All(resumed.Rows, r => Assert.Null(r.CpuMsPerSecond));   // R5: a 60 s gap at tick 2 gives no rate
    }

    [Fact]
    public async Task V8d_one_subscriber_watching_at_10_and_one_hidden_at_2_gives_batches_at_10()
    {
        var watching = new Viewer();
        var hidden = new Viewer { Watching = false };
        using var a = Sub(watching, 10);
        using var b = Sub(hidden, 2);
        await Until(() => Batches == 1, "batch 1");
        for (int i = 0; i < 10; i++)
        {
            await Parked();
            _clock.Advance(TimeSpan.FromSeconds(2));
        }
        await Until(() => Batches == 3, "two more batches in 20 s at tick 10");
        await Task.Delay(100);
        Assert.Equal(3, Batches);
    }

    [Fact]
    public void V11_the_desktop_and_its_browser_lane_resolve_ONE_sampler()
    {
        var desktop = new LiveSessionSampler(NullLogger<LiveSessionSampler>.Instance);
        var wpf = new Seeded(typeof(LiveSessionSampler), desktop);
        var services = new ServiceCollection();
        services.AddLogging();
        ServerModeService.RegisterSharedSingletons(services, wpf);
        using var browser = services.BuildServiceProvider();
        Assert.Same(desktop, browser.GetRequiredService<LiveSessionSampler>());

        // Control: AddSharedServices registers its own (so without the forward the browser lane would hold a SECOND one).
        var alone = new ServiceCollection();
        alone.AddLogging();
        ServerModeService.RegisterSharedSingletons(alone, new Seeded(typeof(object), new object()));
        using var other = alone.BuildServiceProvider();
        var fresh = other.GetRequiredService<LiveSessionSampler>();
        Assert.NotSame(desktop, fresh);
        Assert.Same(fresh, other.GetRequiredService<LiveSessionSampler>());
    }

    private sealed class Seeded : IServiceProvider
    {
        private readonly Type _t; private readonly object _o;
        public Seeded(Type t, object o) { _t = t; _o = o; }
        public object? GetService(Type serviceType) => serviceType == _t ? _o : null;
    }

    [Fact]
    public async Task S8_the_ring_holds_the_published_samples_by_reference()
    {
        var v = new Viewer();
        using var s = Sub(v, 2);
        await Until(() => v.Got.Count == 1, "batch 1");
        Assert.Same(v.Got.Single(), _sampler.GetRing("msi\\new2022").Single());   // one loop per server, any case
    }

    // ── B rows ──

    [Fact]
    public async Task B1_a_batch_slower_than_the_tick_delays_the_next_start_and_the_real_gap_is_reported()
    {
        _duringBatch = n => { if (n == 2) _clock.Advance(TimeSpan.FromSeconds(7)); return Task.CompletedTask; };
        var v = new Viewer();
        using var s = Sub(v, 5);
        await Until(() => Batches == 1, "batch 1");
        await Parked();
        _clock.Advance(TimeSpan.FromSeconds(5));
        await Until(() => Batches == 3, "batch 3 starts at once after the slow batch 2 ended");
        await Until(() => v.Got.Count == 3, "three samples");
        // Batch 2's clock was read after the 7 s, batch 3 ran at once. The ring holds the loop's order and, since ruling B12,
        // the viewer gets the same order (before B12, lane-check lc-run2 full delivered [null, 0, 12]).
        var seconds = _sampler.GetRing("MSI\\NEW2022").Select(x => x.SecondsSincePrevious).ToList();
        Assert.Equal(new double?[] { null, 12.0, 0.0 }, seconds);
        Assert.Equal(new double?[] { null, 12.0, 0.0 }, v.Got.Select(x => x.SecondsSincePrevious).ToList());
    }

    [Fact]
    public async Task B2_a_failed_batch_is_a_gap_sample_the_loop_goes_on_and_one_warning_per_change_of_state()
    {
        _fail = n => n switch { 2 or 3 => new TimeoutException(), 4 => new InvalidOperationException("x"), _ => null };
        var v = new Viewer();
        using var s = Sub(v, 2);
        for (int i = 1; i <= 5; i++)
        {
            await Until(() => v.Got.Count == i, $"sample {i}");
            if (i < 5) { await Parked(); _clock.Advance(TimeSpan.FromSeconds(2)); }
        }
        var kinds = v.Got.Select(x => x.Kind).ToList();
        Assert.Equal(new[] { LiveSampleKind.Data, LiveSampleKind.Gap, LiveSampleKind.Gap, LiveSampleKind.Gap, LiveSampleKind.Data }, kinds);
        Assert.Equal(new LiveGapReason?[] { null, LiveGapReason.Timeout, LiveGapReason.Timeout, LiveGapReason.Other, null },
            v.Got.Select(x => x.GapReason).ToList());
        Assert.All(v.Got.Where(x => x.Kind == LiveSampleKind.Gap), g => { Assert.Empty(g.Rows); Assert.Null(g.ServerUtc); });
        Assert.Equal(2, _log.All.Count(l => l.Level == LogLevel.Warning));
        Assert.Single(_log.All, l => l.Level == LogLevel.Information && l.Text.Contains("again", StringComparison.Ordinal));
        Assert.Equal(2, _sampler.GetRing("MSI\\NEW2022").Count);   // gaps never enter the ring
    }

    // ── Fix 4 rows CN1 to CN4: a read that throws after the last viewer left is a cancellation, not a failure ──

    /// <summary>
    /// Row CN1: SqlClient can answer a cancelled read with a non-cancellation exception ("A severe error occurred on the
    /// current command."), so the seam throws one once the loop's token is cancelled, as the driver does. The token is the
    /// signal: no "cannot read" Warning, no "stopped unexpectedly" Error, no gap sample. Mutant cn1-drop.
    /// </summary>
    [Fact]
    public async Task CN1_a_batch_read_that_throws_after_the_last_viewer_left_is_a_cancellation_not_a_gap()
    {
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thrown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sampler.ReadBatchAskForTests = async (_, _, ct) =>
        {
            Interlocked.Increment(ref _batches);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(() => cancelled.TrySetResult()))
            {
                inFlight.TrySetResult();
                await cancelled.Task;
            }
            thrown.TrySetResult();
            throw new InvalidOperationException("A severe error occurred on the current command.");
        };
        var v = new Viewer();
        var s = Sub(v, 2);
        await inFlight.Task.WaitAsync(TimeSpan.FromSeconds(10));
        s.Dispose();                                     // the last viewer leaves mid-read: the loop's token is cancelled
        await thrown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(100);                           // the catches run after the throw (as T11_T14)
        Assert.Equal(1, Batches);
        Assert.Equal(0, _sampler.LoopCount);
        Assert.DoesNotContain(_log.All, l => l.Level == LogLevel.Warning && l.Text.Contains("cannot read", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.All, l => l.Level == LogLevel.Error && l.Text.Contains("stopped unexpectedly", StringComparison.Ordinal));
        Assert.DoesNotContain(v.Got, x => x.Kind == LiveSampleKind.Gap);
        Assert.Empty(v.Got);
    }

    /// <summary>
    /// Row CN3: the text batch's twin of CN1. The text seam throws a non-cancellation exception once the token is cancelled:
    /// no text-failure Warning ("cannot read statement text"), no Error, no sample, no text kept (as T11_T14). Mutant cn3-drop.
    /// </summary>
    [Fact]
    public async Task CN3_a_text_batch_that_throws_after_the_last_viewer_left_is_a_cancellation_not_a_text_failure()
    {
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thrown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sampler.ReadTextForTests = async (_, _, ct) =>
        {
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(() => cancelled.TrySetResult()))
            {
                inFlight.TrySetResult();
                await cancelled.Task;
            }
            thrown.TrySetResult();
            throw new InvalidOperationException("A severe error occurred on the current command.");
        };
        var v = new Viewer();
        var s = Sub(v, 2);
        await inFlight.Task.WaitAsync(TimeSpan.FromSeconds(10));   // batch 1 read; its text batch is in flight
        s.Dispose();                                     // the last viewer leaves mid-read: the loop's token is cancelled
        await thrown.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(100);
        Assert.Equal(1, Batches);
        Assert.DoesNotContain(_log.All, l => l.Level == LogLevel.Warning && l.Text.Contains("cannot read statement text", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.All, l => l.Level == LogLevel.Error && l.Text.Contains("stopped unexpectedly", StringComparison.Ordinal));
        Assert.Empty(v.Got);
        var key = _real.Rows.Where(r => LiveStatementKey.IsUsable(r.SqlHandle)).Select(r => new LiveStatementKey(r.SqlHandle!, r.StatementStartOffset, r.StatementEndOffset, false)).First();
        Assert.Null(_sampler.GetText("MSI\\NEW2022", key));
    }

    /// <summary>
    /// Row CN4 at the batch site (T11_T14 in LiveTimelineTextAndRingTests proves it at the text site): a batch read the token
    /// cancels raises TaskCanceledException, which the existing clause passes on; nothing is logged at Warning or above and
    /// nothing is published.
    /// </summary>
    [Fact]
    public async Task CN4_a_batch_read_cancelled_by_the_token_logs_nothing_and_publishes_nothing()
    {
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sampler.ReadBatchAskForTests = async (_, _, ct) =>
        {
            Interlocked.Increment(ref _batches);
            inFlight.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return _real;
        };
        var v = new Viewer();
        var s = Sub(v, 2);
        await inFlight.Task.WaitAsync(TimeSpan.FromSeconds(10));
        s.Dispose();
        await Task.Delay(100);
        Assert.Equal(1, Batches);
        Assert.DoesNotContain(_log.All, l => l.Level >= LogLevel.Warning);
        Assert.Empty(v.Got);
    }


    [Theory]
    [InlineData("drive activity")]
    [InlineData("availability groups")]
    [InlineData("drive map")]
    public async Task C3_M3_a_tile_read_that_starts_failing_warns_once_and_tells_once_when_it_reads_again(string what)
    {
        // The seam answers each ask as the batch would: a read not asked is NotAsked with an empty set; the read under test
        // gives Read, Failed, Failed, Read on its first four asks (a failed read: its error number, an empty set).
        var script = new[] { LiveTileReadStatus.Read, LiveTileReadStatus.Failed, LiveTileReadStatus.Failed, LiveTileReadStatus.Read };
        int asked = 0;
        _sampler.ReadBatchAskForTests = (_, ask, _) =>
        {
            Interlocked.Increment(ref _batches);
            bool mine = what == "drive map" ? ask.VolRead : ask.IoRead;
            var st = LiveTileReadStatus.NotAsked;
            if (mine) st = script[Math.Min(Interlocked.Increment(ref asked), script.Length) - 1];
            int? err = st == LiveTileReadStatus.Failed ? 1222 : null;
            var io = what == "drive activity" ? st : ask.IoRead ? LiveTileReadStatus.Read : LiveTileReadStatus.NotAsked;
            var ag = what == "availability groups" ? st : ask.IoRead ? LiveTileReadStatus.Off : LiveTileReadStatus.NotAsked;
            var vol = what == "drive map" ? st : ask.VolRead ? LiveTileReadStatus.Read : LiveTileReadStatus.NotAsked;
            var real = _real.TileRead!;
            var t = real with
            {
                IoStatus = io, IoError = what == "drive activity" ? err : null,
                AgStatus = ag, AgError = what == "availability groups" ? err : null,
                VolStatus = vol, VolError = what == "drive map" ? err : null,
                Files = io == LiveTileReadStatus.Read ? real.Files : Array.Empty<LiveFileCounters>(),
                Ag = Array.Empty<LiveAgReplica>(),
                Volumes = vol == LiveTileReadStatus.Read ? real.Volumes : Array.Empty<LiveVolRow>(),
            };
            var now = _clock.UtcNow;
            return Task.FromResult(_real with { ServerUtc = now, ServerLocal = now.AddHours(13), TileRead = t });
        };
        var v = new Viewer();
        using var s = Sub(v, 30);
        await Until(() => Batches == 1, "batch 1");
        for (int i = 0; i < 16 && Volatile.Read(ref asked) < script.Length; i++) await PublishUpTo(Batches + 1, 30);
        Assert.True(Volatile.Read(ref asked) >= script.Length, $"{what}: asked only {asked} times");
        var lines = _log.All.Where(l => l.Text.Contains("the " + what + " of", StringComparison.Ordinal)).ToList();
        Assert.Single(lines, l => l.Level == LogLevel.Warning);                                       // the second Failed: no line
        Assert.Single(lines, l => l.Level == LogLevel.Information && l.Text.Contains("again", StringComparison.Ordinal));
        Assert.Contains("1222", lines.Single(l => l.Level == LogLevel.Warning).Text, StringComparison.Ordinal);   // the number, no text
        Assert.Equal(2, lines.Count);
    }

    // ── Small-stage gate ruling GR1 (rows SR-l, SR-m, SR-n; proof row PR-SR2-loop): the io cadence is measured on io-only batches ──

    [Fact]
    public async Task PR_SR2_loop_the_io_cadence_holds_10_s_when_the_volume_read_rides_an_io_batch()
    {
        // 900 s of server clock at the 2 s dial through the five-parameter seam. Own CPU per batch (integer ms: LiveOwnCost
        // holds a long): plain batches alternate 11 and 12 ms (mean 11.5; measured 11.45), an io read adds 5 (measured 4.58),
        // a volume read adds 37 (measured 37.15); NEW2022, builder-small2 q/measure.log. The loop's first batch reads io and
        // volumes (SR-m), and so does every batch where both fall due (SR-l): neither may set the cadence. With m measured on
        // io-only batches (about 16.5 - 11.5 = 5 ms) the cadence stays 10 s (a real period of 10 s plus a tick); measured on
        // an io+volume batch it locks at 60 s (gate finding G-1, mutant sr2-m-on-io-vol). The clock moves only when the loop
        // waits, so a stretched tick (4.6) slows the run without failing it.
        var ioAt = new ConcurrentQueue<DateTime>();
        int n = 0;
        _sampler.ReadBatchAskForTests = (_, ask, _) =>
        {
            Interlocked.Increment(ref _batches);
            var now = _clock.UtcNow;
            if (ask.IoRead) ioAt.Enqueue(now);
            long cpu = 11 + (Interlocked.Increment(ref n) % 2) + (ask.IoRead ? 5 : 0) + (ask.VolRead ? 37 : 0);
            var real = _real.TileRead!;
            var t = real with
            {
                IoStatus = ask.IoRead ? LiveTileReadStatus.Read : LiveTileReadStatus.NotAsked, IoError = null,
                AgStatus = ask.IoRead ? LiveTileReadStatus.Off : LiveTileReadStatus.NotAsked, AgError = null,
                VolStatus = ask.VolRead ? LiveTileReadStatus.Read : LiveTileReadStatus.NotAsked, VolError = null,
                Files = ask.IoRead ? real.Files : Array.Empty<LiveFileCounters>(),
                Ag = Array.Empty<LiveAgReplica>(),
                Volumes = ask.VolRead ? real.Volumes : Array.Empty<LiveVolRow>(),
            };
            return Task.FromResult(_real with { ServerUtc = now, ServerLocal = now.AddHours(13), TileRead = t, OwnCost = new LiveOwnCost(cpu, 0, cpu) });
        };
        var v = new Viewer();
        using var s = Sub(v, 2);
        await Until(() => Batches == 1, "batch 1");
        var end = _clock.UtcNow.AddSeconds(900);
        while (_clock.UtcNow < end)
        {
            await Until(() => _clock.Pending >= 1, "the loop waits");
            int before = Batches;
            _clock.Advance(TimeSpan.FromSeconds(2));
            // Woken: the batch runs before the loop waits again. Not woken (a stretched tick): the wait is still pending.
            await Until(() => Batches != before || _clock.Pending >= 1, "the woken loop's batch, or its wait still pending");
        }
        var at = ioAt.ToArray();
        var gaps = at.Zip(at.Skip(1), (a, b) => (b - a).TotalSeconds).ToArray();
        Assert.True(at.Length > 40, $"io reads in 900 s: {at.Length} (gaps {string.Join(",", gaps.Take(12))})");
        Assert.All(gaps, g => Assert.True(g >= 10, $"an io gap of {g} s"));
    }

    [Fact]
    public async Task PR_GR1c_loop_the_io_cadence_holds_when_the_chk_read_rides_an_io_batch_without_the_volume_read()
    {
        // the chk read is in the slow-read set at both GR1 sites (LiveBatchAsk.SlowRead). 900 s at the 2 s dial through the
        // six-parameter seam: plain batches 11 or 12 ms, an io read +10 (m = 10 ms: a 20 s cadence), a volume read +37, a chk
        // read +30. The SECOND io read returns one file the volume map does not hold (D6), which forces ONE volume read off the
        // minute, so the chk read (every minute from the first batch) later rides an io batch with no volume read (positive
        // control). Mutants (RED, modelled by builder-rest tools/sim_gr1c.py): !ask.VolRead at the cadence site (that batch
        // sets m from the chk read's cost too: a 62 s gap); !ask.VolRead at the plain-cost site (a chk-only batch joins the
        // plain mean, m falls: a 16 s gap).
        var ioAt = new ConcurrentQueue<DateTime>();
        int n = 0, ios = 0, chkOnIo = 0;
        _sampler.ReadBatchAskForTests = (_, ask, _) =>
        {
            Interlocked.Increment(ref _batches);
            var now = _clock.UtcNow;
            int io = 0;
            if (ask.IoRead) { ioAt.Enqueue(now); io = Interlocked.Increment(ref ios); }
            if (ask.IoRead && ask.ChkRead && !ask.VolRead) Interlocked.Increment(ref chkOnIo);
            long cpu = 11 + (Interlocked.Increment(ref n) % 2) + (ask.IoRead ? 10 : 0) + (ask.VolRead ? 37 : 0) + (ask.ChkRead ? 30 : 0);
            var real = _real.TileRead!;
            IReadOnlyList<LiveFileCounters> files = !ask.IoRead ? Array.Empty<LiveFileCounters>()
                : io == 2 ? real.Files.Append(new LiveFileCounters(999, 1, 0, 0, 0, 0, 0, 0, null)).ToArray() : real.Files;
            var t = real with
            {
                IoStatus = ask.IoRead ? LiveTileReadStatus.Read : LiveTileReadStatus.NotAsked, IoError = null,
                AgStatus = ask.IoRead ? LiveTileReadStatus.Off : LiveTileReadStatus.NotAsked, AgError = null,
                VolStatus = ask.VolRead ? LiveTileReadStatus.Read : LiveTileReadStatus.NotAsked, VolError = null,
                Files = files,
                Ag = Array.Empty<LiveAgReplica>(),
                Volumes = ask.VolRead ? real.Volumes : Array.Empty<LiveVolRow>(),
            };
            return Task.FromResult(_real with { ServerUtc = now, ServerLocal = now.AddHours(13), TileRead = t, OwnCost = new LiveOwnCost(cpu, 0, cpu) });
        };
        var v = new Viewer();
        using var s = Sub(v, 2);
        await Until(() => Batches == 1, "batch 1");
        var end = _clock.UtcNow.AddSeconds(900);
        while (_clock.UtcNow < end)
        {
            await Until(() => _clock.Pending >= 1, "the loop waits");
            int before = Batches;
            _clock.Advance(TimeSpan.FromSeconds(2));
            await Until(() => Batches != before || _clock.Pending >= 1, "the woken loop's batch, or its wait still pending");
        }
        var at = ioAt.ToArray();
        var gaps = at.Zip(at.Skip(1), (a, b) => (b - a).TotalSeconds).ToArray();
        Assert.True(Volatile.Read(ref chkOnIo) >= 1, $"positive control: no chk read rode an io batch without the volume read (gaps {string.Join(",", gaps.Take(12))})");
        Assert.All(gaps.Skip(2), g => Assert.InRange(g, 20, 40));
    }

    // ── O rows (second stop ruling B12): delivery order ──

    [Fact]
    public async Task O1_two_samples_published_back_to_back_to_a_fast_callback_arrive_in_publish_order()
    {
        // Batch 3 runs at once after the slow batch 2, so samples 2 and 3 are published back to back.
        _duringBatch = n => { if (n == 2) _clock.Advance(TimeSpan.FromSeconds(7)); return Task.CompletedTask; };
        var v = new Held();
        using var s = Sub(v, 5);
        await Until(() => Batches == 1, "batch 1");
        await Parked();
        _clock.Advance(TimeSpan.FromSeconds(5));
        await Until(() => v.Got.Count == 3, "three samples");
        Assert.Equal(Ring, v.Got.ToList());
        Assert.Equal(1, v.MaxRunning);
    }

    [Fact]
    public async Task O2_a_held_callback_gets_nothing_more_until_released_then_the_rest_in_order_one_at_a_time()
    {
        var v = new Held { HoldOn = 1 };
        using var s = Sub(v, 2);
        await Until(() => v.Got.Count == 1, "sample 1, held");
        await PublishUpTo(3);   // the loop ran batches 2 and 3 and waits again while sample 1 is held: Publish returned at once
        Assert.Single(v.Got);
        Assert.Equal(1, v.Calls);
        Assert.Equal(2, s.PendingDeliveries);
        v.Release.SetResult();
        await Until(() => v.Got.Count == 3, "samples 2 and 3 after the release");
        Assert.Equal(Ring, v.Got.ToList());
        Assert.Equal(1, v.MaxRunning);   // never two callbacks at once
        Assert.Equal(0, s.SkippedDeliveries);
    }

    [Fact]
    public async Task O3_a_held_callback_more_than_the_cap_behind_skips_its_oldest_waiting_samples_and_warns_once()
    {
        var v = new Held { HoldOn = 1 };
        using var s = Sub(v, 2);
        await Until(() => v.Got.Count == 1, "sample 1, held");
        await PublishUpTo(7);
        Assert.Single(v.Got);
        Assert.Equal(LiveSessionSampler.DeliveryQueueCap, s.PendingDeliveries);
        Assert.Equal(2, s.SkippedDeliveries);
        Assert.Single(_log.All, l => l.Level == LogLevel.Warning);
        v.Release.SetResult();
        await Until(() => v.Got.Count == 5, "samples 4 to 7 after the release");
        await Task.Delay(100);
        var ring = Ring;
        Assert.Equal(7, ring.Count);   // the ring still holds 1 to 7, in order
        Assert.Equal(new[] { ring[0], ring[3], ring[4], ring[5], ring[6] }, v.Got.ToList());   // 2 and 3 never arrive
        Assert.Equal(5, v.Calls);
        Assert.Equal(1, v.MaxRunning);
        Assert.Single(_log.All, l => l.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task O4_a_callback_that_throws_on_sample_1_still_gets_sample_2_after_it()
    {
        var v = new Held { ThrowOn = 1 };
        using var s = Sub(v, 2);
        await Until(() => v.Got.Count == 1, "sample 1");
        await PublishUpTo(2);
        await Until(() => v.Got.Count == 2, "sample 2");
        Assert.Equal(Ring, v.Got.ToList());
    }

    [Fact]
    public async Task O5_one_held_subscriber_never_delays_another()
    {
        var a = new Held { HoldOn = 1 };
        var b = new Held();
        using var sa = Sub(a, 2);
        using var sb = Sub(b, 2);
        await Until(() => a.Got.Count == 1 && b.Got.Count == 1, "sample 1 to both");
        for (int i = 2; i <= 7; i++)
        {
            await PublishUpTo(i);
            await Until(() => b.Got.Count == i, $"sample {i} to B while A is held");
        }
        Assert.Equal(Ring, b.Got.ToList());
        Assert.Single(a.Got);
        Assert.Equal(LiveSessionSampler.DeliveryQueueCap, sa.PendingDeliveries);
        Assert.Equal(2, sa.SkippedDeliveries);
        Assert.Equal(0, sb.PendingDeliveries);
        Assert.Equal(0, sb.SkippedDeliveries);
        a.Release.SetResult();
    }

    [Fact]
    public async Task O6_disposing_a_held_subscriber_clears_its_queue_and_no_queued_callback_starts_after_Dispose_returned()
    {
        var a = new Held { HoldOn = 1 };
        var b = new Held();   // keeps the loop running after A leaves
        var sa = Sub(a, 2);
        using var sb = Sub(b, 2);
        await Until(() => a.Got.Count == 1 && b.Got.Count == 1, "sample 1 to both");
        await PublishUpTo(3);
        Assert.Equal(2, sa.PendingDeliveries);
        sa.Dispose();
        var callsAtDispose = a.Calls;
        Assert.Equal(0, sa.PendingDeliveries);
        a.Release.SetResult();
        await PublishUpTo(5);
        await Until(() => b.Got.Count == 5, "samples 4 and 5 to B");
        await Task.Delay(100);
        Assert.Equal(1, callsAtDispose);
        Assert.Equal(1, a.Calls);   // nothing after Dispose: not the queued 2 and 3, not the later 4 and 5
        Assert.Single(a.Got);
        Assert.Equal(0, sa.PendingDeliveries);
    }

    [Fact]
    public async Task O7_a_subscriber_disposed_after_the_loop_copied_the_list_gets_no_callback_for_that_sample()
    {
        // Gate round 1, finding G6 (row O7): subscribers A then B; B's isWatching disposes A when the loop asks it right
        // after batch 2, which is after the loop copied the list [A, B] and before it delivers (RunLoopAsync:
        // Publish(Snapshot(loop).All, sample)). A gets no callback for sample 2; B gets it.
        var a = new Viewer();
        var b = new Viewer();
        int armed = 0;
        _duringBatch = n => { if (n == 2) Volatile.Write(ref armed, 1); return Task.CompletedTask; };
        var sa = Sub(a, 2);
        using var sb = _sampler.Subscribe(LiveSampleFixtures.Target("MSI\\NEW2022"), 2, () =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1) sa.Dispose();
            return true;
        }, b.Take);
        await Until(() => a.Got.Count == 1, "sample 1 to A");
        await PublishUpTo(2);
        var second = Ring[^1];
        await Until(() => b.Got.Contains(second), "sample 2 to B");
        await Task.Delay(100);
        Assert.True(sa.IsDisposed);
        Assert.Equal(0, Volatile.Read(ref armed));   // B's check ran after batch 2 and disposed A there
        Assert.Single(a.Got);
        Assert.Equal(0, sa.PendingDeliveries);
    }

    [Fact]
    public async Task X1_a_server_that_refuses_the_process_cpu_read_still_gives_a_data_sample_with_the_cpu_share_not_measured()
    {
        // Ruling B6: the inner batch's CATCH sends set 1 with the clock and NULL cpu_count and process_cpu_ms (PROVED on
        // NEW2022 and OLD2017 with a missing column); sets 2 to 4 are intact. The seam sends exactly that shape.
        _sampler.ReadBatchForTests = (_, _, _) =>
        {
            Interlocked.Increment(ref _batches);
            var now = _clock.UtcNow;
            return Task.FromResult(_real with { ServerUtc = now, ServerLocal = now.AddHours(13), CpuCount = null, ProcessCpuMs = null });
        };
        var v = new Viewer();
        using var s = Sub(v, 2);
        await Until(() => v.Got.Count == 1, "batch 1");
        await Parked();
        _clock.Advance(TimeSpan.FromSeconds(2));
        await Until(() => v.Got.Count == 2, "batch 2");
        var x = v.Got.Last();
        Assert.Equal(LiveSampleKind.Data, x.Kind);
        Assert.NotNull(x.ServerUtc);
        Assert.Null(x.SqlServerCpuPercent);
        Assert.NotEmpty(x.Rows);
        Assert.NotEmpty(x.Applications);
        Assert.NotNull(x.OwnCost);
    }

    [Fact]
    public void S5_the_own_cost_read_is_the_last_statement_of_the_batch()
    {
        // TRIPWIRE over the text the reader sends; SessionSafetyCensusTests is the structural guard over the IL. Step 2b
        // ends with the own-cost statement and holds no input buffer and no plan.
        Assert.StartsWith("DECLARE @utc_now", LiveSessionSampler.TickBatchSql, StringComparison.Ordinal);
        var batches = typeof(LiveSessionSampler)
            .GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.EndsWith("Sql", StringComparison.Ordinal))
            .ToDictionary(f => f.Name, f => (string)f.GetRawConstantValue()!);
        // Step 3 (critic rulings F1, S2, C3-L1): the card's two batches join the set; query_plan is banned in EVERY *Sql const
        // except CardPlanSql, exempt by name: the card's Plan button, B3: one press, one batch. Mutation: query_plan in
        // TextBatch5Sql (RED).
        // The busiest-statements panel (critic ruling T5's CENSUS, Y-TQ1, Z-TQ1): its four batches join the set; none is
        // exempt from the query_plan ban (its plan press is CardPlanSql's mode 3, T4).
        Assert.Equal(new[] { "CardPlanSql", "CardTextSql", "QueryStatsDetailSql", "QueryStatsNoSpillsSql", "QueryStatsProbeSql", "QueryStatsSql",
                             "TextBatch50Sql", "TextBatch5Sql", "TickBatchSql" }, batches.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var (name, sql) in batches)
        {
            Assert.True(sql.EndsWith("SELECT cpu_time, logical_reads, total_elapsed_time FROM sys.dm_exec_requests WHERE session_id = @@SPID;\n", StringComparison.Ordinal), name);
            foreach (var banned in new[] { "dm_exec_input_buffer", "INPUTBUFFER", "query_plan" })
            {
                if (banned == "query_plan" && name == nameof(LiveSessionSampler.CardPlanSql)) continue;
                Assert.False(sql.Contains(banned, StringComparison.OrdinalIgnoreCase), name + " holds " + banned);
            }
        }
        Assert.Contains("query_plan", LiveSessionSampler.CardPlanSql, StringComparison.Ordinal);   // positive control: the exemption is used
    }
}
