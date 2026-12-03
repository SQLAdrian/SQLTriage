/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT (lane antigravity-waves-1-7-land, fix round A3-5, row A3-5-L1): <b>a file is written by a REPLACE only
/// when every reader of it handles a missing name.</b> <c>File.Replace</c> is two renames, and between them the
/// target name does not exist. <see cref="AtomicFileMover.ReplaceOverTarget"/> and
/// <see cref="AtomicFileMover.ReplaceOverTargetOnce"/> are the product's two replace forms. The host lease was
/// written through the second until this round; a window then read "no lease" from a live host and ran its engines
/// beside it. The lease is written by a rename now (AtomicFileMover.MoveOverTargetOnce).
///
/// <para><b>THE ENUMERATOR IS STRUCTURAL.</b> The IL walk of <see cref="TransientHandleReplaceMoveCensusTests"/>
/// (<c>FindCallers</c>: every call instruction of the compiled product, a state machine folded to the method a
/// person wrote), pointed at calls of the two replace forms and followed THROUGH any product method that only
/// passes the call on (a row marked pass-through: today ConfigFileHelper.ReplaceOverTarget, which has no product
/// caller). Every END caller has a row in <see cref="Rows"/> that says how its readers handle a missing name. A
/// caller with no row is red; a row with no caller is stale and red; HostEngineLeaseWriter.Write is asserted absent
/// by name; DurableFileReplace.Write must be found, or the walk sees nothing.</para>
///
/// <para><b>WHAT IT CANNOT SEE.</b> It finds WHO replaces, not whether the row's sentence about the readers is
/// true: that is read by a person, and each row names the reader so it can be. A call made inside a lambda is
/// keyed by the lambda's compiler name, so it has no row and is red (fail-safe). A direct <c>File.Replace</c>
/// outside the shared movers is red in TransientHandleReplaceMoveCensusTests, not here.</para>
/// </summary>
[PinsNoProductNumber("pins no number: asserts that the set of end callers of AtomicFileMover's two replace forms equals a named "
    + "set of rows, that one named caller is absent and one named caller is present. Sets, presences and emptinesses only; "
    + "nothing counted, nothing frozen, nothing for a build configuration to invalidate.")]
public sealed class ReplaceLeavesNameAbsentCensusTests
{
    private readonly ITestOutputHelper _out;

    public ReplaceLeavesNameAbsentCensusTests(ITestOutputHelper output) => _out = output;

    private const string Mover = "SQLTriage.Data.AtomicFileMover";
    private const string LeaseWriter = "SQLTriage.Data.Services.HostEngineLeaseWriter.Write";
    private const string LedgerWriter = "SQLTriage.Data.DurableFileReplace.Write";

    /// <summary>One caller of a replace form. <paramref name="ReadersOnAMissingName"/>: how every reader of the file
    /// it writes handles a missing name, naming the reader. <paramref name="PassThrough"/>: the method only passes
    /// the call on, so ITS callers are walked and each needs its own row.</summary>
    internal sealed record Row(string ReadersOnAMissingName, bool PassThrough = false);

    /// <summary>
    /// Every end caller of AtomicFileMover.ReplaceOverTarget and ReplaceOverTargetOnce, keyed
    /// <c>TypeFullName.MethodName</c>. NEVER add SQLTriage.Data.Services.HostEngineLeaseWriter.Write: the lease's
    /// reader takes a missing name as "no host" (<see cref="The_host_lease_writer_is_not_a_ReplaceOverTarget_caller"/>).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, Row> Rows = new Dictionary<string, Row>(StringComparer.Ordinal)
    {
        [LedgerWriter] = new(
            "the ledger reader reads .bak and .tmp when the name is missing: PersistedRemediationCreditLedger.LoadMissingLedger "
            + "(Data/Services/Remediation/PersistedRemediationCreditLedger.cs:354), reached from Load when the outcome is Missing (:311-313)"),
        ["SQLTriage.Data.Services.AlertEvaluationService.WriteStoreLocked"] = new(
            "readers keep their previous set on a missing name: AlertEvaluationService.TryReadPersistedFailures answers 'not read' "
            + "and ReplaceEvalFailuresFromStore then clears nothing (the standing-by tick, the resume and the start); "
            + "guard EvalFailureStorePersistTests.AStandingByWindow_keepsTheServicesFailures_whenTheStoreNameIsMissing"),
        ["SQLTriage.Data.ConfigFileHelper.ReplaceOverTarget"] = new(
            "pass-through, no product caller (ConfigFileHelperTransientHandleTests calls it); a new caller is walked and needs its own row",
            PassThrough: true),
    };

