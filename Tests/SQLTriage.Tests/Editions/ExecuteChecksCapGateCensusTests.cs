/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using SQLTriage.Data.Services.Licensing.Crypto;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Editions;

/// <summary>
/// INV-U5a-5, STRUCTURAL (IL over the built product assembly, both profiles; ProductIl): every audit
/// run method calls SeatRunGate.AdmitAsync; the gate makes the one fingerprint probe (InstanceFingerprintProbe.ProbeAsync)
/// and decides through DecideGuarded, Decide and ISeatRegister.AdmitProbed, by the probed fingerprint and never by the
/// name (INV-U5a-9, fix round 1); and every caller of ExecuteChecksAsync reads NotRunReason (or is on Residual with
/// its reason). ⚠ The three run methods (every CheckExecutionService.ExecuteChecksAsync overload, the
/// count read not pinned; DiagnosticScriptRunner.ExecuteScriptAsync; SqlAssessmentService.
/// RunServerAssessmentAsync) are a HAND LIST; the structural sweep over every method body is the guard
/// against a fourth path that probes or admits outside them. Pins zero offenders and a floor of 4
/// gated methods, never an exact count (IL is configuration-specific). The communityOnly literal is
/// pinned by the behaviour pair below, not by IL.
/// </summary>
public sealed class ExecuteChecksCapGateCensusTests : IDisposable
{
    private static readonly MethodInfo AdmitAsync = typeof(SeatRunGate).GetMethod(nameof(SeatRunGate.AdmitAsync))!;
    private static readonly MethodInfo DecideGuarded = typeof(SeatRunGate).GetMethod(nameof(SeatRunGate.DecideGuarded), ProductIl.All)!;
    private static readonly MethodInfo Decide = typeof(SeatRunGate).GetMethod(nameof(SeatRunGate.Decide), ProductIl.All)!;

    private static IReadOnlyList<MethodInfo> RunMethods() =>
        typeof(CheckExecutionService).GetMethods(ProductIl.All).Where(m => m.Name == nameof(CheckExecutionService.ExecuteChecksAsync))
            .Concat(typeof(DiagnosticScriptRunner).GetMethods(ProductIl.All).Where(m => m.Name == nameof(DiagnosticScriptRunner.ExecuteScriptAsync)))
            .Concat(typeof(SqlAssessmentService).GetMethods(ProductIl.All).Where(m => m.Name == nameof(SqlAssessmentService.RunServerAssessmentAsync)))
            .ToList();

    private static bool CallsWithStateMachine(MethodBase m, Func<MethodBase, bool> want) =>
        ProductIl.WithStateMachine(m).SelectMany(ProductIl.Callees).Any(want);

    /// <summary>Callers of ExecuteChecksAsync that pass the summary through without showing it; each with its reason.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Residual = new Dictionary<string, string>
    {
        ["SQLTriage.Data.CheckExecutionService.ExecuteChecksAllInstancesAsync"] =
            "returns every summary to its caller unchanged; NotRunReason travels in the summary",
        ["SQLTriage.Data.Services.QuickCheckRunner.RunAsync"] =
            "returns the summary inside QuickCheckResult.Summary; its callers (Governance, Onboarding) read NotRunReason",
    };

