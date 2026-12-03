/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Discovery;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// STRUCTURAL census for the defect class refused-query-marks-server-offline (meta
    /// defect-classes/refused-query-marks-server-offline.md), lane refused-query-marks-offline-remaining-sites, 2026-10-24.
    /// The sibling of HealthCheckOnlineWriterCensusTests, over the two writers that census did not cover. It reads the
    /// compiled IL of the product assembly (LoopbackTrustIl.CallsTo: every call/callvirt/newobj, decoded by
    /// SessionSafetyAnalyzer) and attributes each call to the method a developer wrote:
    /// <list type="bullet">
    /// <item>ProbeResult.Reachable has ONE writer, SqlTopologyProbe.ApplyProbeOutcome, the open-aware decision.</item>
    /// <item>Every caller of the breaker's open-blind ServerCircuitBreakerService.RecordFailure(string, Exception) is
    /// named here with the reason it has no statement after an open to report. A new caller goes red until it is
    /// added with its reason or passes connectionWasOpen.</item>
    /// <item>WaitStatsService.LoopAsync passes the attempt's own ConnectionOpened as the flag (never a constant), and
    /// GetSnapshotAsync marks the attempt opened only after the rent or the open; SqlTopologyProbe.ProbeAsync stores
    /// connectionWasOpen = true only after OpenAsync (its state machine's IL).</item>
    /// </list>
    /// Positive specimens in THIS assembly prove the walk can see a second writer and an open-blind caller.
    /// </summary>
    // Lane refused-query-marks-offline-remaining-sites (2026-10-24): the sibling IL census, sets and presence only.
    [PinsNoProductNumber("pins no number about the product: asserts that the set of methods writing ProbeResult.Reachable is exactly "
        + "{SqlTopologyProbe::ApplyProbeOutcome}, that the set of callers of the open-blind RecordFailure equals its named "
        + "list, that the instruction before WaitStats' open-aware call is get_ConnectionOpened, and that both opens are "
        + "present before MarkConnectionOpened and absent after it, and that SqlTopologyProbe stores connectionWasOpen = true only "
        + "after OpenAsync (sets, presence and order); the counts and positions it prints are information.")]
    public sealed class RefusedQueryReachabilityCensusTests
    {
        private readonly ITestOutputHelper _out;
        public RefusedQueryReachabilityCensusTests(ITestOutputHelper output) => _out = output;

        private static bool ReachableSetter(MethodBase m)
            => m.DeclaringType == typeof(ProbeResult) && m.Name == "set_" + nameof(ProbeResult.Reachable);

        private static bool OpenBlindRecordFailure(MethodBase m)
            => m.DeclaringType == typeof(ServerCircuitBreakerService) && m.Name == nameof(ServerCircuitBreakerService.RecordFailure)
               && m.GetParameters().Length == 2;

        private static bool OpenAwareRecordFailure(MethodBase m)
            => m.DeclaringType == typeof(ServerCircuitBreakerService) && m.Name == nameof(ServerCircuitBreakerService.RecordFailure)
               && m.GetParameters().Length == 3;

        /// <summary>The callers allowed to use the open-blind form, each with why it has no open-then-statement phase.</summary>
        private static readonly (string Key, string Why)[] OpenBlindCallers =
        {
            ("ConnectionHealthService::CheckServerAsync",
                "the only server call left in its try is OpenAsync, the login; a failure there is before open"),
            ("AlertEvaluationService::ApplyBreakerOutcome",
                "the cause was already classified Unreachable by ServerAnswered(cause, ConnectionOpened) in MarkFailed"),
            ("AlertEvaluationService::ApplyOrchestratorFailure",
                "a query-orchestrator failure outside the work; a statement error inside the work goes through the probe"),
        };

        [Fact]
        public void Only_ApplyProbeOutcome_writes_ProbeResult_Reachable()
        {
            var sites = LoopbackTrustIl.CallsTo(ReachableSetter);
            Assert.NotEmpty(sites);   // not vacuous: the decision method itself writes it
            var owners = sites.Select(s => s.Key).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList();
            _out.WriteLine($"set_Reachable call sites in the product IL: {sites.Count}; owning methods: {string.Join(", ", owners)}");

            var expected = nameof(SqlTopologyProbe) + "::" + nameof(SqlTopologyProbe.ApplyProbeOutcome);
            Assert.True(owners.Count == 1 && owners[0] == expected,
                "refused-query-marks-server-offline: ProbeResult.Reachable may be written only by " + expected
                + ", the one open-aware decision. Found writers: " + string.Join("; ", owners));
        }

        [Fact]
        public void Every_open_blind_breaker_caller_is_named_with_its_reason()
        {
            var sites = LoopbackTrustIl.CallsTo(OpenBlindRecordFailure);
            var owners = sites.Select(s => s.Key).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList();
            _out.WriteLine($"RecordFailure(string, Exception) callers in the product IL: {string.Join(", ", owners)}");
            Assert.NotEmpty(owners);

            var allowed = OpenBlindCallers.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
            var unnamed = owners.Where(o => !allowed.Contains(o)).ToList();
            Assert.True(unnamed.Count == 0,
                "refused-query-marks-server-offline: these call the breaker's open-blind RecordFailure(string, Exception), so a "
                + "statement error after an open counts as a dead server. Pass connectionWasOpen (set straight after the open), "
                + "or name the caller in OpenBlindCallers with why it has no open-then-statement phase: " + string.Join("; ", unnamed));

            var stale = allowed.Where(a => !owners.Contains(a)).ToList();
            Assert.True(stale.Count == 0, "OpenBlindCallers names a caller the IL no longer has (remove it): " + string.Join("; ", stale));
        }

        [Fact]
        public void WaitStats_tells_the_breaker_whether_its_own_connection_opened()
        {
            var sites = LoopbackTrustIl.CallsTo(OpenAwareRecordFailure)
                .Where(s => s.Key == nameof(WaitStatsService) + "::LoopAsync").ToList();
            Assert.True(sites.Count >= 1, "WaitStatsService.LoopAsync must call RecordFailure(server, cause, connectionWasOpen)");
            foreach (var site in sites)
            {
                var before = LoopbackTrustIl.CalleeAt(site, site.Index - 1);
                Assert.True(LoopbackTrustIl.Is(before, typeof(WaitStatsService.SnapshotAttempt), "get_" + nameof(WaitStatsService.SnapshotAttempt.ConnectionOpened)),
                    "WaitStatsService.LoopAsync: the connectionWasOpen argument must be the attempt's own ConnectionOpened, "
                    + "read immediately before the call; found " + (before == null ? site.Il[site.Index - 1].Op.Name : before.DeclaringType?.Name + "." + before.Name));
            }
        }

        [Fact]
        public void WaitStats_marks_the_attempt_opened_only_after_the_open()
        {
            var marks = LoopbackTrustIl.CallsTo(m => LoopbackTrustIl.Is(m, typeof(WaitStatsService.SnapshotAttempt), nameof(WaitStatsService.SnapshotAttempt.MarkConnectionOpened)));
            var owners = marks.Select(s => s.Key).Distinct(StringComparer.Ordinal).ToList();
            Assert.True(owners.Count == 1 && owners[0] == nameof(WaitStatsService) + "::" + nameof(WaitStatsService.GetSnapshotAsync),
                "SnapshotAttempt.MarkConnectionOpened may be called only by WaitStatsService.GetSnapshotAsync; found " + string.Join("; ", owners));

            foreach (var mark in marks)
            {
                var opensBefore = Enumerable.Range(0, mark.Index)
                    .Select(i => LoopbackTrustIl.CalleeAt(mark, i))
                    .Where(c => c != null && (c.Name == "GetConnectionAsync" || c.Name == "OpenAsync"))
                    .Select(c => c!.Name)
                    .ToHashSet(StringComparer.Ordinal);
                Assert.True(opensBefore.SetEquals(new[] { "GetConnectionAsync", "OpenAsync" }),
                    "WaitStatsService.GetSnapshotAsync: MarkConnectionOpened must come after BOTH the pool rent (GetConnectionAsync) "
                    + "and the direct open (OpenAsync) in the IL; found before it: " + string.Join(", ", opensBefore));
                var after = Enumerable.Range(mark.Index + 1, mark.Il.Count - mark.Index - 1)
                    .Select(i => LoopbackTrustIl.CalleeAt(mark, i))
                    .Any(c => c != null && (c.Name == "GetConnectionAsync" || c.Name == "OpenAsync"));
                Assert.False(after, "WaitStatsService.GetSnapshotAsync: an open follows MarkConnectionOpened, so the flag can be set before the connection is open");
            }
        }

        [Fact]
        public void Topology_sets_its_open_flag_only_after_OpenAsync()
        {
            // ProbeAsync is async, so connectionWasOpen is a hoisted field of its state machine. Read MoveNext's IL: every
            // store of the constant true into that field must come after the OpenAsync call, and a store of true must exist.
            const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly;
            var sm = typeof(SqlTopologyProbe).GetNestedTypes(BindingFlags.NonPublic)
                .Single(t => t.Name.Contains("<" + nameof(SqlTopologyProbe.ProbeAsync) + ">", StringComparison.Ordinal));
            var moveNext = sm.GetMethod("MoveNext", F)!;
            var il = SessionSafetyAnalyzer.Decode(moveNext.GetMethodBody()!.GetILAsByteArray()!);

            int openAt = -1;
            var trueStores = new System.Collections.Generic.List<int>();
            for (var i = 0; i < il.Count; i++)
            {
                var op = il[i].Op;
                if ((op == OpCodes.Call || op == OpCodes.Callvirt) && openAt < 0
                    && SessionSafetyAnalyzer.Resolve(moveNext.Module, il[i].Token, moveNext) is { Name: "OpenAsync" })
                    openAt = i;
                if (op == OpCodes.Stfld && i > 0 && il[i - 1].Op == OpCodes.Ldc_I4_1
                    && moveNext.Module.ResolveField(il[i].Token)?.Name.Contains("connectionWasOpen", StringComparison.Ordinal) == true)
                    trueStores.Add(i);
            }
            _out.WriteLine($"SqlTopologyProbe.ProbeAsync MoveNext: OpenAsync at instruction {openAt}; connectionWasOpen = true at {string.Join(", ", trueStores)}");
            Assert.True(openAt >= 0, "SqlTopologyProbe.ProbeAsync: no OpenAsync call found in its state machine");
            Assert.NotEmpty(trueStores);
            Assert.True(trueStores.All(s => s > openAt),
                "SqlTopologyProbe.ProbeAsync: connectionWasOpen is set to true before OpenAsync, so a failed connect would be judged as an open connection");
        }

        [Fact]
        public void The_census_walk_finds_a_writer_and_an_open_blind_caller_when_they_exist()
        {
            var testAsm = typeof(RefusedQueryReachabilityCensusTests).Assembly;
            Assert.Contains(LoopbackTrustIl.CallsTo(testAsm, ReachableSetter),
                s => s.Key == nameof(RefusedQueryReachabilitySpecimen) + "::" + nameof(RefusedQueryReachabilitySpecimen.MarkUnreachable));
            Assert.Contains(LoopbackTrustIl.CallsTo(testAsm, OpenBlindRecordFailure),
                s => s.Key == nameof(RefusedQueryReachabilitySpecimen) + "::" + nameof(RefusedQueryReachabilitySpecimen.CountAsDead));
        }
    }

    /// <summary>Positive specimens for RefusedQueryReachabilityCensusTests: compiled, never called.</summary>
    internal static class RefusedQueryReachabilitySpecimen
    {
        internal static void MarkUnreachable(ProbeResult r) => r.Reachable = false;
        internal static void CountAsDead(ServerCircuitBreakerService b, Exception ex) => b.RecordFailure("specimen", ex);
    }
}
