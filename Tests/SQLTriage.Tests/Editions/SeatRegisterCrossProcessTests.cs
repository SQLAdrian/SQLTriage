/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Editions;

/// <summary>
/// INV-U5a-13 (AC-02, FC-01): the service, the desktop and each --audit share one seat-register.db, so every seat
/// DECISION runs in one BEGIN IMMEDIATE transaction that re-reads the store's version, and every read checks the
/// version first. Two SeatRegister instances over ONE file and ONE key stand in for two processes: decisions open a
/// Cache=Private connection, which takes the same file lock two processes contend on (F2; residual R7-4: no test runs
/// two OS processes). Real SQLCipher store, real HMAC chain.
/// </summary>
public sealed class SeatRegisterCrossProcessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u5a-seat-xproc-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;
    private int _seq;

    public SeatRegisterCrossProcessTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    // A7 (lane bundle-community-public-download): the free edition is unlimited, so the one-seat rows below run on a paid
    // one-seat licence (Full(1)); a paid over-seat instance is admitted and OverAllocated, never refused (INV-U5a-10).
    private static FakeBundleAccessor Free() => new() { Tier = Tier.Free };

    private static FakeBundleAccessor Full(int? seats) => new()
    {
        Tier = Tier.Full,
        Features = new BundleFeatures(false, true, true, Array.Empty<int>(), InstanceSeats: seats),
    };

    private string Store() => "seats-" + Guid.NewGuid().ToString("N");

    private SeatRegister At(string store, FakeBundleAccessor bundle, int decisionBusySeconds = 5) =>
        new(bundle, NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, store + ".db"), keyPath: Path.Combine(_dir, store + ".key"),
            decisionBusySeconds: decisionBusySeconds);

    private InstanceFingerprint Fp(string machine) => new()
    {
        MachineName = machine,
        ServerName = machine,
        MasterCreateDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(++_seq),
    };

    [Fact]
    public void Release_in_one_register_is_seen_by_the_others_next_decision()
    {
        var store = Store();
        var r1 = At(store, Full(1));
        var fpA = Fp("A");
        Assert.True(r1.AdmitProbed(fpA, "A").Admitted);
        var r2 = At(store, Full(1));   // its cache holds A seated
        Assert.True(r1.ReleaseInstance("A").Allowed);

        var fpB = Fp("B");
        var b = r2.AdmitProbed(fpB, "B");
        Assert.True(b.Admitted, $"R2 refused {b.Refusal}: it decided from a stale cache");
        var rows = At(store, Full(1)).Status().Rows;
        Assert.Equal(SeatState.Seated, rows.Single(r => r.Fingerprint == fpB.Hash).State);
        Assert.Equal(SeatState.Released, rows.Single(r => r.Fingerprint == fpA.Hash).State);
    }

    [Fact]
    public void Stale_register_cannot_take_a_held_seat()
    {
        var store = Store();
        var r3 = At(store, Full(1));
        var r4 = At(store, Full(1));
        var fpA = Fp("A");
        Assert.True(r4.AdmitProbed(fpA, "A").Admitted);

        var fpB = Fp("B");
        var b = r3.AdmitProbed(fpB, "B");
        Assert.True(b.Admitted);   // INV-U5a-10: paid is never refused
        var rows = At(store, Full(1)).Status().Rows;
        Assert.Equal(SeatState.Seated, rows.Single(r => r.Fingerprint == fpA.Hash).State);
        Assert.Equal(SeatState.OverAllocated, rows.Single(r => r.Fingerprint == fpB.Hash).State);   // the stale cache did not take A's seat
    }

    /// <summary>
    /// Deterministic interleaving (AC-07): R1's hook, inside R1's decision, starts R2's decision on another thread and
    /// waits up to 2 s for R2's own hook. Under the design R2 cannot pass BEGIN IMMEDIATE while R1 holds it, so its hook
    /// never fires in that window, R1 commits first, and R2 then re-reads the store and is refused. This test is the
    /// behaviour pin of `BeginTransaction(deferred: false)` (SeatRegisterLockCensusTests pins presence only).
    /// </summary>
    [Fact]
    public void Two_registers_admit_concurrently_and_take_the_last_seat_once()
    {
        var store = Store();
        var r1 = At(store, Full(1));
        var r2 = At(store, Full(1), decisionBusySeconds: 10);
        var fpX = Fp("X");
        var fpY = Fp("Y");

        using var r2HookFired = new ManualResetEventSlim(false);
        r2.DecisionHookForTests = () => r2HookFired.Set();
        Task<SeatAdmissionResult>? r2Call = null;
        var first = true;
        r1.DecisionHookForTests = () =>
        {
            if (!first) return;
            first = false;
            r2Call = Task.Run(() => r2.AdmitProbed(fpY, "Y"));
            r2HookFired.Wait(TimeSpan.FromSeconds(2));
        };

        Assert.True(r1.AdmitProbed(fpX, "X").Admitted);
        Assert.NotNull(r2Call);
        var y = r2Call!.GetAwaiter().GetResult();   // throws if R2's decision threw
        Assert.True(y.Admitted);   // INV-U5a-10: paid is never refused

        var rows = At(store, Full(1)).Status().Rows;
        Assert.Single(rows, r => r.State == SeatState.Seated);
        Assert.Equal(fpX.Hash, rows.Single(r => r.State == SeatState.Seated).Fingerprint);
        Assert.Equal(SeatState.OverAllocated, rows.Single(r => r.Fingerprint == fpY.Hash).State);
    }

    [Fact]
    public void Read_path_sees_another_registers_release()
    {
        var store = Store();
        var r1 = At(store, Full(1));
        Assert.True(r1.AdmitProbed(Fp("A"), "A").Admitted);
        var r2 = At(store, Full(1));
        Assert.True(r2.IsSeated("A"));

        Assert.True(r1.ReleaseInstance("A").Allowed);
        Assert.Equal(0, r2.Status().SeatsUsed);
        Assert.False(r2.IsSeated("A"));

        Assert.True(r1.AdmitProbed(Fp("B"), "B").Admitted);
        Assert.True(r2.IsSeated("B"));
    }

    [Fact]
    public void Busy_register_runs_every_edition()
    {
        foreach (var paid in new[] { false, true })
        {
            var store = Store();
            var seats = At(store, paid ? Full(1) : Free(), decisionBusySeconds: 1);
            var fpA = Fp("A");
            using (var holder = SqliteCipherHelper.OpenEncrypted($"Data Source={Path.Combine(_dir, store + ".db")};Mode=ReadWriteCreate;Cache=Private"))
            using (var held = holder.BeginTransaction(deferred: false))   // another process's decision, held
            {
                var sw = Stopwatch.StartNew();
                var reason = SeatRunGate.DecideGuarded(seats, new InstanceFingerprintProbe.FingerprintProbeResult(fpA, null), "A", null);
                sw.Stop();
                _out.WriteLine($"paid={paid}: {sw.ElapsedMilliseconds} ms, reason={reason ?? "(null)"}");
                // INV-U5a-10: a busy register lets the run go ahead, paid as before and free since A7 (the free edition is
                // unlimited, so its fail-closed register-fault refusal is deleted).
                Assert.Null(reason);
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"the wait was not bounded: {sw.ElapsedMilliseconds} ms");
                held.Rollback();
            }
            Assert.DoesNotContain(At(store, Free()).Status().Rows, r => r.Fingerprint == fpA.Hash);
        }
    }

    [Fact]
    public void Name_remapped_in_one_register_is_seen_by_the_others_decision()
    {
        var store = Store();
        var r1 = At(store, Full(1));
        var fpA = Fp("NODE1");
        var fpB = Fp("NODE2");
        r1.ClaimOnProbe(fpA, "AGL");
        var r2 = At(store, Full(1));
        r2.ClaimOnProbe(fpB, "AGL");
        r1.ClaimOnProbe(fpA, "AGL");
        Assert.True(At(store, Full(1)).IsSeated("AGL"));
    }

    [Fact]
    public void Seat_move_in_one_register_is_seen_by_the_others_reads()
    {
        var store = Store();
        var r1 = At(store, Full(1));
        var fpOld = Fp("SRV-OLD");
        var fpNew = Fp("SRV-NEW");
        Assert.True(r1.AdmitProbed(fpOld, "SRV").Admitted);
        var r2 = At(store, Full(1));
        Assert.True(r2.ReleaseInstance("SRV").Allowed);
        Assert.True(r2.AdmitProbed(fpNew, "SRV").Admitted);
        Assert.True(r1.IsSeated("SRV"));
    }

    /// <summary>R7-7: the read path's cost, printed and asserted by nothing (the orchestrator decides in the close).</summary>
    [Fact]
    public void IsSeated_cost_on_an_unchanged_store_is_printed()
    {
        var seats = At(Store(), Full(1));
        Assert.True(seats.AdmitProbed(Fp("A"), "A").Admitted);
        Assert.True(seats.IsSeated("A"));   // warm
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++) seats.IsSeated("A");
        sw.Stop();
        _out.WriteLine($"R7-7: mean of 1,000 IsSeated calls on an unchanged store = {sw.Elapsed.TotalMilliseconds / 1000.0:F4} ms");
    }
}
