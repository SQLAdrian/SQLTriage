/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Microsoft.Data.Sqlite;
using SQLTriage.Data;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Editions;

/// <summary>
/// V3-11, AC-02, INV-U5a-13, STRUCTURAL (IL over the built product assembly, both profiles; ProductIl): every seat
/// DECISION runs in one locked store transaction. SeatRegister.InDecision loads _lock, enters the monitor and begins
/// the transaction; AdmitProbed, ClaimOnProbe, Release and ReleaseInstance each call InDecision; no other SeatRegister
/// member begins a transaction; AppendEvent opens no connection and begins no transaction; RefreshIfStale asks
/// Monitor.IsEntered. ⚠ IL is configuration-specific: this census pins PRESENCE, never a count or an argument value.
/// The `deferred: false` argument (BEGIN IMMEDIATE) is pinned by behaviour, by
/// SeatRegisterCrossProcessTests.Two_registers_admit_concurrently_and_take_the_last_seat_once.
/// </summary>
// loads _lock, enters the monitor and begins the transaction; each public decision calls InDecision; no other
// SeatRegister member begins a transaction; AppendEvent opens no connection; RefreshIfStale asks
// Monitor.IsEntered. Every assertion is a presence or an emptiness. Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts that named fields and calls are PRESENT in named SeatRegister members and that "
    + "the list of other members beginning a transaction is empty. Nothing frozen, nothing to invalidate.")]
public sealed class SeatRegisterLockCensusTests
{
    private static MethodInfo Single(string name) =>
        typeof(SeatRegister).GetMethods(ProductIl.All).Single(m => m.Name == name);

    [Fact]
    public void Every_decision_runs_in_one_locked_store_transaction()
    {
        var inDecision = Single("InDecision");
        var lockField = typeof(SeatRegister).GetField("_lock", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(lockField);   // renamed? re-point the census, never drop it

        var calls = ProductIl.Callees(inDecision);
        Assert.Contains(ProductIl.Fields(inDecision), f => f.Field == lockField && (f.Op == OpCodes.Ldfld || f.Op == OpCodes.Ldflda));
        Assert.Contains(calls, c => c.DeclaringType == typeof(Monitor) && c.Name == nameof(Monitor.Enter));
        Assert.Contains(calls, c => c.DeclaringType == typeof(SqliteConnection) && c.Name == nameof(SqliteConnection.BeginTransaction));

        // Each public decision goes through InDecision (a generic method: matched by declaring type and name).
        foreach (var name in new[] { nameof(SeatRegister.AdmitProbed), nameof(SeatRegister.ClaimOnProbe), nameof(SeatRegister.Release), nameof(SeatRegister.ReleaseInstance) })
            Assert.True(ProductIl.Callees(Single(name)).Any(c => ProductIl.Is(c, typeof(SeatRegister), "InDecision")),
                $"SeatRegister.{name} does not call InDecision: its decision is not in the locked store transaction");

        // No other SeatRegister member begins a transaction (lambdas and state machines map to their owner).
        var others = ProductIl.AllCalls()
            .Where(p => ProductIl.OwnerOf(p.Caller).Type == typeof(SeatRegister)
                        && p.Callee.DeclaringType == typeof(SqliteConnection) && p.Callee.Name == nameof(SqliteConnection.BeginTransaction)
                        && ProductIl.OwnerOf(p.Caller).Name != "InDecision")
            .Select(p => ProductIl.OwnerOf(p.Caller).Key)
            .Distinct()
            .ToList();
        Assert.Empty(others);

        // AppendEvent writes on the decision's own connection and transaction.
        var append = ProductIl.Callees(Single("AppendEvent"));
        Assert.DoesNotContain(append, c => ProductIl.Is(c, typeof(SqliteCipherHelper), nameof(SqliteCipherHelper.OpenEncrypted)));
        Assert.DoesNotContain(append, c => c.DeclaringType == typeof(SqliteConnection) && c.Name == nameof(SqliteConnection.BeginTransaction));

        // The read path never reloads inside a decision this thread already holds.
        Assert.Contains(ProductIl.Callees(Single("RefreshIfStale")), c => c.DeclaringType == typeof(Monitor) && c.Name == nameof(Monitor.IsEntered));
    }
}
