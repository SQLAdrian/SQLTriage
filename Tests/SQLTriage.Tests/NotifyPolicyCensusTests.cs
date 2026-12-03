/* In the name of God, the Merciful, the Compassionate */

using System.Reflection;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// T8 (lane service-first-U3; INV-Q1, INV-E1, INV-N1, INV-D0). The send funnel, read from the product IL with the house
/// decoder and owner fold (<see cref="U3IlGraph"/>): STRUCTURE, not characters, and sets only, never a count.
/// (1) <c>NotificationChannelService.DispatchAsync</c> has two product callers; (2) no <c>EvaluateAlerts</c> exists;
/// (3) the dispatch chain is DispatchNotification/DispatchEscalation/NotifyEngineHealth -> DispatchAndSurfaceAsync, with
/// NotifyFiringCycle the only caller of DispatchNotification and both decisions made by ShouldNotify; (4) the routing
/// settings are read only where named; (5) the engine raises toasts (on ToastBroadcast) only in ShowEngineToast; (6, 7) AlertEngineGate.MayRun
/// is the first thing every gated tick does before it reaches a server.
/// </summary>
// Walk the product IL through U3IlGraph (I1ConfigStoreAnalyzer's decoder, state machines and lambdas folded with
// CredentialProtectionCallerCensusTests.Census.OwnerOf) for the alert send funnel and the community gate (lane
// service-first-U3, T8 and T19). Every assertion is a set, an order, a presence or an emptiness: caller sets equal
// named methods, reader sets sit inside named allow-lists, the gate precedes the first reaching call, every type a
// host starts is on exactly one list, and the unresolved-token list is empty. Nothing counted. Deliberately NOT
// under Gated\.
[PinsNoProductNumber("pins no number: asserts caller sets equal named methods, reader sets within named allow-lists, that the gate "
    + "call precedes the first reaching call in each gated tick, and that no token is unresolved. Nothing counted, "
    + "nothing frozen, nothing to invalidate.")]
public sealed class NotifyPolicyCensusTests
{
    private readonly ITestOutputHelper _out;
    public NotifyPolicyCensusTests(ITestOutputHelper output) => _out = output;

    private const string Aes = "SQLTriage.Data.Services.AlertEvaluationService";
    private const string AlertsPage = "SQLTriage.Pages.Alerts";

    private static U3IlGraph G => U3IlGraph.Product();

    private static SortedSet<string> CallersOf(Type type, string method)
        => new(G.CallersOf(c => c.DeclaringType == type && c.Name == method).Select(x => U3IlGraph.Name(x.Owner)), StringComparer.Ordinal);

    private static SortedSet<string> GetterReaders(Type type, string property)
    {
        var getter = type.GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetMethod!;
        return new(G.CallersOf(c => c == getter || (c.DeclaringType == getter.DeclaringType && c.MetadataToken == getter.MetadataToken))
            .Select(x => U3IlGraph.Name(x.Owner)), StringComparer.Ordinal);
    }

    private void Show(string label, IEnumerable<string> set) => _out.WriteLine($"{label}: {string.Join(", ", set)}");

    [Fact]
    public void Item1_DispatchAsyncHasOnlyTheEngineFunnelAndTheTaskEmail()
    {
        Assert.True(G.Unresolved.Count == 0, "Unresolved IL tokens: " + string.Join("; ", G.Unresolved.Take(10)));
        var callers = CallersOf(typeof(NotificationChannelService), "DispatchAsync");
        Show("DispatchAsync callers", callers);
        Assert.Equal(new[] { Aes + ".DispatchAndSurfaceAsync", "SQLTriage.Data.Services.ScheduledTaskEngine.ExecuteOnServerAsync" }
            .OrderBy(x => x, StringComparer.Ordinal), callers);
    }

