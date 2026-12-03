/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests.Editions;

/// <summary>
/// licence (no bundle, or the Free bundle) nothing refuses, hides or degrades an audit, a result or the work view for
/// instance count or recency; a paid licence keeps its seats exactly as before. Every row acts only on fixtures under its
/// own temp folder.
/// </summary>
public sealed class FreeEditionUnlimitedTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "a7-free-unlimited-" + Guid.NewGuid().ToString("N"));
    private int _seq;

    public FreeEditionUnlimitedTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private SeatRegister Register(IBundleAccessor bundle)
    {
        var name = "seats-" + Guid.NewGuid().ToString("N");
        return new SeatRegister(bundle, NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, name + ".db"), keyPath: Path.Combine(_dir, name + ".key"));
    }

    private InstanceFingerprint Fp(string machine) => new()
    {
        MachineName = machine,
        ServerName = machine,
        MasterCreateDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(++_seq),
    };

    private static InstanceFingerprintProbe.FingerprintProbeResult Probed(InstanceFingerprint fp) => new(fp, null);

    private static readonly string[] Three = { "SQL-A", "SQL-B", "SQL-C" };

    /// <summary>The two free states: no bundle at all, and the Free bundle.</summary>
    public static TheoryData<string> FreeStates => new() { "no-bundle", "free-bundle" };

    private static IBundleAccessor FreeState(string state) => state == "no-bundle"
        ? new BundleAccessor()
        : new FakeBundleAccessor { Tier = Tier.Free, IsUnlocked = true };

    private static BundleAccessor Accessor(ManifestFeatures features, Tier tier)
    {
        var a = new BundleAccessor();
        a.Replace(VerifiedBundle.ForTests(new BundleManifest { ClientName = "A7 test", Features = features }, tier));
        return a;
    }

    [Theory]
    [MemberData(nameof(FreeStates))]
    public void No_licence_admits_shows_and_works_on_three_instances(string state)
    {
        var bundle = FreeState(state);
        Assert.Null(CommunityInstanceCap.EffectiveSeats(bundle));
        var seats = Register(bundle);

        foreach (var name in Three)
        {
            var fp = Fp(name);
            Assert.Null(SeatRunGate.Decide(seats, Probed(fp), name, null));        // the run gate admits
            Assert.True(seats.AdmitProbed(fp, name).Admitted);
        }
        Assert.All(Three, n => Assert.True(seats.IsSeated(n), n + " hidden"));   // results shown
        var filter = seats.Filter(Three);
        Assert.Empty(filter.Excluded);
        Assert.Null(filter.ExclusionNotice);
        Assert.Equal(Three.OrderBy(n => n), seats.WorkableOf(Three).OrderBy(n => n));   // the work view is not degraded
        Assert.True(seats.CanAdmit(4).Allowed);                                     // a fourth server may be added
        Assert.False(seats.IsLocked);
        Assert.True(seats.Status().Unlimited);
    }

    /// <summary>Row 18 (builder's ruling): with no licence no seat is held, so removing a server never locks.</summary>
    [Theory]
    [MemberData(nameof(FreeStates))]
    public void No_licence_remove_holds_no_lock(string state)
    {
        var seats = Register(FreeState(state));
        var mgr = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats,
            Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-connections.json"));
        for (int i = 0; i < Three.Length; i++)
        {
            Assert.True(mgr.AddConnection(new ServerConnection { Id = "p" + i, ServerNames = Three[i], UseWindowsAuthentication = true }).Succeeded);
            Assert.True(seats.AdmitProbed(Fp(Three[i]), Three[i]).Admitted);
        }
        Assert.Equal(Three.OrderBy(n => n), mgr.GetEnabledServerNames().OrderBy(n => n));
        Assert.Null(mgr.SelectorCoverageLine());
        Assert.False(seats.IsLocked);
        Assert.True(mgr.RemoveConnection("p1").Succeeded);
        Assert.False(seats.IsLocked);
    }

    [Fact]
    public void No_bundle_demo_allocation_is_unlimited()
    {
        var bundle = new BundleAccessor();
        Assert.Equal(0, bundle.Features.DemoCorpusInstancesPer24h);
        var ledger = new DemoRunLedger(bundle, NullLogger<DemoRunLedger>.Instance, Path.Combine(_dir, "ledger-nobundle.json"));
        Assert.True(ledger.TryAdmitRun(Three).Allowed);
        foreach (var n in Three) ledger.RecordRun(n);
        Assert.True(ledger.TryAdmitRun(new[] { "SQL-D" }).Allowed);
    }

    [Fact]
    public void Field_absent_demo_allocation_is_unlimited()
    {
        Assert.Equal(0, Accessor(new ManifestFeatures(), Tier.Free).Features.DemoCorpusInstancesPer24h);
        Assert.Equal(0, Accessor(new ManifestFeatures(), Tier.Full).Features.DemoCorpusInstancesPer24h);
        Assert.Equal(0, new BundleFeatures(false, false, false, Array.Empty<int>()).DemoCorpusInstancesPer24h);   // the record default
    }

    /// <summary>Unchanged by A7: an expired demo keeps its Full bundle, so its allocation reverts to 1, never to 0.</summary>
    [Fact]
    public void Full_demo_past_its_expiry_reverts_to_one()
    {
        var past = DateTime.UtcNow.AddDays(-30).ToString("O");
        Assert.Equal(1, Accessor(new ManifestFeatures { DemoExpiryUtc = past, DemoCorpusInstancesPer24h = 5 }, Tier.Full).Features.DemoCorpusInstancesPer24h);
        Assert.Equal(1, Accessor(new ManifestFeatures { DemoExpiryUtc = past }, Tier.Full).Features.DemoCorpusInstancesPer24h);
    }

    [Fact]
    public void Full_demo_with_a_malformed_expiry_reverts_to_one()
    {
        Assert.Equal(1, Accessor(new ManifestFeatures { DemoExpiryUtc = "not-a-date", DemoCorpusInstancesPer24h = 5 }, Tier.Full).Features.DemoCorpusInstancesPer24h);
    }

    /// <summary>Paid seats exactly as before: a licence of 3 refuses adding a 4th server and hides the 4th instance's
    /// results; the run itself is admitted (INV-U5a-10).</summary>
    [Fact]
    public void Paid_three_seats_refuse_and_hide_the_fourth_instance()
    {
        var seats = Register(new FakeBundleAccessor
        {
            Tier = Tier.Full,
            IsUnlocked = true,
            Features = new BundleFeatures(false, true, true, Array.Empty<int>(), InstanceSeats: 3),
        });
        var four = Three.Append("SQL-D").ToArray();
        foreach (var n in four)
            Assert.Null(SeatRunGate.Decide(seats, Probed(Fp(n)), n, null));
        Assert.All(Three, n => Assert.True(seats.IsSeated(n)));
        Assert.False(seats.IsSeated("SQL-D"));
        Assert.Equal(new[] { "SQL-D" }, seats.Filter(four).Excluded.ToArray());
        var add = seats.CanAdmit(4);
        Assert.False(add.Allowed);
        Assert.Equal("That would configure 4 instances against a 3-instance licence. Remove an instance first, or contact sqldba for a larger licence.", add.Reason);
        Assert.False(seats.Status().Unlimited);
    }

    /// <summary>The cap's members do not exist (delete over guard): the strongest census of a deleted gate.</summary>
    [Fact]
    public void The_cap_members_are_absent()
    {
        var product = typeof(SeatRegister).Assembly;
        foreach (var gone in new[]
                 {
                     "SQLTriage.Data.Services.Editions.CommunityCapTransition",
                     "SQLTriage.Data.Services.Editions.ICommunityCapTransition",
                     "SQLTriage.Components.Shared.InstanceCapNotice",
                 })
            Assert.Null(product.GetType(gone));

        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        Assert.Empty(typeof(ISeatRegister).GetMembers(All).Where(m => m.Name.Contains("IsCommunityCapped") || m.Name.Contains("IsKnownNameOfSeatedInstance")));
        Assert.Empty(typeof(SeatRegister).GetMembers(All).Where(m => m.Name.Contains("IsCommunityCapped") || m.Name.Contains("ReadOnlyGrace")));
        Assert.Equal(new[] { "EffectiveSeats", "IsCodeOwned" },
            typeof(CommunityInstanceCap).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(m => m.Name).OrderBy(n => n).ToArray());
        Assert.Empty(typeof(CommunityInstanceCap).GetFields(All));
        Assert.Empty(typeof(EditionCopy).GetMembers(All).Where(m => m.Name.StartsWith("InstanceCap", StringComparison.Ordinal)
            || m.Name is "FreeNotMonitored" or "InstanceNotIdentified" or "InstanceRegisterFault" or "FreeASeat"));
    }
}
