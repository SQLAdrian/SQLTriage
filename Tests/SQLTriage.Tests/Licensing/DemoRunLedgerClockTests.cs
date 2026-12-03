/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// M1 (lane bundle-licence-seats), done (b): the demo throttle's claim STAMP decides when its slot frees, so RecordRun
/// stamps max(licence now, licence high-water, latest claim held) and Prune compares against the licence clock. The 48 h
/// RollbackAllowance is wider than the 24 h window, so a stamp of EffectiveNowUtc alone would still free the slot when a
/// clock set back 30 h is restored: the 30 h case is the one that needs the high-water term.
///
/// <para>The set-back clock is the REAL PC clock and the mark sits AHEAD of it, so the mutation "RecordRun stamps the bare
/// DateTime.UtcNow" stamps the set-back time and the slot frees at once on restore: red. A Prune-only mutation is not a
/// proof (a set-back clock keeps claims LONGER), so none is offered here.</para>
/// Census twin: LicenceClockReadCensusTests (DemoRunLedger.RecordRun, Prune and BuildBlockReason left its allow-list).
/// </summary>
public sealed class DemoRunLedgerClockTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"demo-ledger-clock-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        try { if (File.Exists(_path)) File.Delete(_path); } catch { /* best-effort */ }
    }

    private static FakeBundleAccessor Bundle() => new()
    {
        Features = new BundleFeatures(
            RagEnabled: false, SpBlitzImport: true, FullCorpus: false,
            PermittedCheckIds: Array.Empty<int>(),
            DemoCorpusInstancesPer24h: 1),
    };

    [Theory]
    [InlineData(30)]
    [InlineData(72)]
    public void A_claim_made_with_the_clock_set_back_still_blocks_for_24_hours_after_its_stamp(int hoursBack)
    {
        var pc = DateTime.UtcNow;
        var mark = pc.AddHours(hoursBack);           // the licence has seen this time; the PC clock is set back to pc
        var bundle = Bundle();
        var clock = bundle.UseManualClock(pc);
        bundle.PublishHighWater(mark);
        var ledger = new DemoRunLedger(bundle, NullLogger<DemoRunLedger>.Instance, _path);

        Assert.True(ledger.CanRun("SQL-A").Allowed);
        ledger.RecordRun("SQL-A");

        // Restore the clock to the mark: B is still refused, and the slot frees 24 h after the STAMP (the mark).
        clock.Set(mark);
        var refused = ledger.CanRun("SQL-B");
        Assert.False(refused.Allowed);
        Assert.Equal(mark + TimeSpan.FromHours(24), refused.UnlocksUtc);

        clock.Set(mark + TimeSpan.FromHours(23));
        Assert.False(ledger.CanRun("SQL-B").Allowed);

        clock.Set(mark + TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1));
        Assert.True(ledger.CanRun("SQL-B").Allowed);
    }

    /// <summary>The floored stamp persists: a fresh ledger over the same file (a restart) still blocks B.</summary>
    [Fact]
    public void The_floored_stamp_survives_a_restart()
    {
        var pc = DateTime.UtcNow;
        var mark = pc.AddHours(30);
        var bundle = Bundle();
        var clock = bundle.UseManualClock(pc);
        bundle.PublishHighWater(mark);
        new DemoRunLedger(bundle, NullLogger<DemoRunLedger>.Instance, _path).RecordRun("SQL-A");

        clock.Set(mark + TimeSpan.FromHours(1));
        var reopened = new DemoRunLedger(bundle, NullLogger<DemoRunLedger>.Instance, _path);
        Assert.False(reopened.CanRun("SQL-B").Allowed);
        Assert.True(reopened.CanRun("SQL-A").Allowed);
    }

    /// <summary>With no mark and the clock untouched the meter behaves as before: a slot frees 24 h after first use.</summary>
    [Fact]
    public void Without_a_mark_the_window_is_24_hours_from_the_pc_clock()
    {
        var pc = DateTime.UtcNow;
        var bundle = Bundle();
        var clock = bundle.UseManualClock(pc);
        var ledger = new DemoRunLedger(bundle, NullLogger<DemoRunLedger>.Instance, _path);
        ledger.RecordRun("SQL-A");

        clock.Set(pc + TimeSpan.FromHours(23));
        Assert.False(ledger.CanRun("SQL-B").Allowed);
        clock.Set(pc + TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1));
        Assert.True(ledger.CanRun("SQL-B").Allowed);
    }
}
