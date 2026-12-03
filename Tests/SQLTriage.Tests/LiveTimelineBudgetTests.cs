/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-sessions-timeline-lanes (step 2b), section 4.6 of meta
/// evidence/live-sessions-timeline-2026-11-19/BRIEF-step2b-live-timeline-lanes.md with critic rulings F3, F13, S3, S4, S10,
/// X2, X4: the cost budget (Adrian's 1% of one core). Rows B1 to B14 on the pure LiveSampleMath.StretchDecision; acceptance 6
/// (B1, B2, B3, B8 end to end: the tick in force changes the loop's real cadence on a manual clock); the X2 census over
/// LiveSampleMath's IL.
/// </summary>
public sealed class LiveTimelineBudgetTests
{
    private static readonly DateTime T0 = new(2026, 11, 21, 0, 0, 0, DateTimeKind.Utc);

    private static LiveSample At(int tick, double? costMs, DateTime serverUtc, double textMs = 0) => new()
    {
        Kind = LiveSampleKind.Data, Server = "MSI\\NEW2022", TickSeconds = tick, MadeUtc = serverUtc, ServerUtc = serverUtc,
        OwnCost = costMs is { } c ? new LiveOwnCost((long)c, 0, 0) : null,
        TextCost = textMs > 0 ? new LiveOwnCost((long)textMs, 0, 0) : null,
    };

    /// <summary><paramref name="costs"/> as consecutive samples at <paramref name="tick"/>, after <paramref name="before"/>.</summary>
    private static List<LiveSample> Run(int tick, IEnumerable<double?> costs, List<LiveSample>? before = null)
    {
        var ring = before ?? new List<LiveSample>();
        var t = ring.Count == 0 ? T0 : ring[^1].ServerUtc!.Value;
        foreach (var c in costs) { t = t.AddSeconds(tick); ring.Add(At(tick, c, t)); }
        return ring;
    }

    private static IEnumerable<double?> Same(double c, int n) => Enumerable.Repeat<double?>(c, n);

    [Fact]
    public void B1_ten_batches_over_budget_at_2_s_slow_to_5_and_say_why()
    {
        var d = LiveSampleMath.StretchDecision(Run(2, Same(30, 10)), 2, 2);
        Assert.Equal(5, d.Tick);
        Assert.Equal("Slowed to 5 s: this page cost 1.5% of one core at 2 s (budget 1%)", d.Reason);
        Assert.Equal(30.0, d.MeanMs);
    }

    [Fact]
    public void B2_S3_back_to_2_only_after_120_s_in_force()
    {
        Assert.Equal(2, LiveSampleMath.StretchDecision(Run(5, Same(9, 25)), 2, 5).Tick);   // 0.45% at 2 s, 120 s
        Assert.Equal(5, LiveSampleMath.StretchDecision(Run(5, Same(9, 24)), 2, 5).Tick);   // 115 s: stays
    }

    [Fact]
    public void B3_a_mean_between_the_two_shares_stays_slow()
    {
        var d = LiveSampleMath.StretchDecision(Run(5, Same(12, 25)), 2, 5);   // 0.6% at 2 s, 0.24% at 5 s
        Assert.Equal(5, d.Tick);
        Assert.Null(d.Reason);
    }