    [Fact]
    public void Item2_TheLegacyEvaluateAlertsIsGoneEverywhere()
    {
        var found = G.Types.SelectMany(I1ConfigStoreAnalyzer.DeclaredMethods).Where(m => m.Name == "EvaluateAlerts")
            .Select(U3IlGraph.Name).ToList();
        Assert.True(found.Count == 0, "A method named EvaluateAlerts exists again: " + string.Join(", ", found));
    }

    [Fact]
    public void Item3_TheDispatchChainAndBothDecisions()
    {
        var aes = typeof(AlertEvaluationService);
        var surface = CallersOf(aes, "DispatchAndSurfaceAsync");
        Show("DispatchAndSurfaceAsync callers", surface);
        // lane alert-cadence-tiers (2026-10-15, A10): DispatchResolved joins, the resolved note of a closed episode (I4). It is
        // called only by CloseEpisode (AlertEpisodeCloseCensusTests.HistoryResolve_is_called_only_from_the_three_named_closes).
        // lane licence-leases-and-revocation (2026-10-21, stage 2 C): NotifyLicence joins, the licence-lease notices, gated
        // by AlertEngineGate.MayRun like NotifyEngineHealth (LicenceNoticeTests). A deliberate edit.
        Assert.Equal(new[] { Aes + ".DispatchEscalation", Aes + ".DispatchNotification", Aes + ".DispatchResolved", Aes + ".NotifyEngineHealth",
            Aes + ".NotifyLicence" }, surface);

        var notify = CallersOf(aes, "DispatchNotification");
        Show("DispatchNotification callers", notify);
        Assert.Equal(new[] { Aes + ".NotifyFiringCycle" }, notify);

        var decide = CallersOf(typeof(AlertRouting), "ShouldNotify");
        Show("ShouldNotify callers", decide);
        Assert.Contains(Aes + ".NotifyFiringCycle", decide);
        Assert.Contains(Aes + ".DispatchEscalation", decide);
    }