    /// <summary>The end callers, from the IL: callers of the two replace forms, and of every pass-through row's
    /// method, to a fixpoint.</summary>
    private static SortedSet<string> EndCallers(Assembly product)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal) { Mover + ".ReplaceOverTarget", Mover + ".ReplaceOverTargetOnce" };
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var grew = true;
        while (grew)
        {
            grew = false;
            var callers = TransientHandleReplaceMoveCensusTests.FindCallers(product, (callee, _) =>
            {
                var name = (callee.DeclaringType?.FullName ?? "?") + "." + callee.Name;
                return targets.Contains(name) ? name : null;
            });
            foreach (var caller in callers.Keys)
            {
                found.Add(caller);
                if (Rows.TryGetValue(caller, out var row) && row.PassThrough && targets.Add(caller)) grew = true;
            }
        }
        return found;
    }

    private SortedSet<string> ReadEndCallers()
    {
        var found = EndCallers(typeof(ConfigFileHelper).Assembly);
        foreach (var caller in found) _out.WriteLine("REPLACE CALLER " + caller);

        // Liveness: the walk must see a caller it is known to have, or an empty result would mean nothing.
        Assert.True(found.Contains(LedgerWriter),
            "liveness: the walk does not find " + LedgerWriter + " calling AtomicFileMover.ReplaceOverTarget, so it sees no caller "
            + "at all. CHECK the callee names in EndCallers against Data/AtomicFileMover.cs and the walk in "
            + "TransientHandleReplaceMoveCensusTests.FindCallers. Found: " + string.Join(", ", found));
        return found;
    }

    [Fact]
    public void Every_end_caller_of_a_replace_has_a_row_saying_how_its_readers_handle_a_missing_name()
    {
        var found = ReadEndCallers();

        var problems = new List<string>();
        problems.AddRange(found.Where(c => !Rows.ContainsKey(c))
            .Select(c => $"NO ROW: {c} calls AtomicFileMover.ReplaceOverTarget or ReplaceOverTargetOnce. A replace leaves the target "
                       + "name ABSENT between its two renames. Read every reader of the file it writes: if each handles a missing name "
                       + "(reads a .bak, or keeps what it had), add a row here that names the reader; if one takes a missing name as an "
                       + "answer, write with AtomicFileMover.MoveOverTarget or MoveOverTargetOnce (one rename) instead."));
        problems.AddRange(Rows.Keys.Where(k => !found.Contains(k)).OrderBy(k => k, StringComparer.Ordinal)
            .Select(k => $"STALE ROW {k}: the walk no longer finds it calling a replace form (renamed, moved, or changed to a rename). Remove the row."));
        problems.AddRange(Rows.Where(kv => kv.Value.ReadersOnAMissingName.Trim().Length < 40).OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"ROW {kv.Key}: say how its readers handle a missing name, and name the reader"));

        Assert.True(problems.Count == 0, "Replace-leaves-the-name-absent census (A3-5-L1):\n" + string.Join("\n", problems));
    }

    /// <summary>The lease writer is NOT a caller of a replace form, and is never given a row. RED at 19923032 by
    /// assertion: there HostEngineLeaseWriter.Write called AtomicFileMover.ReplaceOverTargetOnce. Mutant
    /// a35__lease-write-back-to-replace.</summary>
    [Fact]
    public void The_host_lease_writer_is_not_a_ReplaceOverTarget_caller()
    {
        var found = ReadEndCallers();

        // The name this fact tests must be the name of a real method, or a rename would blind it.
        var write = typeof(HostEngineLeaseWriter).GetMethod("Write", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.True(write != null,
            "liveness: HostEngineLeaseWriter declares no Write method, so this fact no longer names the lease's writer. Name it in LeaseWriter.");

        Assert.True(!found.Contains(LeaseWriter),
            "A3-5-L1, invariant (L): " + LeaseWriter + " calls AtomicFileMover.ReplaceOverTarget or ReplaceOverTargetOnce. A replace "
            + "leaves the lease name ABSENT between its two renames, and a window that reads the lease then takes 'no lease' for "
            + "'no host' and runs its engines beside the service. Write the lease with AtomicFileMover.MoveOverTargetOnce (one rename).");
        Assert.True(!Rows.ContainsKey(LeaseWriter),
            "A3-5-L1: " + LeaseWriter + " has a row in Rows. The lease's reader does NOT handle a missing name; the lease writer is never allowed here.");
    }
}