    [Fact]
    public void B4_over_budget_at_30_s_stays_and_says_so()
    {
        var d = LiveSampleMath.StretchDecision(Run(30, Same(400, 10)), 2, 30);
        Assert.Equal(30, d.Tick);
        Assert.StartsWith("Over budget at the slowest tick", d.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void B5_B6_a_slow_down_needs_ten_costed_samples_and_skips_those_with_no_cost()
    {
        Assert.Equal(2, LiveSampleMath.StretchDecision(Run(2, Same(30, 9)), 2, 2).Tick);   // B5
        // B6: no-cost samples are skipped and do not end the run; the ten costed ones are judged.
        var ring = Run(2, new double?[] { 30, null, 30, 30, null, 30, 30, 30, null, 30, 30, 30, 30 });
        var d = LiveSampleMath.StretchDecision(ring, 2, 2);
        Assert.Equal(5, d.Tick);
        Assert.Equal(30.0, d.MeanMs);
    }

    [Fact]
    public void B7_a_text_batch_counts_in_its_tick()
    {
        var ring = Run(2, Same(15, 9));
        ring.Add(At(2, 15, ring[^1].ServerUtc!.Value.AddSeconds(2), textMs: 60));   // mean (9 x 15 + 75) / 10 = 21 ms: 1.05%
        Assert.Equal(5, LiveSampleMath.StretchDecision(ring, 2, 2).Tick);
        Assert.Equal(2, LiveSampleMath.StretchDecision(Run(2, Same(15, 10)), 2, 2).Tick);   // 0.75% with no text batch
        Assert.Equal(75.0, LiveSampleMath.PageCostMs(ring[^1]));
    }

    [Fact]
    public void B10_B10b_one_recompile_spike_among_nine_quiet_batches_does_not_stretch()
    {
        var ring = Run(2, new double?[] { 162, 3, 3, 3, 3, 3, 3, 3, 3, 3 });   // mean 18.9 ms: 0.945%
        var d = LiveSampleMath.StretchDecision(ring, 2, 2);
        Assert.Equal(2, d.Tick);
        Assert.Equal(18.9, d.MeanMs!.Value, 6);
        // B10b: the spike as sample 1 of a NEW run at 2 s (after samples at 5 s): no change at 4 samples (1.74%) or 9.
        var after5 = Run(5, Same(3, 30));
        Assert.Equal(2, LiveSampleMath.StretchDecision(Run(2, new double?[] { 162, 3, 3, 3 }, new List<LiveSample>(after5)), 2, 2).Tick);
        Assert.Equal(2, LiveSampleMath.StretchDecision(Run(2, new double?[] { 162, 3, 3, 3, 3, 3, 3, 3, 3 }, new List<LiveSample>(after5)), 2, 2).Tick);
        Assert.Equal(2, LiveSampleMath.StretchDecision(Run(2, new double?[] { 162, 3, 3, 3, 3, 3, 3, 3, 3, 3 }, new List<LiveSample>(after5)), 2, 2).Tick);
    }

    [Fact]
    public void B11_after_a_return_old_costly_samples_at_2_s_do_not_count()
    {
        var ring = Run(2, Same(30, 10));
        Assert.Equal(5, LiveSampleMath.StretchDecision(ring, 2, 2).Tick);
        ring = Run(5, Same(9, 25), ring);
        Assert.Equal(2, LiveSampleMath.StretchDecision(ring, 2, 5).Tick);
        for (int n = 1; n <= 10; n++)
        {
            ring = Run(2, Same(3, 1), ring);
            Assert.Equal(2, LiveSampleMath.StretchDecision(ring, 2, 2).Tick);   // the run at 2 s is the new samples only
        }
    }

    [Fact]
    public void B12_recompile_spikes_stretch_at_most_once_per_120_s()
    {
        // G5's shape: 200 batches at a requested 2 s, 22 recompiles of 19 to 162 ms, the rest 3 ms; the loop's real rule.
        var ring = new List<LiveSample>();
        int inForce = 2, spikes = 0;
        var t = T0;
        var ups = new List<DateTime>();
        for (int i = 0; i < 200; i++)
        {
            double cost = 3;
            if (i % 9 == 4 && spikes < 22) { cost = 19 + spikes * 143 / 21.0; spikes++; }
            t = t.AddSeconds(inForce);
            ring.Add(At(inForce, cost, t));
            var d = LiveSampleMath.StretchDecision(ring, 2, inForce);
            if (d.Tick > inForce) ups.Add(t);
            inForce = d.Tick;
        }
        Assert.Equal(22, spikes);
        Assert.True(ups.Zip(ups.Skip(1)).All(p => p.Second - p.First >= TimeSpan.FromSeconds(120)),
            "stretches at " + string.Join(", ", ups.Select(u => (u - T0).TotalSeconds)));
    }

    [Fact]
    public void B13_a_hidden_page_counts_dwell_on_the_server_clock()
    {
        var ring = Run(5, Same(9, 5));
        var gap = ring[^1].ServerUtc!.Value.AddMinutes(3);
        ring.Add(At(5, 9, gap));
        Assert.Equal(2, LiveSampleMath.StretchDecision(ring, 2, 5).Tick);   // ruled acceptable: the return may fire at once
    }

    [Fact]
    public void B14_the_first_ten_samples_of_a_loop_with_a_ring_read_and_a_text_batch_do_not_stretch()
    {
        // Figures PROVED by builder-rest and builder-rest2 (NEW2022): tick 5.26 ms quiet and 16.79 ms at 500 idle
        // connections; the first ring read +0.68 / +3.71 ms; a 50-key text batch at most 0.08 ms.
        foreach (var (tick, first) in new[] { (5.26, 5.26 + 0.68 + 0.08), (16.79, 16.79 + 3.71 + 0.08) })
        {
            var ring = Run(2, new double?[] { first }.Concat(Same(tick, 9)));
            var d = LiveSampleMath.StretchDecision(ring, 2, 2);
            Assert.Equal(2, d.Tick);
            Assert.True(LiveSampleMath.CoreShare(d.MeanMs!.Value, 2) < LiveSampleMath.BudgetShareOfCore);
        }
    }

    // ── acceptance 6: B1, B8, B2, B3 end to end on the loop ──

    [Fact]
    public async Task Acceptance6_the_tick_in_force_changes_the_loops_cadence()
    {
        var clock = new LiveSessionSamplerTests.ManualClock();
        using var sampler = new LiveSessionSampler(NullLogger<LiveSessionSampler>.Instance) { Clock = clock };
        double cost = 30;
        var real = LiveSampleFixtures.Batch("new2022", 2);
        int batches = 0;
        sampler.ReadBatchForTests = (_, _, _) =>
        {
            Interlocked.Increment(ref batches);
            var now = clock.UtcNow;
            return Task.FromResult(real with { ServerUtc = now, ServerLocal = now.AddHours(13), Rows = Array.Empty<LiveRawRow>(), OwnCost = new LiveOwnCost((long)cost, 0, 0) });
        };
        sampler.ReadTextForTests = (_, _, _) => throw new InvalidOperationException("no keys expected");
        var got = new ConcurrentQueue<LiveSample>();
        using var sub = sampler.Subscribe(LiveSampleFixtures.Target(), 2, () => true, s => { got.Enqueue(s); return Task.CompletedTask; });

        async Task Until(Func<bool> c, string what)
        {
            var end = DateTime.UtcNow.AddSeconds(10);
            while (!c()) { if (DateTime.UtcNow > end) throw new TimeoutException(what); await Task.Delay(5); }
        }
        async Task Advance(int seconds) { await Until(() => clock.Pending > 0, "the loop to wait"); clock.Advance(TimeSpan.FromSeconds(seconds)); }

        await Until(() => got.Count == 1, "sample 1");
        for (int i = 2; i <= 10; i++) { await Advance(2); await Until(() => got.Count == i, "sample " + i); }
        var tenth = got.Last();
        Assert.Equal(2, tenth.TickSeconds);
        Assert.Equal("Slowed to 5 s: this page cost 1.5% of one core at 2 s (budget 1%)", tenth.StretchReason);   // B1
        // The cadence is now 5 s: 2 s later no batch; 5 s after the last start, one.
        await Advance(2);
        await Task.Delay(100);
        Assert.Equal(10, Volatile.Read(ref batches));
        await Advance(3);
        await Until(() => got.Count == 11, "sample 11");
        var eleventh = got.Last();
        Assert.Equal(5, eleventh.TickSeconds);
        Assert.Equal(2, eleventh.RequestedTickSeconds);
        Assert.NotNull(eleventh.StretchReason);
        // B9: the viewer picks 10 while the floor is 5: in force 10 (the floor never speeds a tick up).
        sub.ChangeTick(10);
        await Advance(10);
        await Until(() => got.Count == 12, "sample 12");
        Assert.Equal(10, got.Last().TickSeconds);
        Assert.Equal(10, got.Last().RequestedTickSeconds);
        // B8: the viewer picks 2 again; the floor (5) still holds, a pick never clears it.
        sub.ChangeTick(2);
        await Advance(10);
        await Until(() => got.Count == 13, "sample 13");
        await Advance(5);
        await Until(() => got.Count == 14, "sample 14");
        Assert.Equal(5, got.Last().TickSeconds);
        Assert.Equal(2, got.Last().RequestedTickSeconds);
        cost = 12;   // B3: 0.6% at 2 s, 0.24% at 5 s
        for (int i = 15; i <= 40; i++) { await Advance(5); await Until(() => got.Count == i, "sample " + i); }
        Assert.Equal(5, got.Last().TickSeconds);
        Assert.Equal(2, got.Last().RequestedTickSeconds);
        cost = 9;    // B2: 0.45% at 2 s; back to 2 once 10 such samples are the window
        for (int i = 41; i <= 50; i++) { await Advance(5); await Until(() => got.Count == i, "sample " + i); }
        await Advance(2);
        await Until(() => got.Count == 51, "sample 51");
        Assert.Equal(2, got.Last().TickSeconds);
        Assert.Null(got.Last().StretchReason);
    }
}

/// <summary>
/// (IL, by method body; a lambda or local function counts for the method that holds it). A class of its own so that it pins
/// no number (ProductCountGuardCensusTests).
/// </summary>
[PinsNoProductNumber("reads LiveSampleMath's IL for calls to two getters by name; it pins no count of product sites")]
public sealed class LiveSampleMathCostCensusTests
{
    // ── X2: one cost function (IL census, by method body) ──

    [Fact]
    public void X2_no_public_method_but_PageCostMs_reads_a_samples_own_cost()
    {
        var getters = new[] { typeof(LiveSample).GetProperty(nameof(LiveSample.OwnCost))!.GetMethod!,
                              typeof(LiveSample).GetProperty(nameof(LiveSample.TextCost))!.GetMethod! };
        var readers = new SortedSet<string>(StringComparer.Ordinal);
        var types = new[] { typeof(LiveSampleMath) }.Concat(typeof(LiveSampleMath).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public));
        foreach (var type in types)
            foreach (var m in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (IlCalls(m).Any(c => getters.Contains(c))) readers.Add(OwnerName(m));
        Assert.True(readers.Contains("PageCostMs"), "positive control: PageCostMs reads the costs");
        Assert.True(readers.SetEquals(new[] { "PageCostMs" }), "a second reader of a sample's own cost: " + string.Join(", ", readers));
    }

    /// <summary>A compiler-generated method (a lambda or local function) belongs to the method its name starts with.</summary>
    private static string OwnerName(MethodInfo m)
    {
        var name = m.Name;
        if (name.StartsWith('<') && name.IndexOf('>') > 1) return name[1..name.IndexOf('>')];
        return name;
    }

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => o.Value);

    /// <summary>The methods a method body calls: its IL decoded opcode by opcode (operand sizes from the OpCodes table).</summary>
    internal static IEnumerable<MethodBase> IlCalls(MethodBase m)
    {
        var il = m.GetMethodBody()?.GetILAsByteArray();
        if (il == null) yield break;
        int i = 0;
        while (i < il.Length)
        {
            short v = il[i] == 0xFE ? (short)(0xFE00 | il[i + 1]) : il[i];
            i += il[i] == 0xFE ? 2 : 1;
            var op = OpCodesByValue[v];
            int size = op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                _ => 4,
            };
            if (op.OperandType == OperandType.InlineMethod)
            {
                MethodBase? callee = null;
                try { callee = m.Module.ResolveMethod(BitConverter.ToInt32(il, i), m.DeclaringType?.GetGenericArguments(), m.IsGenericMethod ? m.GetGenericArguments() : null); }
                catch (ArgumentException) { }
                if (callee != null) yield return callee;
            }
            i += size;
        }
    }
}