    [Fact]
    public void Item4_TheRoutingSettingsAreReadOnlyWhereNamed()
    {
        var routing = "SQLTriage.Data.Services.AlertRouting.";
        var allowed = new Dictionary<(Type, string), string[]>
        {
            [(typeof(AlertDefinition), nameof(AlertDefinition.SignalKind))] = new[]
            {
                "SQLTriage.Data.Services.ProductSignalKinds.Parse",
                "SQLTriage.Data.Services.AlertDefinitionService.LogIgnoredSignalKindEdits",
            },
            [(typeof(AlertDefinition), nameof(AlertDefinition.IsCause))] = new[]
            {
                routing + "ShouldNotify", AlertsPage + ".BuildRenderTree",
            },
            [(typeof(AlertDefinition), nameof(AlertDefinition.NotifyEvenIfCause))] = new[]
            {
                routing + "ShouldNotify", AlertsPage + ".BuildRenderTree",
            },
            [(typeof(AlertGlobalDefaults), nameof(AlertGlobalDefaults.QuietCauseAlerts))] = new[]
            {
                Aes + ".NotifyFiringCycle", Aes + ".DispatchEscalation",
                "SQLTriage.Data.Services.AlertNotificationDefaults.Compute",
                "SQLTriage.Data.Services.AlertNotificationDefaults.Decide",
                AlertsPage + ".BuildRenderTree", AlertsPage + ".SaveNotificationDefault",
                "SQLTriage.Data.Services.AlertNotificationDefaults.SetCommunityChecks",   // the Settings card and the banner write through it
            },
            [(typeof(AlertDefinition), nameof(AlertDefinition.SendEmail))] = new[]
            {
                // Round A3-5 (A3R4-MUT-1): the Alerts.OnSendEmailChanged row is gone. Since round A3-4 that handler
                // hands the service an assignment and no longer reads SendEmail; the stale-row check below is what
                // reds such a row from now on.
                routing + "FiringEmailWanted", AlertsPage + ".BuildRenderTree",   // SendEmail: the routing rule and the page render
                AlertsPage + ".EmailTickTitle",   // the row tick's title (E24), part of the page render
            },
        };
        var offenders = new List<string>();
        var stale = new List<string>();
        foreach (var ((type, property), ok) in allowed)
        {
            var readers = GetterReaders(type, property);
            Show($"{type.Name}.{property} readers", readers);
            offenders.AddRange(readers.Where(r => !ok.Contains(r)).Select(r => $"{r} reads {type.Name}.{property}"));

            // THE STALE-ROW CHECK (round A3-5, A3R4-MUT-1; the shape of SettingsSaveOutcomeCensusTests' STALE ROW): a
            // row that names no current reader of that property is red. Without it a row outlived its reader, and a
            // read added there later would have passed unseen.
            // Round A3-6 (ruling A36C-3): a row whose reader type is absent is skipped ONLY on the community leg and
            // only when THE ONE RULE (SQLTriage.Tests.Build.CommunityCompiledOut) proves the community build compiles
            // it out (Pages/Alerts.razor, removed with the operations module). This census keeps no list of such
            // types; on full and full+private an absent reader's row is a STALE ROW.
            foreach (var row in ok.Where(r => !readers.Contains(r)))
            {
                var readerType = row.Substring(0, row.LastIndexOf('.'));
                if (G.Asm.GetType(readerType) == null && BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(row, _out))
                    continue;
                stale.Add($"STALE ROW {row}: it no longer reads {type.Name}.{property}. Remove the row from that property's allowed list.");
            }
        }
        // Specimen: the one routing reader must be seen, or the walk sees nothing.
        Assert.Contains(routing + "ShouldNotify", GetterReaders(typeof(AlertDefinition), nameof(AlertDefinition.IsCause)));
        Assert.Contains(routing + "FiringEmailWanted", GetterReaders(typeof(AlertDefinition), nameof(AlertDefinition.SendEmail)));
        Assert.True(offenders.Count == 0,
            "INV-Q1/INV-E1: the send and email rules are decided in ONE place (AlertRouting); a second reader is a second rule."
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
        Assert.True(stale.Count == 0,
            "INV-Q1/INV-E1, the allowed lists: every row names a current reader." + Environment.NewLine + string.Join(Environment.NewLine, stale));
    }

    [Fact]
    public void Item5_TheEngineRaisesToastsOnlyInShowEngineToast()
    {
        // Retargeted to ToastBroadcast (lane toast-broadcast-to-every-circuit, critic C6): the engine raises its toasts on the
        // singleton broadcast, not on a ToastService. Same exact-set assertion.
        var toastCalls = G.CallersOf(c => c.DeclaringType == typeof(ToastBroadcast) && c.Name.StartsWith("Show", StringComparison.Ordinal))
            .Where(x => x.Owner.DeclaringType != null && U3IlGraph.Root(x.Owner.DeclaringType).FullName == Aes)
            .Select(x => U3IlGraph.Name(x.Owner)).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        Show("ToastBroadcast.Show* callers in the engine", toastCalls);
        Assert.Equal(new[] { Aes + ".ShowEngineToast" }, toastCalls);
    }

    [Fact]
    public void Item6_TheEngineAndTheSeederConsultTheGate()
    {
        var callers = MayRunCallers();
        Show("AlertEngineGate.MayRun callers", callers);
        Assert.Contains(Aes + ".EvaluateAllAsync", callers);
        Assert.Contains("SQLTriage.Data.Services.AlertBaselineService.RunSeedCycleAsync", callers);
    }

    [Fact]
    public void Item7_EveryGatedTick_consultsTheGateBeforeItFirstReachesAServer()
    {
        var problems = new List<string>();
        foreach (var (typeName, tick) in CommunityBackgroundQueryCensusTests.Gated)
        {
            var method = FindTick(typeName, tick);
            if (method == null) { problems.Add($"{typeName}: the gated method {tick} was not found."); continue; }

            var calls = G.BodyCalls(method).ToList();
            var gate = calls.FindIndex(IsGateCall);
            var reach = calls.FindIndex(c => G.CallReaches(c, CommunityBackgroundQueryCensusTests.Reach));
            _out.WriteLine($"{typeName}.{tick}: MayRun at call #{gate}, first reaching call at #{reach}"
                + (reach >= 0 ? " (" + U3IlGraph.Name(calls[reach].Callee) + ")" : ""));
            if (reach < 0) problems.Add($"{typeName}.{tick} reaches none of the REACH set, so this census cannot show its gate comes first. It reaches a server another way: name that way in the REACH set.");
            else if (gate < 0) problems.Add($"{typeName}.{tick} never calls AlertEngineGate.MayRun.");
            else if (gate > reach) problems.Add($"{typeName}.{tick} reaches a server ({U3IlGraph.Name(calls[reach].Callee)}) before it consults AlertEngineGate.MayRun.");
        }
        Assert.True(problems.Count == 0, "INV-N1: " + string.Join(Environment.NewLine, problems));
    }

    /// <summary>(8) Lane task-email-never-reaches-smtp (I1, I2, I5): a ticked SqlQuery task's email is SENT
    /// (<c>NotificationChannelService.SendTaskEmailAsync</c>) and JUDGED (<c>ScheduledTaskEngine.JudgeTaskEmail</c>) only
    /// by the engine's per-server run. Read from the IL, sets only; an engine that stops calling either goes red here.</summary>
    [Fact]
    public void Item8_TheTaskEmailIsSentAndJudgedOnlyByTheEngine()
    {
        Assert.True(G.Unresolved.Count == 0, "Unresolved IL tokens: " + string.Join("; ", G.Unresolved.Take(10)));
        var engine = new[] { "SQLTriage.Data.Services.ScheduledTaskEngine.ExecuteOnServerAsync" };
        var send = CallersOf(typeof(NotificationChannelService), "SendTaskEmailAsync");
        Show("SendTaskEmailAsync callers", send);
        Assert.Equal(engine, send);
        var judge = CallersOf(typeof(ScheduledTaskEngine), "JudgeTaskEmail");
        Show("JudgeTaskEmail callers", judge);
        Assert.Equal(engine, judge);
    }

    /// <summary>The gate: AlertEngineGate.MayRun itself, or the service's own MayRunNow getter, whose body is that call
    /// (the collectors' seam, so a test reads exactly what the tick reads).</summary>
    private static bool IsGateCall(U3IlGraph.Call c)
    {
        if (c.Callee.DeclaringType == typeof(AlertEngineGate) && c.Callee.Name == "MayRun") return true;
        return c.Callee.Name == "get_MayRunNow" && G.IsProduct(c.Callee)
            && G.BodyCalls(c.Callee).Any(x => x.Callee.DeclaringType == typeof(AlertEngineGate) && x.Callee.Name == "MayRun");
    }

    private static SortedSet<string> MayRunCallers()
        => new(G.CallersOf(c => c.DeclaringType == typeof(AlertEngineGate) && c.Name == "MayRun").Select(x => U3IlGraph.Name(x.Owner)), StringComparer.Ordinal);

    /// <summary>The gated method by name; "App.TriggerPrefetch" is the desktop's local function (compiler name
    /// <c>&lt;OnStartupAsync&gt;g__TriggerPrefetch|..</c>).</summary>
    internal static MethodBase? FindTick(string typeName, string tick)
    {
        if (tick == "App.TriggerPrefetch")
            return G.Types.Where(t => U3IlGraph.Root(t).FullName == "SQLTriage.App")
                .SelectMany(I1ConfigStoreAnalyzer.DeclaredMethods)
                .FirstOrDefault(m => m.Name.Contains("g__TriggerPrefetch", StringComparison.Ordinal));
        var type = G.Asm.GetType(typeName);
        return type == null ? null : I1ConfigStoreAnalyzer.DeclaredMethods(type).FirstOrDefault(m => m.Name == tick);
    }
}
