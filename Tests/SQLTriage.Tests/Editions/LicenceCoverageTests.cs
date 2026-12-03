/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Editions;

/// <summary>
/// list decides a FLAG only. ISeatRegister.Coverage is the one rule (Covered / NotCovered / NotBound / Unknown); a paid
/// install never refuses or stops work because of it (D1 / INV-U5a-10 kept), so COPYING an install still works on
/// unlisted servers (Adrian Q2): the list gives visibility, not enforcement. v1 leases and bundles with no lease
/// requirement are NotBound and never flagged; a name with no probed fingerprint is Unknown.
/// </summary>
public sealed class LicenceCoverageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "s2-coverage-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;

    public LicenceCoverageTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private static InstanceFingerprint Fp(string machine) => new()
    {
        MachineName = machine,
        ServerName = machine,
        MasterCreateDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private static readonly InstanceFingerprint Listed = Fp("LISTED");
    private static readonly InstanceFingerprint Unlisted = Fp("UNLISTED");

    /// <summary>A paid (Full, unlimited seats) bundle whose deciding v2 lease lists only <see cref="Listed"/>.</summary>
    private static FakeBundleAccessor PaidV2() => new()
    {
        IsUnlocked = true,
        Tier = Tier.Full,
        Features = new BundleFeatures(false, true, true, Array.Empty<int>(), LeaseRequired: true),
        LeaseCoveredInstances = new[] { new LeaseCoveredInstance(Listed.Hash, "LISTED") },
    };

    /// <summary>A register in its OWN base folder: a fresh seat-register.db (a copied install, or a deleted db).</summary>
    private SeatRegister FreshInstall(IBundleAccessor bundle)
    {
        var baseDir = Path.Combine(_dir, "install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(baseDir, "Config"));
        return new SeatRegister(bundle, NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(baseDir, "Data", "seat-register.db"), keyPath: Path.Combine(baseDir, "Config", ".seat-register-key"));
    }

    /// <summary>Done: a copied install with the same v2 lease ADMITS an unlisted probed instance (the run goes ahead) and
    /// flags it NotCovered; a listed one is Covered; a second fresh register (seat-register.db deleted) answers the same.
    /// Mutation: Coverage drops the list check: red.</summary>
    [Fact]
    public void A_copied_install_runs_on_an_unlisted_instance_and_flags_it()
    {
        var bundle = PaidV2();
        foreach (var seats in new[] { FreshInstall(bundle), FreshInstall(bundle) })
        {
            Assert.True(seats.AdmitProbed(Unlisted, "SQL-UNLISTED").Admitted, "a paid install is never refused by the list (D1)");
            Assert.True(seats.AdmitProbed(Listed, "SQL-LISTED").Admitted);
            Assert.Equal(SeatCoverage.NotCovered, seats.Coverage("SQL-UNLISTED"));
            Assert.Equal(SeatCoverage.Covered, seats.Coverage("SQL-LISTED"));
            // Still reported: the flag does not filter.
            var f = seats.Filter(new[] { "SQL-LISTED", "SQL-UNLISTED" });
            Assert.Equal(2, f.Seated.Count);
            Assert.Equal(new[] { "SQL-UNLISTED" }, f.NotCovered.ToArray());
        }
    }

    /// <summary>A name with no probed fingerprint is Unknown, never NotCovered. Mutation: flag NotCovered on a name alone: red.</summary>
    [Fact]
    public void A_name_never_probed_is_Unknown_not_flagged()
    {
        var seats = FreshInstall(PaidV2());
        Assert.Equal(SeatCoverage.Unknown, seats.Coverage("SQL-NEVER-PROBED"));
        Assert.Empty(seats.Filter(new[] { "SQL-NEVER-PROBED" }).NotCovered);
    }

    [Fact]
    public void A_v1_lease_a_no_lease_bundle_and_the_free_edition_are_NotBound()
    {
        var v1 = PaidV2(); v1.LeaseCoveredInstances = null;   // a v1 lease, or a bundle that needs no lease
        var free = PaidV2(); free.Tier = Tier.Free;          // a list never binds the free edition
        foreach (var bundle in new[] { v1, free })
        {
            var seats = FreshInstall(bundle);
            seats.AdmitProbed(Unlisted, "SQL-UNLISTED");
            Assert.Equal(SeatCoverage.NotBound, seats.Coverage("SQL-UNLISTED"));
            Assert.Null(seats.Filter(new[] { "SQL-UNLISTED" }).CoverageFlagNotice);
        }
    }

    /// <summary>Done: the report note names the NotCovered instances (SeatFilter.CoverageFlagNotice, line 4), read by
    /// ReportBundleService.GatherEstateRollup (structural: it reads CoverageFlagNotice).</summary>
    [Fact]
    public void The_report_note_names_the_instances_not_on_the_list()
    {
        var seats = FreshInstall(PaidV2());
        seats.AdmitProbed(Unlisted, "SQL-UNLISTED");
        seats.AdmitProbed(Listed, "SQL-LISTED");
        var notice = seats.Filter(new[] { "SQL-LISTED", "SQL-UNLISTED" }).CoverageFlagNotice;
        Assert.Equal("SQL-UNLISTED: " + EditionCopy.NotCoveredByLicence, notice);

        // The IL read below is a presence (the rollup calls the note's getter); this class also pins numbers elsewhere, so the
        // IL read first refuses a foreign build configuration (ProductCountGuardCensusTests).
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            typeof(SeatFilter).Assembly, _out, "GatherEstateRollup's IL must call SeatFilter.CoverageFlagNotice (a presence read off the built product)");
        var gather = typeof(SQLTriage.Data.Services.ReportBundleService).GetMethod("GatherEstateRollup", ProductIl.All)!;
        Assert.NotNull(gather);
        var getter = typeof(SeatFilter).GetProperty(nameof(SeatFilter.CoverageFlagNotice))!.GetMethod!;
        Assert.Contains(ProductIl.WithStateMachine(gather).SelectMany(ProductIl.Callees), c => c == getter);
    }

    /// <summary>Done: a host mismatch WARNS (line 5) and changes nothing: the v2 lease still unlocks Full.</summary>
    [Fact]
    public void A_host_mismatch_warns_and_changes_nothing()
    {
        Assert.Equal(EditionCopy.LicenceHostDiffers("OTHER-HOST"), EditionCopy.LicenceHostWarning("OTHER-HOST", "THIS-HOST"));
        Assert.Null(EditionCopy.LicenceHostWarning("this-host", "THIS-HOST"));   // case-insensitive
        Assert.Null(EditionCopy.LicenceHostWarning(null, "THIS-HOST"));

        using var h = new LeaseHarness();
        var t0 = LeaseHarness.T0;
        h.Bundle();
        var other = "NOT-" + Environment.MachineName;
        BundleFixtureFactory.WriteLeaseJson(h.InstallDir, "a.lease", BundleFixtureFactory.LeaseJsonV2(
            LeaseHarness.Id, LeaseHarness.Client, "active", t0.AddDays(-30), t0.AddDays(150),
            new[] { (Listed.Hash, "LISTED") }, installHost: other));
        h.SaveKey();
        var (_, acc, _) = h.Boot();

        Assert.True(LeaseHarness.IsFull(acc), "the host warning never refuses");
        Assert.Equal(other, acc.LeaseInstallHost);
        Assert.Equal(Listed.Hash, Assert.Single(acc.LeaseCoveredInstances!).Fingerprint);
        Assert.Equal(EditionCopy.LicenceHostDiffers(other), EditionCopy.LicenceHostWarning(acc.LeaseInstallHost, Environment.MachineName));
    }

    [Fact]
    public void The_six_approved_lines_are_verbatim()
    {
        Assert.Equal("Create licence request", EditionCopy.LicenceRequestButton);
        Assert.Equal("Downloads a small file with your company name, this server's domain and host name, and the SQL Server instances you tick. "
            + "Send it to SQLDBA. Your licence will cover those instances. For an availability group, tick every replica.", EditionCopy.LicenceRequestHelp);
        Assert.Equal("Licence request downloaded. Send it to SQLDBA.", EditionCopy.LicenceRequestDownloaded);
        Assert.Equal("Not covered by your licence. Add it with a new licence request.", EditionCopy.NotCoveredByLicence);
        Assert.Equal("This licence was issued for HOST-01. It still works here. Tell SQLDBA if you moved SQLTriage.", EditionCopy.LicenceHostDiffers("HOST-01"));
        // Line 6 (the free "not monitored" line) is deleted: the free edition works on every server (A7).
        // The request panel shows lines 1-3 through LicenceRequestCopy, which holds no second copy of them.
        Assert.Equal(EditionCopy.LicenceRequestButton, LicenceRequestCopy.Button);
        Assert.Equal(EditionCopy.LicenceRequestHelp, LicenceRequestCopy.Help);
        Assert.Equal(EditionCopy.LicenceRequestDownloaded, LicenceRequestCopy.Downloaded);
    }
}
