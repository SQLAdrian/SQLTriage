/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using SQLTriage.Tests.Licensing.Fixtures;
using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Cli;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests.Cli;

/// <summary>
/// Fix round 1, R9 (V3-06, AC-03, AC-04, AC-12, FC-03): `SQLTriage.exe --audit --release-seat <name>` moves the one
/// seat. ReleaseSeatCommand.Run over a REAL SeatRegister (SQLCipher store, HMAC chain); nothing touches SQL Server.
/// </summary>
public sealed class CliReleaseSeatTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u5a-cli-release-" + Guid.NewGuid().ToString("N"));
    private int _seq;

    public CliReleaseSeatTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private SeatRegister Register(FakeBundleAccessor bundle)
    {
        var name = "seats-" + Guid.NewGuid().ToString("N");
        return new SeatRegister(bundle, NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, name + ".db"), keyPath: Path.Combine(_dir, name + ".key"));
    }

    /// <summary>A register over a NAMED store, so a second register (another process's view) can reopen it.</summary>
    private SeatRegister At(string store, FakeBundleAccessor bundle) =>
        new(bundle, NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, store + ".db"), keyPath: Path.Combine(_dir, store + ".key"));

    private static string Store() => "seats-" + Guid.NewGuid().ToString("N");

    private static SeatState State(SeatRegister seats, InstanceFingerprint fp) =>
        seats.Status().Rows.Single(r => r.Fingerprint == fp.Hash).State;

    // A7 (lane bundle-community-public-download): the free edition holds no seats (it is unlimited), so the seat-moving
    // rows run on a paid one-seat licence; a free PROCESS is the RunCli freeEdition flag (row 7).
    private static FakeBundleAccessor OneSeat() => new()
    {
        Tier = Tier.Full,
        Features = new BundleFeatures(false, true, true, Array.Empty<int>(), InstanceSeats: 1),
    };

    private InstanceFingerprint Fp(string machine) => new()
    {
        MachineName = machine,
        ServerName = machine,
        MasterCreateDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(++_seq),
    };

    private static (int Exit, string Out, string Err) Run(ISeatRegister seats, string[] configured, string name)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var exit = ReleaseSeatCommand.Run(seats, configured, name, o, e);
        return (exit, o.ToString().TrimEnd('\r', '\n'), e.ToString().TrimEnd('\r', '\n'));
    }

    /// <summary>The CLI's entry (E3/E4's overload): the Manage Servers list from a real manager, and E4's bool.</summary>
    private static (int Exit, string Out, string Err) RunCli(ISeatRegister seats, ServerConnectionManager mgr, bool fullLicenceUnreadable, bool freeEdition, string name)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var exit = ReleaseSeatCommand.Run(seats, mgr, fullLicenceUnreadable, freeEdition, name, o, e);
        return (exit, o.ToString().TrimEnd('\r', '\n'), e.ToString().TrimEnd('\r', '\n'));
    }

    /// <summary>A real Manage Servers list over a file in its own folder (seats: null, so the list is the only input).</summary>
    private ServerConnectionManager Manager(string path) =>
        new(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: path);

    private string NewFolder(string name)
    {
        var d = Path.Combine(_dir, name + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public void Release_moves_the_cli_seat()
    {
        var seats = Register(OneSeat());
        Assert.True(seats.ClaimOnProbe(Fp("OLD2017"), @".\old2017").Allowed);
        var (exit, stdout, stderr) = Run(seats, Array.Empty<string>(), @".\old2017");
        Assert.Equal(0, exit);
        Assert.Equal(@"Seat released: .\old2017. The next instance you audit takes the seat.", stdout);
        Assert.Equal(string.Empty, stderr);
        Assert.True(seats.AdmitProbed(Fp("PROD01"), "PROD01").Admitted);
    }

    [Fact]
    public void Release_on_an_estate_with_extras_names_the_new_seat()
    {
        var bundle = new FakeBundleAccessor { Tier = Tier.Full };   // unlimited: three seated
        var seats = Register(bundle);
        var fps = new[] { Fp("A"), Fp("B"), Fp("C") };
        Assert.True(seats.ClaimOnProbe(fps[0], "A").Allowed);
        Assert.True(seats.ClaimOnProbe(fps[1], "B").Allowed);
        Assert.True(seats.ClaimOnProbe(fps[2], "C").Allowed);
        // One seat and swaps to spare (the free edition's unbounded swaps are gone with its cap, A7), so the register
        // is not locked and the release passes the seat on.
        bundle.Features = new BundleFeatures(false, true, true, Array.Empty<int>(), InstanceSeats: 1, InstanceSwapsAllowed: 10);
        bundle.RaiseStateChanged();

        var (exit, stdout, _) = Run(seats, Array.Empty<string>(), "A");
        Assert.Equal(0, exit);
        Assert.Equal("Seat released: A. B now holds the seat; it was audited earlier on this install.", stdout);
        Assert.Equal(SeatState.Seated, seats.Status().Rows.Single(r => r.Fingerprint == fps[1].Hash).State);
    }

    [Fact]
    public void Locked_paid_register_refuses()
    {
        var seats = Register(new FakeBundleAccessor
        {
            Tier = Tier.Full,
            Features = new BundleFeatures(false, true, true, Array.Empty<int>(), InstanceSeats: 1, InstanceSwapsAllowed: 0),
        });
        var fpA = Fp("A");
        Assert.True(seats.ClaimOnProbe(fpA, "A").Allowed);
        Assert.False(seats.ClaimOnProbe(Fp("B"), "B").Allowed);
        Assert.True(seats.IsLocked);

        var (exit, _, stderr) = Run(seats, Array.Empty<string>(), "A");
        Assert.Equal(3, exit);
        Assert.StartsWith("ERROR: --release-seat: ", stderr);
        Assert.Equal(SeatState.Seated, seats.Status().Rows.Single(r => r.Fingerprint == fpA.Hash).State);
    }

    [Fact]
    public void Configured_server_is_refused()
    {
        var seats = Register(OneSeat());
        var fpA = Fp("A");
        Assert.True(seats.ClaimOnProbe(fpA, "A").Allowed);
        var rows = seats.Status().Rows.Count;
        var head = seats.Status().ChainHead;

        var (exit, _, stderr) = Run(seats, new[] { "a" }, "A");
        Assert.Equal(3, exit);
        Assert.Equal("ERROR: --release-seat: A is on the Manage Servers page. Remove it there to free its seat.", stderr);
        Assert.Equal(rows, seats.Status().Rows.Count);
        Assert.Equal(head, seats.Status().ChainHead);   // the register is unchanged
    }

    [Fact]
    public void Nothing_held_says_so()
    {
        var seats = Register(OneSeat());
        var (exit, stdout, _) = Run(seats, Array.Empty<string>(), "X");
        Assert.Equal(0, exit);
        Assert.Equal("No seat was held under X.", stdout);
    }

    [Fact]
    public void Alias_of_a_listed_server_names_the_listed_name()
    {
        var seats = Register(OneSeat());
        var fpA = Fp("PROD01");
        Assert.True(seats.ClaimOnProbe(fpA, "PROD01").Allowed);
        Assert.True(seats.AdmitProbed(fpA, "prod01.corp").Admitted);

        var (exit, _, stderr) = Run(seats, new[] { "PROD01" }, "prod01.corp");
        Assert.Equal(3, exit);
        Assert.Contains("PROD01", stderr);
        Assert.Equal("ERROR: --release-seat: prod01.corp is the same instance as PROD01 on the Manage Servers page. Remove PROD01 there to free its seat.", stderr);
        Assert.Equal(SeatState.Seated, seats.Status().Rows.Single(r => r.Fingerprint == fpA.Hash).State);
    }

    /// <summary>
    /// Fix round 2, V-01 (INV-U5a-14: a refused release writes nothing). X reaches NODE1's seated instance through an
    /// older alias and also a held extra. The KeptBy refusal (exit 3) used to commit a release of that extra first. The
    /// store is read AFTER the exit from a NEW register: nothing changed, and the chain head did not move.
    /// </summary>
    [Fact]
    public void Kept_name_reaching_an_extra_releases_nothing()
    {
        var store = Store();
        var unlimited = At(store, new FakeBundleAccessor { Tier = Tier.Full });
        var fpA = Fp("NODE1");
        var fpB = Fp("NODE2");
        Assert.True(unlimited.ClaimOnProbe(fpA, "NODE1").Allowed);
        Assert.True(unlimited.ClaimOnProbe(fpA, "X").Allowed);
        Assert.True(unlimited.ClaimOnProbe(fpB, "X").Allowed);
        var free = At(store, OneSeat());
        var head = free.Status().ChainHead;

        var (exit, _, stderr) = Run(free, new[] { "NODE1" }, "X");
        Assert.Equal(3, exit);
        Assert.Equal("ERROR: --release-seat: X is the same instance as NODE1 on the Manage Servers page. Remove NODE1 there to free its seat.", stderr);

        var after = At(store, OneSeat());
        Assert.Equal(SeatState.Seated, State(after, fpA));
        Assert.Equal(SeatState.OverAllocated, State(after, fpB));
        Assert.Equal(head, after.Status().ChainHead);
    }

    /// <summary>
    /// Fix round 2, G1-03 (b) (INV-U5a-15): the CLI's entry reads the Manage Servers list itself, from a real
    /// ServerConnectionManager, so a listed name is refused through the overload CliAuditHost calls.
    /// </summary>
    [Fact]
    public void Cli_entry_refuses_a_listed_name()
    {
        var path = Path.Combine(NewFolder("listed"), "server-connections.json");
        var writer = Manager(path);
        Assert.True(writer.AddConnection(new ServerConnection { Id = "p1", ServerNames = "PROD01", UseWindowsAuthentication = true }).Succeeded);
        var mgr = Manager(path);
        var store = Store();
        var seats = At(store, OneSeat());
        var fp = Fp("PROD01");
        Assert.True(seats.ClaimOnProbe(fp, "PROD01").Allowed);

        var (exit, _, stderr) = RunCli(seats, mgr, false, false, "PROD01");
        Assert.Equal(3, exit);
        Assert.Equal("ERROR: --release-seat: PROD01 is on the Manage Servers page. Remove it there to free its seat.", stderr);
        Assert.Equal(SeatState.Seated, State(At(store, OneSeat()), fp));
    }

    /// <summary>
    /// Fix round 2, G1-02 (INV-U5a-14, INV-U5a-15): a Manage Servers list that exists and did not load (Unreadable or
    /// Empty: ServerConnectionManager.IsStoreDamaged) refuses and writes nothing; a missing file (a fresh install) is
    /// not damage and still reads as an empty list.
    /// </summary>
    [Fact]
    public void Unreadable_connections_file_refuses()
    {
        const string Refusal = "ERROR: --release-seat: PROD01 was not released. The Manage Servers list (server-connections.json) exists and could not be read. Make it readable or restore it, then run --release-seat again.";
        foreach (var (label, content) in new[] { ("unreadable", "{\"not\": json"), ("empty", "   \r\n  ") })
        {
            var path = Path.Combine(NewFolder(label), "server-connections.json");
            File.WriteAllText(path, content);
            var mgr = Manager(path);
            Assert.True(mgr.IsStoreDamaged, label);
            var store = Store();
            var seats = At(store, OneSeat());
            var fp = Fp("PROD01");
            Assert.True(seats.ClaimOnProbe(fp, "PROD01").Allowed);
            var head = seats.Status().ChainHead;

            var (exit, _, stderr) = RunCli(seats, mgr, false, false, "PROD01");
            Assert.Equal(3, exit);
            Assert.Equal(Refusal, stderr);
            var after = At(store, OneSeat());
            Assert.Equal(SeatState.Seated, State(after, fp));
            Assert.Equal(head, after.Status().ChainHead);
        }

        // (iii) Missing: no file at the path.
        var missing = Manager(Path.Combine(NewFolder("missing"), "server-connections.json"));
        Assert.False(missing.IsStoreDamaged);
        var freeSeats = At(Store(), OneSeat());
        Assert.True(freeSeats.ClaimOnProbe(Fp("PROD01"), "PROD01").Allowed);
        var (mExit, mOut, _) = RunCli(freeSeats, missing, false, false, "PROD01");
        Assert.Equal(0, mExit);
        Assert.Equal("Seat released: PROD01. The next instance you audit takes the seat.", mOut);
    }

    /// <summary>
    /// store refuses when the install folder holds a Full licence file and this account has no readable licence key.
    /// The premise (rule 4, C-03) is measured FIRST with a real LicenseService: Initialize with key-file pickup off, as
    /// --audit calls it, leaves LastFullFailure = NoSavedLicense and publishes the folder's *.aesgcm as LastBundleScan.
    /// Control: the same with no *.aesgcm in the folder moves the seat (a free install with no Full licence file).
    /// </summary>
    [Fact]
    public void Free_process_refuses_a_paid_store()
    {
        var withFile = Licence(withAesgcm: true);
        Assert.Equal(FullUnlockFailureReason.NoSavedLicense, withFile.LastFullFailure?.Reason);
        Assert.Single(withFile.LastBundleScan);   // the one x.aesgcm, published NotTried
        Assert.True(ReleaseSeatCommand.FullLicenceUnreadable(withFile));

        var store = Store();
        var paid = At(store, new FakeBundleAccessor
        {
            Tier = Tier.Full,
            Features = new BundleFeatures(false, true, true, Array.Empty<int>(), InstanceSeats: 1, InstanceSwapsAllowed: 1),
        });
        var fpA = Fp("A");
        var fpB = Fp("B");
        Assert.True(paid.ClaimOnProbe(fpA, "A").Allowed);
        Assert.False(paid.ClaimOnProbe(fpB, "B").Allowed);
        Assert.True(paid.IsLocked);
        var head = paid.Status().ChainHead;
        var free = At(store, OneSeat());
        var noFile = Manager(Path.Combine(NewFolder("nolist"), "server-connections.json"));

        var (exit, _, stderr) = RunCli(free, noFile, ReleaseSeatCommand.FullLicenceUnreadable(withFile), true, "A");
        Assert.Equal(3, exit);
        Assert.Equal("ERROR: --release-seat: A was not released. This install holds a Full Audit licence file, and this Windows account has no readable licence key. Run --release-seat under the Windows account that activated the licence, or activate the licence on this account first.", stderr);
        var paidView = At(store, new FakeBundleAccessor
        {
            Tier = Tier.Full,
            Features = new BundleFeatures(false, true, true, Array.Empty<int>(), InstanceSeats: 1, InstanceSwapsAllowed: 1),
        });
        Assert.Equal(SeatState.Seated, State(paidView, fpA));
        Assert.Equal(SeatState.OverAllocated, State(paidView, fpB));
        Assert.True(paidView.IsLocked);
        Assert.Equal(head, paidView.Status().ChainHead);

        // Control (i), row 7 (A7, builder's ruling): no Full licence file in the install folder, so a free process has
        // nothing to release (the free edition holds no seats): exit 0, it says so, and the store is unchanged.
        var withoutFile = Licence(withAesgcm: false);
        Assert.False(ReleaseSeatCommand.FullLicenceUnreadable(withoutFile));
        var freeStore = At(Store(), OneSeat());
        Assert.True(freeStore.ClaimOnProbe(Fp("C"), "C").Allowed);
        var freeHead = freeStore.Status().ChainHead;
        var (cExit, cOut, _) = RunCli(freeStore, noFile, ReleaseSeatCommand.FullLicenceUnreadable(withoutFile), true, "C");
        Assert.Equal(0, cExit);
        Assert.Equal("--release-seat: nothing was released. The free edition holds no instance seats, so C needs none.", cOut);
        Assert.Equal(freeHead, freeStore.Status().ChainHead);
    }

    /// <summary>
    /// A real LicenseService as KeyFilePickupTests.MakeService builds one: a temp user-settings.json with no saved
    /// licence and InstallDirOverrideForTests on a temp folder that holds one x.aesgcm file (or none), initialised as
    /// --audit initialises it (key-file pickup off).
    /// </summary>
    private LicenseService Licence(bool withAesgcm)
    {
        var root = NewFolder("licence");
        var install = Path.Combine(root, "install");
        Directory.CreateDirectory(install);
        if (withAesgcm) File.WriteAllBytes(Path.Combine(install, "x.aesgcm"), new byte[] { 1, 2, 3 });
        var svc = new LicenseService(NullLogger<LicenseService>.Instance,
            new UserSettingsService(Path.Combine(root, "user-settings.json")), new BundleAccessor(),
            audit: null, configuration: null)
        { CommunityBuildForTests = false /* the Full-build licence rules on both test axes; the Community build: CommunityIgnoresFullLicenceTests */, SigningKeysForTests = BundleFixtureFactory.TestSigningKeys,
            InstallDirOverrideForTests = install,
        };
        svc.Initialize(null, KeyFilePickupMode.Disabled);
        return svc;
    }
}