    [Fact]
    public void Every_run_method_calls_the_gate()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "the liveness floor of 4 gated run methods (2026-09-30, Release)");
        var runs = RunMethods();
        var ungated = runs.Where(m => !CallsWithStateMachine(m, c => c == AdmitAsync))
                          .Select(m => $"{m.DeclaringType!.FullName}.{m.Name}({string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name))})")
                          .ToList();
        Assert.Empty(ungated);
        Assert.True(runs.Count >= 4, $"liveness floor: expected at least 4 gated run methods, found {runs.Count}");
    }

    /// <summary>
    /// Pins which members AdmitAsync and Decide call, never their order. The order is pinned by SeatRunGateTests.Probe_failure_with_the_seat_held_is_never_the_cap_sentence and
    /// SeatRunGateLiveSmokeTests.Alias_of_the_seated_instance_is_admitted_live.
    /// </summary>
    [Fact]
    public void The_gate_probes_and_admits_by_fingerprint_only()
    {
        Assert.NotNull(DecideGuarded);
        Assert.NotNull(Decide);
        var gate = ProductIl.WithStateMachine(AdmitAsync).SelectMany(ProductIl.Callees).ToList();
        var guarded = ProductIl.Callees(DecideGuarded);
        var decide = ProductIl.Callees(Decide);
        Assert.Contains(gate, c => ProductIl.Is(c, typeof(InstanceFingerprintProbe), nameof(InstanceFingerprintProbe.ProbeAsync)));
        Assert.Contains(gate, c => c == DecideGuarded);
        Assert.Contains(guarded, c => c == Decide);

        // exception's message (FirstLine(ex.Message) was the defect). Since lane bundle-community-public-download A7 the
        // gate composes no register-fault sentence at all (a fault lets every edition's run go ahead), and it reads no
        // edition: ISeatRegister.IsCommunityCapped is deleted (FreeEditionUnlimitedTests.The_cap_members_are_absent).
        foreach (var (label, callees) in new[] { ("AdmitAsync", (System.Collections.Generic.IReadOnlyList<MethodBase>)gate), ("DecideGuarded", guarded) })
            Assert.False(callees.Any(c => c.Name == "get_Message" && typeof(Exception).IsAssignableFrom(c.DeclaringType)),
                $"SeatRunGate.{label} reads Exception.Message: that text reaches the API's notRunReason");
        Assert.Contains(decide, c => ProductIl.Is(c, typeof(ISeatRegister), nameof(ISeatRegister.AdmitProbed)));

        // INV-U5a-9: no name-keyed input; F4: the paid claim is inside AdmitProbed.
        var banned = new[] { nameof(ISeatRegister.ClaimOnProbe), nameof(ISeatRegister.MayCollect), nameof(ISeatRegister.IsSeated), nameof(ISeatRegister.Filter) };
        foreach (var (label, callees) in new[] { ("AdmitAsync", (System.Collections.Generic.IReadOnlyList<MethodBase>)gate), ("DecideGuarded", guarded), ("Decide", decide) })
            foreach (var name in banned)
                Assert.False(callees.Any(c => ProductIl.Is(c, typeof(ISeatRegister), name)), $"SeatRunGate.{label} calls ISeatRegister.{name}");
    }

    /// <summary>The licence request panel's probe (lane bundle-licence-seats, M3 stage 3a); see Nothing_else_probes_or_admits.</summary>
    internal const string LicenceRequestProbeOwner = "SQLTriage.Components.Shared.LicenceRequestPanel.OnIdentifyClicked";

    [Fact]
    public void Nothing_else_probes_or_admits()
    {
        var runs = RunMethods().Cast<MethodBase>().ToHashSet();
        var offenders = new List<string>();
        bool requestProbeSeen = false;
        foreach (var (caller, callee) in ProductIl.AllCalls())
        {
            bool probe = ProductIl.Is(callee, typeof(InstanceFingerprintProbe), nameof(InstanceFingerprintProbe.ProbeAsync));
            bool admit = callee == AdmitAsync || callee == DecideGuarded || callee == Decide;
            bool decide = ProductIl.Is(callee, typeof(ISeatRegister), nameof(ISeatRegister.AdmitProbed));
            if (!probe && !admit && !decide) continue;
            var owner = ProductIl.OwnerOf(caller);
            // AC-13: the register's run decision has ONE product caller, SeatRunGate.Decide.
            if (decide) { if (owner.Type == typeof(SeatRunGate) && owner.Name == nameof(SeatRunGate.Decide)) continue; }
            else if (owner.Type == typeof(SeatRunGate)) continue;
            else if (callee == AdmitAsync && owner.Kickoff is not null && runs.Contains(owner.Kickoff)) continue;
            // Lane bundle-licence-seats M3 stage 3a: the ONE named exception. The licence request panel reads fingerprints to
            // LIST them in a request file the operator downloads; it never claims, admits or decides (no AdmitProbed, no
            // ClaimOnProbe), so the seat decision still has exactly one prober. Keyed by the exact owner name, so a second
            // handler or component that probes is still an offender, and so is the panel calling the gate or the register.
            else if (probe && owner.Key == LicenceRequestProbeOwner) { requestProbeSeen = true; continue; }
            offenders.Add($"{owner.Key} calls {callee.DeclaringType!.Name}.{callee.Name}");
        }
        Assert.Empty(offenders);
        // The exception may not go stale: if the panel stops probing, remove LicenceRequestProbeOwner. The panel is not
        // compiled into the Community build (buildprofile.targets Content-Removes it: that build ignores every Full
        // licence, lane bundle-community-public-download A3), so there the rule is the converse: the probe is ABSENT.
        if (ProductIl.Product.GetType("SQLTriage.Components.Shared.LicenceRequestPanel") is null)
            Assert.False(requestProbeSeen, LicenceRequestProbeOwner + " probes although its type is not in this build");
        else
            Assert.True(requestProbeSeen, "liveness: " + LicenceRequestProbeOwner + " no longer probes; remove the exception");
    }

    [Fact]
    public void Every_caller_of_ExecuteChecksAsync_reads_NotRunReason()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "the liveness floor of 3 callers of ExecuteChecksAsync (2026-09-30, Release)");
        var getter = typeof(CheckExecutionSummary).GetProperty(nameof(CheckExecutionSummary.NotRunReason))!.GetMethod!;
        var byOwner = new Dictionary<string, (bool Calls, bool Reads)>();
        foreach (var t in ProductIl.Types(ProductIl.Product))
            foreach (var m in ProductIl.Methods(t))
            {
                var callees = ProductIl.Callees(m);
                bool calls = callees.Any(c => c.DeclaringType == typeof(CheckExecutionService) && c.Name == nameof(CheckExecutionService.ExecuteChecksAsync));
                bool reads = callees.Any(c => c == getter);
                if (!calls && !reads) continue;
                var key = ProductIl.OwnerOf(m).Key;
                byOwner.TryGetValue(key, out var v);
                byOwner[key] = (v.Calls || calls, v.Reads || reads);
            }

        var callers = byOwner.Where(kv => kv.Value.Calls).Select(kv => kv.Key).ToList();
        var offenders = byOwner.Where(kv => kv.Value.Calls && !kv.Value.Reads && !Residual.ContainsKey(kv.Key))
                               .Select(kv => kv.Key).ToList();
        Assert.Empty(offenders);
        Assert.True(callers.Count >= 3, $"liveness floor: expected at least 3 callers of ExecuteChecksAsync, found {callers.Count}");
        // A Residual entry that no longer calls ExecuteChecksAsync is stale; say so.
        Assert.Empty(Residual.Keys.Where(k => !callers.Contains(k)));
    }

    // ── Behaviour pair: the communityOnly literal (A7: no edition is refused) ───────────────────

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u5a-cap-census-" + Guid.NewGuid().ToString("N"));

    private readonly ITestOutputHelper _out;

    public ExecuteChecksCapGateCensusTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private SeatRegister RegisterWithASeated(FakeBundleAccessor bundle)
    {
        var name = Guid.NewGuid().ToString("N");
        var reg = new SeatRegister(bundle, NullLogger<SeatRegister>.Instance,
            dbPath: Path.Combine(_dir, name + ".db"), keyPath: Path.Combine(_dir, name + ".key"));
        var fp = new InstanceFingerprint { MachineName = "SEATED", ServerName = "SEATED", MasterCreateDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        Assert.True(reg.ClaimOnProbe(fp, "SEATED").Allowed);
        return reg;
    }

    private static FakeBundleAccessor Paid() => new()
    {
        Tier = Tier.Full,
        Features = new BundleFeatures(false, true, true, Array.Empty<int>(), InstanceSeats: 1),
    };

    private static FakeBundleAccessor Free() => new() { Tier = Tier.Free };

    private ServerConnectionManager Mgr() =>
        new(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json"));

    private static ScriptConfiguration AbsentScript() => new()
    {
        Id = "u5a-absent", Name = "u5a-absent", ScriptPath = "u5a-no-such-script.sql",
        ExecutionTest = string.Empty, ExecutionParameters = string.Empty, Enabled = true, TimeoutSeconds = 5,
    };

    [Fact]
    public async Task Full_diagnostics_is_gated_in_no_edition()
    {
        var paid = new DiagnosticScriptRunner(Mgr(), NullLogger<DiagnosticScriptRunner>.Instance, seats: RegisterWithASeated(Paid()));
        string? paidError = null;
        try { paidError = (await paid.ExecuteScriptAsync(AbsentScript(), Offline.Connection(), Offline.Server)).ErrorMessage; }
        catch (Exception) { /* the dead endpoint failed the run itself: it was admitted */ }
        // Admitted by the gate: whatever the dead endpoint did to the run, the gate did not refuse it.
        Assert.False(paidError?.StartsWith("Not run:", StringComparison.Ordinal) == true, paidError);

        // A7 (lane bundle-community-public-download): the free edition is unlimited, so it is admitted too (it was refused).
        var free = new DiagnosticScriptRunner(Mgr(), NullLogger<DiagnosticScriptRunner>.Instance, seats: RegisterWithASeated(Free()));
        string? freeError = null;
        try { freeError = (await free.ExecuteScriptAsync(AbsentScript(), Offline.Connection(), Offline.Server)).ErrorMessage; }
        catch (Exception) { /* the dead endpoint failed the run itself: it was admitted */ }
        Assert.False(freeError?.StartsWith("Not run:", StringComparison.Ordinal) == true, freeError);
    }

    [Fact]
    public async Task Microsoft_assessment_is_gated_in_no_edition()
    {
        var paidBundle = Paid();
        var paid = new SqlAssessmentService(NullLogger<SqlAssessmentService>.Instance, Mgr(), paidBundle, seats: RegisterWithASeated(paidBundle));
        string? paidReason = null;
        try { paidReason = (await paid.RunServerAssessmentAsync(Offline.ConnectionString, Offline.Server, autoSaveCsv: false)).NotRunReason; }
        catch (Exception) { /* the dead endpoint failed the run itself: it was admitted */ }
        Assert.Null(paidReason);

        var freeBundle = Free();
        var free = new SqlAssessmentService(NullLogger<SqlAssessmentService>.Instance, Mgr(), freeBundle, seats: RegisterWithASeated(freeBundle));
        string? freeReason = null;
        try { freeReason = (await free.RunServerAssessmentAsync(Offline.ConnectionString, Offline.Server, autoSaveCsv: false)).NotRunReason; }
        catch (Exception) { /* the dead endpoint failed the run itself: it was admitted */ }
        Assert.Null(freeReason);   // A7: admitted (it was refused)
    }

    [Fact]
    public void Lapsed_paid_bundle_state_is_code_owned()
    {
        // LicenseService declines a Full bundle past its licenseExpiryUtc and loads the free bundle
        // (Tier.Free, unlocked): LicenseServiceTests.Initialize_ExpiredFullBundle_RevertsToFree_WithExpiryMarker.
        // That accessor state is the free edition: code-owned, and unlimited since A7.
        var accessor = new BundleAccessor();
        accessor.Replace(VerifiedBundle.ForTests(BundleFixtureFactory.MakeFreeManifest(), Tier.Free));
        Assert.Equal(FullTierState.FreeTier, FullTierGate.Evaluate(accessor));
        Assert.True(CommunityInstanceCap.IsCodeOwned(accessor));
        Assert.Null(CommunityInstanceCap.EffectiveSeats(accessor));
    }

    [Fact]
    public void Expired_demo_is_not_code_owned_in_this_build()
    {
        // U8 owns demo expiry: FullTierGate has no expiry arm at this base, so an expired demo is still
        // DemoLicence, keeps its seats and is NOT capped here. When U8 moves it to the community rule,
        // this test changes with it.
        var demo = new FakeBundleAccessor
        {
            Tier = Tier.Full,
            Features = new BundleFeatures(false, true, true, Array.Empty<int>(), DemoExpiryUtc: DateTime.UtcNow.AddDays(-30)),
        };
        Assert.Equal(FullTierState.DemoLicence, FullTierGate.Evaluate(demo));
        Assert.False(CommunityInstanceCap.IsCodeOwned(demo));
    }

    /// <summary>Callers of ExecuteScriptAsync that pass the result through without showing it; each with its reason.</summary>
    internal static readonly IReadOnlyDictionary<string, string> ScriptResidual = new Dictionary<string, string>
    {
        ["SQLTriage.Data.DiagnosticScriptRunner.ExecuteAllEnabledScriptsAsync"] =
            "returns every result to its caller unchanged; no product caller at 85346152",
    };

    /// <summary>
    /// Fix round 1, R8 (V3-09 b, INV-U5a-12): every caller of DiagnosticScriptRunner.ExecuteScriptAsync reads
    /// ScriptExecutionResult.NotRunReason or hands the result to RefusedRunCopy.RefusalOf (or is on ScriptResidual with
    /// its reason). The pattern of Every_caller_of_ExecuteChecksAsync_reads_NotRunReason, per owning member.
    /// </summary>
    [Fact]
    public void Every_caller_of_ExecuteScriptAsync_reads_NotRunReason()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "the liveness floor of 3 callers of ExecuteScriptAsync (2026-10-05, Release)");
        var getter = typeof(ScriptExecutionResult).GetProperty(nameof(ScriptExecutionResult.NotRunReason))!.GetMethod!;
        var byOwner = new Dictionary<string, (bool Calls, bool Reads)>();
        foreach (var t in ProductIl.Types(ProductIl.Product))
            foreach (var m in ProductIl.Methods(t))
            {
                var callees = ProductIl.Callees(m);
                bool calls = callees.Any(c => c.DeclaringType == typeof(DiagnosticScriptRunner) && c.Name == nameof(DiagnosticScriptRunner.ExecuteScriptAsync));
                bool reads = callees.Any(c => c == getter || ProductIl.Is(c, typeof(RefusedRunCopy), nameof(RefusedRunCopy.RefusalOf)));
                if (!calls && !reads) continue;
                var key = ProductIl.OwnerOf(m).Key;
                byOwner.TryGetValue(key, out var v);
                byOwner[key] = (v.Calls || calls, v.Reads || reads);
            }

        var callers = byOwner.Where(kv => kv.Value.Calls).Select(kv => kv.Key).ToList();
        var offenders = byOwner.Where(kv => kv.Value.Calls && !kv.Value.Reads && !ScriptResidual.ContainsKey(kv.Key))
                               .Select(kv => kv.Key).ToList();
        Assert.Empty(offenders);
        Assert.True(callers.Count >= 3, $"liveness floor: expected at least 3 callers of ExecuteScriptAsync, found {callers.Count}");
        Assert.Empty(ScriptResidual.Keys.Where(k => !callers.Contains(k)));
    }

    /// <summary>
    /// Fix round 1, R7 (V3-09 a, AC-05, INV-U5a-12): QuickCheck's RunChecks (with its state machine) calls
    /// RefusedRunCopy.StatusLine and writes _refusedStatus, and QuickCheck's BuildRenderTree (with its render
    /// lambdas) reads _refusedStatus, so the status line AND the empty state show the refusal.
    /// </summary>
    [Fact]
    public void Refused_run_copy_is_wired()
    {
        var page = typeof(SQLTriage.Pages.QuickCheck);
        var field = page.GetField("_refusedStatus", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        var run = page.GetMethod("RunChecks", ProductIl.All)!;
        Assert.NotNull(run);
        var runBodies = ProductIl.WithStateMachine(run).ToList();
        Assert.Contains(runBodies.SelectMany(ProductIl.Callees), c => ProductIl.Is(c, typeof(RefusedRunCopy), nameof(RefusedRunCopy.StatusLine)));
        Assert.Contains(runBodies.SelectMany(ProductIl.Fields), f => f.Field == field && f.Op == System.Reflection.Emit.OpCodes.Stfld);

        var renderBodies = ProductIl.Types(ProductIl.Product)
            .Where(t => ProductIl.OuterType(t) == page)
            .SelectMany(ProductIl.Methods)
            .Where(m => ProductIl.OwnerOf(m).Name == "BuildRenderTree")
            .ToList();
        Assert.NotEmpty(renderBodies);
        Assert.Contains(renderBodies.SelectMany(ProductIl.Fields), f => f.Field == field && f.Op == System.Reflection.Emit.OpCodes.Ldfld);
    }
}
