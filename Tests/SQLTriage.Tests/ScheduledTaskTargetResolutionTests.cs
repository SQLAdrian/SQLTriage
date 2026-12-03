/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Defect B (2026-08-01): a Daily task pinned to a single server ran once per ENABLED CONNECTION
    /// instead of once. Three enabled connections on this box produced three full assessments of "."
    /// at 02:01:51 / 02:02:42 / 02:03:50 and six blob PUTs to the production intake instead of two.
    /// These tests pin the resolution rule that replaced it.
    /// </summary>
    public class ScheduledTaskTargetResolutionTests
    {
        // Deliberately instance-qualified so they can never collide with Environment.MachineName,
        // which the local-alias tier treats as an alias for ".".
        private const string ServerA = @"SRVA\INST";
        private const string ServerB = @"SRVB\INST";
        private const string ServerC = @"SRVC\INST";

        private static ServerConnection Conn(string serverNames) =>
            new() { Id = Guid.NewGuid().ToString(), ServerNames = serverNames, IsEnabled = true };

        private static ScheduledTaskDefinition Task(string? pinnedServer) =>
            new()
            {
                Id = "task-1",
                Name = "Nightly assessment",
                Targets = pinnedServer == null ? TaskTargets.All() : TaskTargets.One(pinnedServer),
                TaskType = TaskType.Assessment
            };

        private static ScheduledTaskDefinition Chosen(params string[] servers) =>
            new()
            {
                Id = "task-1",
                Name = "Nightly assessment",
                Targets = TaskTargets.Chosen(servers),
                TaskType = TaskType.Assessment
            };

        /// <summary>
        /// A VERBATIM transcription of the pre-fix loop body at main@791d2cb
        /// (Data/Services/ScheduledTaskEngine.cs:223-233), kept here so the delta this wave fixes is
        /// stated in executable form.
        ///
        /// <para>Honest label: this is a transcription, NOT the original code being invoked — the old
        /// loop was inline inside a private method with no seam. It is exact, and the test below shows
        /// it yields 3 targets for the same input where ResolveTargets yields 1.</para>
        ///
        /// <para>Second honest label (lane sched-multi-target, 2026-09-25): the old loop read
        /// <c>task.ServerName</c>, which is no longer public. This copy reads <c>task.Targets</c>
        /// instead (All = the old empty ServerName, One = the old pin); the loop body is unchanged.</para>
        /// </summary>
        private static List<(ServerConnection Conn, string Server)> PreFixTargets(
            ScheduledTaskDefinition task, IReadOnlyList<ServerConnection> serverConnections)
        {
            var targets = new List<(ServerConnection, string)>();
            foreach (var conn in serverConnections)
            {
                var servers = task.Targets.AllEnabled
                    ? conn.GetServerList()
                    : new List<string> { task.Targets.Servers[0] };

                foreach (var serverName in servers)
                    targets.Add((conn, serverName));
            }
            return targets;
        }

        // ── (a) a pinned name owned by one of three connections yields exactly ONE target ──

        [Fact]
        public void PinnedServer_OwnedByOneConnection_YieldsExactlyOneTarget()
        {
            var owner = Conn(ServerA);
            var connections = new List<ServerConnection> { owner, Conn(ServerB), Conn(ServerC) };
            var task = Task(ServerA);

            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);

            Assert.Single(resolution.Targets);
            Assert.Same(owner, resolution.Targets[0].Connection);
            Assert.Equal(ServerA, resolution.Targets[0].ServerName);
            Assert.Empty(resolution.UnownedServers);
        }

        [Fact]
        public void PinnedServer_PreFixLoop_RanOncePerEnabledConnection()
        {
            var connections = new List<ServerConnection> { Conn(ServerA), Conn(ServerB), Conn(ServerC) };
            var task = Task(ServerA);

            // The behaviour observed live: the multiplier is exactly the enabled-connection count,
            // and every run after the first carried a DIFFERENT connection's credential settings.
            var before = PreFixTargets(task, connections);
            Assert.Equal(3, before.Count);
            Assert.All(before, t => Assert.Equal(ServerA, t.Server));
            Assert.Equal(3, before.Select(t => t.Conn.Id).Distinct().Count());

            Assert.Single(ScheduledTaskEngine.ResolveTargets(task, connections).Targets);
        }

        // ── (b) a pinned name owned by NO enabled connection yields ZERO targets, and says so ──
        //
        // CHANGED ON PURPOSE (Adrian, 2026-09-22, lane sweep2-sec1). Until then this case returned ONE
        // target, the FIRST enabled connection paired with the pinned name, so the task "never stopped".
        // That sent the first connection's login, password and encryption settings to a server it does
        // not list: the credential leak the rule at SelectedServerResolver forbids. The old assertion was
        // Assert.Same(first, resolution.Targets[0].Connection). The stop is loud instead: the engine logs a
        // warning and records a skipped run the Scheduled Tasks page shows (BuildUnownedSkips below; it was
        // BuildUnownedPinSkip until lane sched-multi-target made the refusal per member).

        [Fact]
        public void PinnedServer_OwnedByNoConnection_YieldsZeroTargets_AndNamesTheServer()
        {
            var first = Conn(ServerA);
            first.UseWindowsAuthentication = false;
            first.Username = "first_connections_login";
            var connections = new List<ServerConnection> { first, Conn(ServerB), Conn(ServerC) };
            var task = Task(@"GHOST\NOT-CONFIGURED");

            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);

            Assert.Empty(resolution.Targets);
            Assert.DoesNotContain(resolution.Targets, t => ReferenceEquals(t.Connection, first));
            Assert.Equal(new[] { @"GHOST\NOT-CONFIGURED" }, resolution.UnownedServers);
        }

        [Fact]
        public void PinnedServer_OwnedByNoConnection_IsRecordedAsASkippedRunThatSaysWhy()
        {
            var connections = new List<ServerConnection> { Conn(ServerA), Conn(ServerB) };
            var task = Task(@"GHOST\NOT-CONFIGURED");
            var now = new DateTime(2026, 9, 22, 3, 0, 0, DateTimeKind.Utc);

            var skipped = Assert.Single(ScheduledTaskEngine.BuildUnownedSkips(
                task, ScheduledTaskEngine.ResolveTargets(task, connections), now));

            Assert.Equal(task.Id, skipped.TaskId);
            Assert.Equal(task.Name, skipped.TaskName);
            Assert.Equal(@"GHOST\NOT-CONFIGURED", skipped.ServerName);
            Assert.Equal(ScheduledRunVerdict.Warning, skipped.Status);
            Assert.Equal(now, skipped.StartedAt);
            Assert.Equal(now, skipped.CompletedAt);
            Assert.StartsWith("Skipped: ", skipped.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains(@"GHOST\NOT-CONFIGURED", skipped.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains("saved connection first", skipped.ErrorMessage, StringComparison.Ordinal);
            // F3 (fix round 1): a ONE task's row keeps its original ending. The Chosen ending is pinned
            // in ChosenSet_AnUnownedMemberIsRefused_TheOwnedOneStillRuns_AndNoLoginCrossesOver.
            Assert.EndsWith("Add it as a saved connection first, or change this task's server.",
                skipped.ErrorMessage, StringComparison.Ordinal);
            Assert.DoesNotContain((char)0x2014, skipped.ErrorMessage!);   // em dash
            Assert.DoesNotContain((char)0x2013, skipped.ErrorMessage!);   // en dash
        }

        [Theory]
        [InlineData(ServerA)]   // owned: it runs, nothing is skipped
        [InlineData(null)]      // unpinned: estate-wide, nothing is skipped
        public void AnOwnedOrUnpinnedTask_IsNeverRecordedAsSkipped(string? pinned)
        {
            var connections = new List<ServerConnection> { Conn(ServerA), Conn(ServerB) };
            var task = Task(pinned);

            Assert.Empty(ScheduledTaskEngine.BuildUnownedSkips(
                task, ScheduledTaskEngine.ResolveTargets(task, connections), DateTime.UtcNow));
        }

        // ── (c) an unpinned task still fans out across every connection, as before ──

        [Fact]
        public void UnpinnedTask_StillFansOutAcrossEveryConnection()
        {
            var multi = Conn($"{ServerA}\n{ServerB}");
            var single = Conn(ServerC);
            var connections = new List<ServerConnection> { multi, single };
            var task = Task(null);

            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);

            Assert.Equal(3, resolution.Targets.Count);
            Assert.Empty(resolution.UnownedServers);
            Assert.Equal(
                new[] { ServerA, ServerB, ServerC },
                resolution.Targets.Select(t => t.ServerName).ToArray());
            Assert.Same(multi, resolution.Targets[0].Connection);
            Assert.Same(multi, resolution.Targets[1].Connection);
            Assert.Same(single, resolution.Targets[2].Connection);

            // Identical to the pre-dedupe loop for this case, because none of these three addresses
            // collide — the unpinned path's defect (below) only shows up when two connections declare
            // the same server, and this scenario never does.
            Assert.Equal(PreDedupeUnpinnedTargets(task, connections).Count, resolution.Targets.Count);
            Assert.Null(resolution.CollapsedDuplicates);
        }

        // ── (d) unpinned fan-out duplicates (2026-08-20 ruling: soft dedupe, never a naive Distinct) ──
        //
        // Confirmed first, per Adrian's ask: before this wave, the unpinned branch fanned out across
        // every enabled connection's own server list with NO dedup at all — a source comment even
        // framed it as deliberate ("estate-wide by definition"). Two connections declaring the same
        // server therefore produced two full assessments of one host, exactly the defect class the
        // PINNED branch above was fixed for on 2026-08-01, just never applied to the unpinned one.
        //
        // <see cref="PreDedupeUnpinnedTargets"/> is a verbatim transcription of that pre-ruling loop
        // (the exact body this wave replaces), kept for the same reason <see cref="PreFixTargets"/> is
        // kept above: the delta a reader is trusting this wave to have closed is stated in executable
        // form, not prose. Observed directly (2026-08-20, run against the code before the fix landed):
        // BOTH forms below — same exact server string, and an alias pair ("." vs this machine's own
        // name) — produced 2 targets. The assertions on <c>before</c> pin that observation; the
        // assertions on <c>ScheduledTaskEngine.ResolveTargets</c> pin the fix that replaced it.

        /// <summary>Verbatim transcription of the unpinned branch's pre-2026-08-20 body (no dedup).</summary>
        private static List<(ServerConnection Conn, string Server)> PreDedupeUnpinnedTargets(
            ScheduledTaskDefinition task, IReadOnlyList<ServerConnection> serverConnections)
        {
            var all = new List<(ServerConnection, string)>();
            foreach (var conn in serverConnections)
                foreach (var serverName in conn.GetServerList())
                    all.Add((conn, serverName));
            return all;
        }

        [Fact]
        public void UnpinnedTask_TwoConnectionsDeclareTheExactSameServerString_PreDedupeProducedTwo_NowCollapsesToOne()
        {
            var first = Conn(ServerA);
            var duplicate = Conn(ServerA);
            var connections = new List<ServerConnection> { first, duplicate };
            var task = Task(null);

            // Confirmed: the pre-ruling loop ran this server twice.
            var before = PreDedupeUnpinnedTargets(task, connections);
            Assert.Equal(2, before.Count);
            Assert.All(before, t => Assert.Equal(ServerA, t.Server));

            // Fixed: the same input now yields one target, owned by the FIRST enabled connection —
            // the same "first connection wins" semantics the pinned branch and the Report path use.
            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);
            Assert.Single(resolution.Targets);
            Assert.Same(first, resolution.Targets[0].Connection);
            Assert.Equal(ServerA, resolution.Targets[0].ServerName);
        }

        [Fact]
        public void UnpinnedTask_TwoConnectionsDeclareAliasFormsOfOneServer_PreDedupeProducedTwo_NowCollapsesToOne()
        {
            var dotConn = Conn(".");
            var machineConn = Conn(Environment.MachineName);
            var connections = new List<ServerConnection> { dotConn, machineConn };
            var task = Task(null);

            // Confirmed: the pre-ruling loop treated "." and this machine's own name as two distinct
            // servers, because it never ran IsSameServer at all on this branch.
            var before = PreDedupeUnpinnedTargets(task, connections);
            Assert.Equal(2, before.Count);

            // Fixed: they are recognised as the same server (local-host alias tier) and collapse to
            // one target, kept from the first connection with its OWN declared form (".").
            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);
            Assert.Single(resolution.Targets);
            Assert.Same(dotConn, resolution.Targets[0].Connection);
            Assert.Equal(".", resolution.Targets[0].ServerName);
        }

        [Fact]
        public void UnpinnedTask_DuplicateCollapse_RecordsBothConnectionsAndTheServerActuallyRun()
        {
            var kept = Conn(ServerA);
            var dropped = Conn(ServerA);
            var connections = new List<ServerConnection> { kept, dropped };

            var resolution = ScheduledTaskEngine.ResolveTargets(Task(null), connections);

            Assert.NotNull(resolution.CollapsedDuplicates);
            var dup = Assert.Single(resolution.CollapsedDuplicates!);
            Assert.Equal(ServerA, dup.ServerName);
            Assert.Same(kept, dup.KeptConnection);
            Assert.Same(dropped, dup.DroppedConnection);
        }

        [Fact]
        public void UnpinnedTask_ThreeConnections_OnlyTwoCollide_ThirdStaysDistinct()
        {
            var first = Conn(ServerA);
            var duplicate = Conn(ServerA);
            var distinct = Conn(ServerB);
            var connections = new List<ServerConnection> { first, duplicate, distinct };

            var resolution = ScheduledTaskEngine.ResolveTargets(Task(null), connections);

            Assert.Equal(2, resolution.Targets.Count);
            Assert.Equal(
                new[] { ServerA, ServerB },
                resolution.Targets.Select(t => t.ServerName).ToArray());
            Assert.Same(first, resolution.Targets[0].Connection);
            Assert.Same(distinct, resolution.Targets[1].Connection);

            var dup = Assert.Single(resolution.CollapsedDuplicates!);
            Assert.Equal(ServerA, dup.ServerName);
            Assert.Same(first, dup.KeptConnection);
            Assert.Same(duplicate, dup.DroppedConnection);
        }

        [Fact]
        public void UnpinnedTask_NoCollidingServers_CollapsedDuplicatesIsNullOrEmpty()
        {
            var connections = new List<ServerConnection> { Conn(ServerA), Conn(ServerB), Conn(ServerC) };

            var resolution = ScheduledTaskEngine.ResolveTargets(Task(null), connections);

            Assert.Equal(3, resolution.Targets.Count);
            Assert.True(resolution.CollapsedDuplicates == null || resolution.CollapsedDuplicates.Count == 0);
        }

        [Theory]
        [InlineData(AuthenticationTypes.Windows)]
        [InlineData(AuthenticationTypes.SqlServer)]
        [InlineData(AuthenticationTypes.EntraMFA)]
        public void DescribeCredentials_NamesTheAuthTypeAndLoginWithoutThePassword(string authType)
        {
            var conn = new ServerConnection
            {
                Id = Guid.NewGuid().ToString(),
                ServerNames = ServerA,
                IsEnabled = true,
                AuthenticationType = authType,
                Username = "svc_account",
            };
            conn.SetPassword("a-secret-password-that-must-never-appear");

            var method = typeof(ScheduledTaskEngine).GetMethod(
                "DescribeCredentials", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.NotNull(method);
            var description = (string)method!.Invoke(null, new object[] { conn })!;

            Assert.DoesNotContain("a-secret-password-that-must-never-appear", description);
            if (authType == AuthenticationTypes.Windows)
            {
                Assert.Equal("Windows Authentication", description);
            }
            else
            {
                Assert.Contains("svc_account", description);
            }
        }

        [Fact]
        public void UnpinnedTask_WhitespaceServerName_IsTreatedAsUnpinned()
        {
            // The whitespace name now lives only on disk (the stored field is private since lane
            // sched-multi-target), so this reads it through the store's own JSON contract: a stored
            // "   " is All Enabled Servers, as before.
            var connections = new List<ServerConnection> { Conn(ServerA), Conn(ServerB) };
            var task = System.Text.Json.JsonSerializer.Deserialize<ScheduledTaskDefinition>(
                "{\"id\":\"task-1\",\"name\":\"n\",\"taskType\":\"Assessment\",\"serverName\":\"   \"}",
                ScheduledTaskDefinitionService.JsonOptions)!;
            Assert.Equal(TaskTargets.All(), task.Targets);

            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);

            Assert.Equal(2, resolution.Targets.Count);
            Assert.Empty(resolution.UnownedServers);
        }

        // CHANGED ON PURPOSE (R10/OC1, lane sched-multi-target, 2026-09-25). This test used to assert a
        // pinned task with zero enabled connections resolved to no targets AND no unowned pin, so the
        // engine logged nothing, recorded nothing and never stamped it, although the 2026-09-22 ruling
        // says an unowned pin "warns on every run". With no connections every member of a One or Chosen
        // task is unowned now, so it is refused loudly; only an All-Enabled task stays a silent no-op.

        [Fact]
        public void NoEnabledConnections_PinnedTask_EveryMemberIsUnownedAndRefused()
        {
            var task = Task(ServerA);
            var resolution = ScheduledTaskEngine.ResolveTargets(task, new List<ServerConnection>());
            Assert.Empty(resolution.Targets);
            Assert.Equal(new[] { ServerA }, resolution.UnownedServers);
            var row = Assert.Single(ScheduledTaskEngine.BuildUnownedSkips(task, resolution, DateTime.UtcNow));
            Assert.Equal(ServerA, row.ServerName);
        }

        [Fact]
        public void NoEnabledConnections_ChosenTask_EveryMemberIsUnownedAndRefused()
        {
            var task = Chosen(ServerA, ServerB);
            var resolution = ScheduledTaskEngine.ResolveTargets(task, new List<ServerConnection>());
            Assert.Empty(resolution.Targets);
            Assert.Equal(new[] { ServerA, ServerB }, resolution.UnownedServers);
            Assert.Equal(2, ScheduledTaskEngine.BuildUnownedSkips(task, resolution, DateTime.UtcNow).Count);
        }

        [Fact]
        public void NoEnabledConnections_AllTask_YieldsNoTargetsAndNoSkip()
        {
            var task = Task(null);
            var resolution = ScheduledTaskEngine.ResolveTargets(task, new List<ServerConnection>());
            Assert.Empty(resolution.Targets);
            Assert.Empty(resolution.UnownedServers);
            Assert.Empty(ScheduledTaskEngine.BuildUnownedSkips(task, resolution, DateTime.UtcNow));
        }

        [Fact]
        public void SameServerDeclaredByTwoConnections_StillYieldsOneTarget()
        {
            var firstOwner = Conn(ServerA);
            var duplicate = Conn(ServerA);
            var connections = new List<ServerConnection> { firstOwner, duplicate };

            var resolution = ScheduledTaskEngine.ResolveTargets(Task(ServerA), connections);

            // A duplicate configuration is not a reason to assess the same host twice.
            Assert.Single(resolution.Targets);
            Assert.Same(firstOwner, resolution.Targets[0].Connection);
        }

        // ── the live case: task pinned to ".", connection 1 declares "." ──

        [Fact]
        public void LiveShapedConfig_PinnedDot_ResolvesToTheConnectionThatDeclaresIt()
        {
            var dotConn = Conn(".");
            var connections = new List<ServerConnection> { dotConn, Conn(@".\OLD2017,56510"), Conn(@".\NEW2022,50644") };

            var resolution = ScheduledTaskEngine.ResolveTargets(Task("."), connections);

            Assert.Single(resolution.Targets);
            Assert.Same(dotConn, resolution.Targets[0].Connection);
            Assert.Equal(".", resolution.Targets[0].ServerName);
            Assert.Empty(resolution.UnownedServers);
        }

        // ── alias policy ────────────────────────────────────────────────

        [Theory]
        [InlineData(".", "localhost")]
        [InlineData(".", "(local)")]
        [InlineData(".", "127.0.0.1")]
        [InlineData("LOCALHOST", ".")]
        [InlineData(@".\OLD2017", @"localhost\OLD2017")]
        [InlineData(@"localhost\OLD2017,56510", @".\OLD2017,56510")]
        [InlineData(@"SRVA\INST", @"srva\inst")]
        public void IsSameServer_TreatsLocalHostAliasesAsOneServer(string declared, string pinned)
        {
            Assert.True(ScheduledTaskEngine.IsSameServer(declared, pinned));
        }

        [Fact]
        public void IsSameServer_MachineNameIsAnAliasForDot()
        {
            var machine = Environment.MachineName;
            Assert.True(ScheduledTaskEngine.IsSameServer(machine, "."));
            Assert.True(ScheduledTaskEngine.IsSameServer($@"{machine}\OLD2017", @".\OLD2017"));
        }

        [Theory]
        [InlineData("SRVA", @"SRVA\INST")]          // a bare host is NOT the named instance on it
        [InlineData(@"SRVA\INST1", @"SRVA\INST2")]  // different instances on one host
        [InlineData(".", @".\OLD2017")]             // default instance is not the named instance
        [InlineData(@".\OLD2017", @".\OLD2017,56510")] // port is significant
        [InlineData("SRVA", "SRVB")]
        [InlineData(".", "")]
        [InlineData("", ".")]
        public void IsSameServer_KeepsInstanceAndPortSignificant(string declared, string pinned)
        {
            Assert.False(ScheduledTaskEngine.IsSameServer(declared, pinned));
        }

        [Fact]
        public void ResolvedTarget_UsesTheOwningConnectionsDeclaredAddress_SoThePortSurvives()
        {
            // The declared form carries the port the connection actually dials; the pinned alias
            // may not. Everything else in the estate keys results on the declared address.
            var owner = Conn(@".\OLD2017,56510");
            var connections = new List<ServerConnection> { Conn(ServerB), owner };
            var task = Task($@"{Environment.MachineName}\OLD2017,56510");

            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);

            Assert.Single(resolution.Targets);
            Assert.Same(owner, resolution.Targets[0].Connection);
            Assert.Equal(@".\OLD2017,56510", resolution.Targets[0].ServerName);
            Assert.Empty(resolution.UnownedServers);
        }

        // ── 4f: the Report task path (ExecuteReportTaskAsync) now derives its distinct,
        // estate-wide server list from ResolveTargets, the same alias policy every other task
        // type already runs through. ExecuteReportTaskAsync is private, so these tests pin the
        // resolution logic it now shares rather than the method itself. ──────────────────────

        /// <summary>The exact transform ExecuteReportTaskAsync applies to a TargetResolution to
        /// get its distinct, estate-wide server list (ScheduledTaskEngine.cs).</summary>
        private static List<string> ReportPathServers(ScheduledTaskEngine.TargetResolution resolution) =>
            resolution.Targets
                .Select(t => t.ServerName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();

        [Fact]
        public void ReportTask_AliasPinned_ResolvesTheSameTargetAsAnAssessmentTask()
        {
            // Before 4f, the Report path exact-matched task.ServerName against each connection's
            // declared address and had no alias tier at all — an alias-pinned Report task
            // (machine-name pin against a "." connection, or vice versa) matched nothing and
            // silently rendered a report over zero servers, while an Assessment task pinned the
            // same way resolved fine. Both task types now call ResolveTargets, so they must agree.
            var owner = Conn(@".\OLD2017,56510");
            var connections = new List<ServerConnection> { Conn(ServerB), owner };
            var pinned = $@"{Environment.MachineName}\OLD2017,56510"; // alias for .\OLD2017,56510

            var assessmentTargets = ScheduledTaskEngine.ResolveTargets(
                new ScheduledTaskDefinition { Id = "t1", Name = "Nightly assessment", Targets = TaskTargets.One(pinned), TaskType = TaskType.Assessment },
                connections).Targets.Select(t => t.ServerName).ToList();

            var reportResolution = ScheduledTaskEngine.ResolveTargets(
                new ScheduledTaskDefinition { Id = "t2", Name = "Nightly report", Targets = TaskTargets.One(pinned), TaskType = TaskType.Report },
                connections);

            Assert.Equal(assessmentTargets, ReportPathServers(reportResolution));
            Assert.Equal(new[] { @".\OLD2017,56510" }, ReportPathServers(reportResolution));
            Assert.Empty(reportResolution.UnownedServers);
        }

        [Fact]
        public void ReportTask_ResolutionWithNoDeclaredServers_YieldsZeroTargets()
        {
            // The exact scenario ExecuteReportTaskAsync's zero-target guard exists for:
            // ResolveTargets itself returns nothing to report over (every enabled connection
            // declares no servers). A PINNED report task with no owner also yields zero targets
            // (lane sweep2-sec1), and it is skipped and recorded BEFORE this guard; only the
            // unpinned, nothing-configured case reaches the guard itself.
            var connections = new List<ServerConnection> { Conn("") };

            var resolution = ScheduledTaskEngine.ResolveTargets(Task(null), connections);

            Assert.Empty(ReportPathServers(resolution));
        }

        // ── reports-r1-09: the unattended report named servers it never measured ──────────────
        //
        // ResolveTargets applies no seat filter, and CheckExecutionService.GetResults returns an
        // EMPTY list for an instance the licence does not cover. So the scope line was stamped from
        // the full target list while the findings came only from servers that produced rows.
        // Measured at the seam before the fix, with a one-seat register over three targets: "Estate
        // Report Executive Briefing 3 servers · SRV1, SRV2, SRV3  0% Passed  0 of 1 checks passed" —
        // the words "excluded" and "licence" appeared nowhere. GetResults' own contract
        // (CheckExecutionService) says callers that list servers must surface GetExcludedServers();
        // the CLI was the only consumer that did.
        //
        // The full ExecuteReportTaskAsync chain needs the whole scheduler DI, so these pin the
        // sentence the report now carries — AssessmentMeta.CoverageNote, which the Executive
        // Briefing prints on the cover beside the pass-rate donut and again on the summary page.

        [Fact]
        public void CoverageNote_NamesLicenceExcludedTargets_AndSaysNothingWasAssessedOnThem()
        {
            var note = ScheduledTaskEngine.BuildReportCoverageNote(
                targetCount: 3, contributedCount: 1,
                licenceExcluded: new[] { "SRV2", "SRV3" },
                noResults: Array.Empty<string>());

            Assert.Contains("1 of 3 target servers", note);
            Assert.Contains("Not covered by your licence", note);
            Assert.Contains("SRV2, SRV3", note);
            Assert.Contains("nothing was assessed on them", note);
        }

        [Fact]
        public void CoverageNote_SeparatesAnUnauditedServerFromAnUnlicensedOne()
        {
            // Two different facts about why a named server contributed nothing. A client reading a
            // scope line deserves to know which one applies to which server.
            var note = ScheduledTaskEngine.BuildReportCoverageNote(
                targetCount: 3, contributedCount: 1,
                licenceExcluded: new[] { "SRV2" },
                noResults: new[] { "SRV3" });

            Assert.Contains("Not covered by your licence, so nothing was assessed on them: SRV2.", note);
            Assert.Contains("No cached check results, so nothing was assessed on them: SRV3.", note);
        }

        [Fact]
        public void CoverageNote_IsEmpty_WhenEveryTargetContributed()
        {
            // An unaffected report renders exactly as it always has: no note, no new line on the cover.
            Assert.Equal(string.Empty, ScheduledTaskEngine.BuildReportCoverageNote(
                targetCount: 2, contributedCount: 2,
                licenceExcluded: Array.Empty<string>(), noResults: Array.Empty<string>()));
        }

        [Fact]
        public void CoverageNote_CountsTheRemainder_RatherThanDroppingNamesSilently()
        {
            var many = Enumerable.Range(1, 9).Select(i => $"SRV{i}").ToArray();

            var note = ScheduledTaskEngine.BuildReportCoverageNote(
                targetCount: 10, contributedCount: 1,
                licenceExcluded: many, noResults: Array.Empty<string>());

            Assert.Contains("SRV1, SRV2, SRV3, SRV4, SRV5, SRV6 and 3 more", note);
        }

        // ── reports-r1-09, fix round: ONE label for the measured scope ────────────────────────
        //
        // The first fix moved the cover subtitle onto the contributed set and left the page footer,
        // the delivered file name and the client email subject stamped from the target count. One
        // delivery therefore said "SRV1" on its cover, "3 servers" on every page footer, arrived as
        // ExecutiveBriefing_3_servers_….pdf, and was announced by an email subject reading
        // "SQLTriage Estate Report — 3 servers" with no coverage note in it at all.

        [Fact]
        public void ScopeLabel_NamesTheMeasuredSet_NotTheTargetCount()
        {
            Assert.Equal("SRV1", ScheduledTaskEngine.ScopeLabel(new[] { "SRV1" }, targetCount: 3));
            Assert.Equal("2 servers", ScheduledTaskEngine.ScopeLabel(new[] { "SRV1", "SRV2" }, targetCount: 5));
        }

        [Fact]
        public void ScopeLabel_WhenNothingWasMeasured_SaysSo_RatherThanNamingTheTargets()
        {
            // The fallback this replaces was `contributed.Count > 0 ? contributed : servers`, which
            // reinstated the exact over-claim the finding is about whenever nothing contributed.
            var label = ScheduledTaskEngine.ScopeLabel(Array.Empty<string>(), targetCount: 3);

            Assert.Equal("0 of 3 servers measured", label);
            Assert.DoesNotContain("SRV", label);

            var subtitle = ScheduledTaskEngine.ScopeSubtitle(Array.Empty<string>(), targetCount: 3);
            Assert.Equal("No data from any of the 3 target servers", subtitle);
        }

        [Fact]
        public void ScopeSubtitle_CountsTheRemainder_RatherThanDroppingNamesSilently()
        {
            var many = Enumerable.Range(1, 9).Select(i => $"SRV{i}").ToArray();

            var subtitle = ScheduledTaskEngine.ScopeSubtitle(many, targetCount: 9);

            Assert.StartsWith("9 servers · ", subtitle);
            Assert.Contains("and 3 more", subtitle);
        }

        /// <summary>
        /// ⚠ A LINT, NOT A BOUNDARY — it matches text in one method's source. ExecuteReportTaskAsync
        /// is private and its chain needs the whole scheduler DI, so the four label consumers cannot
        /// be driven from here; what CAN be checked is that they all read the one variable the
        /// measured set is assigned to. A rewrite that renames things and keeps the drift passes
        /// this, exactly as ExecutiveHealthScoreReaderLintTests says of itself. It is here because
        /// the drift it catches is a one-word edit and nothing else in the suite would see it.
        /// </summary>
        [Fact]
        public void ScheduledReportLabels_AllComeFromTheMeasuredScope_SourceLint()
        {
            var source = File.ReadAllText(Path.Combine(RepoRoot(), "Data", "Services", "ScheduledTaskEngine.cs"));
            var start = source.IndexOf("private async Task ExecuteReportTaskAsync", StringComparison.Ordinal);
            Assert.True(start > 0, "ExecuteReportTaskAsync was renamed; re-point this lint");
            var end = source.IndexOf("internal static string BuildReportCoverageNote", start, StringComparison.Ordinal);
            Assert.True(end > start, "the method's end marker moved; re-point this lint");
            var body = source[start..end];

            // The measured set is what the label is built from…
            Assert.Contains("scopeLabel = ScopeLabel(contributed, servers.Count);", body);
            // …and every delivered label reads that variable rather than re-deriving from targets.
            Assert.Contains("FooterMeta   = $\"SQLTriage — Executive Briefing — {scopeLabel}", body);
            Assert.Contains("SaveToReportsFolder(pdf, scopeLabel", body);
            Assert.Contains("var subject = $\"SQLTriage Estate Report — {scopeLabel}", body);
            // …and the email carries the coverage note, which its subject line has no room for.
            Assert.Contains("HtmlEncode(coverageNote)", body);

            // The positive control: the pre-fix form is gone from this method entirely.
            Assert.DoesNotContain("servers.Count == 1 ? servers[0] : $\"{servers.Count} servers\"", body);
            Assert.DoesNotContain("contributed.Count > 0 ? contributed : servers", body);
        }

        // ── lane sched-multi-target (2026-09-25): a CHOSEN SET of servers ─────────────────────────
        //
        // I-2: the credential boundary holds PER MEMBER. Each chosen server runs only through the
        // first enabled connection that declares it; a member no enabled connection declares is
        // refused, never paired with another connection's login, and the refusal is loud.

        [Fact]
        public void ChosenSet_EachMemberRunsThroughItsOwnOwner_InTheChosenOrder()
        {
            var a = Conn(ServerA);
            var b = Conn(ServerB);
            var connections = new List<ServerConnection> { a, b, Conn(ServerC) };

            var resolution = ScheduledTaskEngine.ResolveTargets(Chosen(ServerA, ServerB), connections);

            Assert.Equal(new[] { ServerA, ServerB }, resolution.Targets.Select(t => t.ServerName).ToArray());
            Assert.Same(a, resolution.Targets[0].Connection);
            Assert.Same(b, resolution.Targets[1].Connection);
            Assert.Empty(resolution.UnownedServers);
        }

        [Fact]
        public void ChosenSet_OrderIsTheChosenOrder_NotTheConnectionOrder()
        {
            var a = Conn(ServerA);
            var b = Conn(ServerB);
            var connections = new List<ServerConnection> { Conn(ServerC), b, a };

            var resolution = ScheduledTaskEngine.ResolveTargets(Chosen(ServerA, ServerB), connections);

            Assert.Equal(new[] { ServerA, ServerB }, resolution.Targets.Select(t => t.ServerName).ToArray());
            Assert.Same(a, resolution.Targets[0].Connection);
            Assert.Same(b, resolution.Targets[1].Connection);
        }

        [Fact]
        public void ChosenSet_AnUnownedMemberIsRefused_TheOwnedOneStillRuns_AndNoLoginCrossesOver()
        {
            var a = Conn(ServerA);
            a.UseWindowsAuthentication = false;
            a.Username = "a_connections_login";
            var connections = new List<ServerConnection> { a, Conn(ServerB), Conn(ServerC) };
            var task = Chosen(ServerA, Ghost);

            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);

            var target = Assert.Single(resolution.Targets);
            Assert.Same(a, target.Connection);
            Assert.Equal(ServerA, target.ServerName);
            Assert.Equal(new[] { Ghost }, resolution.UnownedServers);
            // No connection is ever paired with the ghost's name.
            Assert.DoesNotContain(resolution.Targets, t => ScheduledTaskEngine.IsSameServer(t.ServerName, Ghost));

            var row = Assert.Single(ScheduledTaskEngine.BuildUnownedSkips(task, resolution, DateTime.UtcNow));
            Assert.Equal(Ghost, row.ServerName);
            Assert.Equal(ScheduledRunVerdict.Warning, row.Status);
            // F3 (fix round 1): a CHOSEN member's row says "untick it in the task", like its log line;
            // a multi-server task has no single server to change. Pinned as a LITERAL so swapping the
            // two endings in UnownedPinSkipMessage goes red here and in the One-task pin above.
            Assert.Equal(
                "Skipped: " + Ghost + " is not in any enabled saved connection, so no login may be sent to it. "
                + "Add it as a saved connection first, or untick it in the task.",
                row.ErrorMessage);
        }

        [Fact]
        public void ChosenSet_EveryMemberUnowned_ZeroTargets_OneSkipRowEach()
        {
            var connections = new List<ServerConnection> { Conn(ServerA), Conn(ServerB) };
            var task = Chosen(Ghost, Ghost2);

            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);

            Assert.Empty(resolution.Targets);
            Assert.Equal(new[] { Ghost, Ghost2 }, resolution.UnownedServers);
            Assert.Equal(new[] { Ghost, Ghost2 },
                ScheduledTaskEngine.BuildUnownedSkips(task, resolution, DateTime.UtcNow).Select(r => r.ServerName).ToArray());
        }

        [Fact]
        public void ChosenSet_TwoAliasFormsOfOneServer_YieldOneTarget()
        {
            var owner = Conn($@"{Environment.MachineName}\OLD2017");
            var connections = new List<ServerConnection> { Conn(ServerB), owner };
            var task = Chosen(@".\OLD2017", $@"{Environment.MachineName}\OLD2017");

            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);

            var target = Assert.Single(resolution.Targets);
            Assert.Same(owner, target.Connection);
            Assert.Equal($@"{Environment.MachineName}\OLD2017", target.ServerName);
            Assert.Empty(resolution.UnownedServers);
        }

        [Fact]
        public void ChosenSet_Empty_ZeroTargets_NoConnectionPaired_OneNoServersChosenRow()
        {
            var connections = new List<ServerConnection> { Conn(ServerA), Conn(ServerB), Conn(ServerC) };
            var task = Chosen();

            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);

            Assert.Empty(resolution.Targets);
            var row = Assert.Single(ScheduledTaskEngine.BuildUnownedSkips(task, resolution, DateTime.UtcNow));
            Assert.Equal("(no servers chosen)", row.ServerName);
            Assert.Equal(ScheduledRunVerdict.Warning, row.Status);
            Assert.Equal(
                "Skipped: this task has no chosen servers. Its server list was probably removed when an older "
                + "SQLTriage version saved the file. Edit the task and choose its servers.",
                row.ErrorMessage);
        }

        [Fact]
        public void TaskCovers_All_CoversEveryServer_Chosen_CoversItsMembersAndTheirAliasesOnly()
        {
            Assert.True(ScheduledTaskEngine.TaskCovers(Task(null), ServerA));
            Assert.True(ScheduledTaskEngine.TaskCovers(Task(null), "anything"));

            var chosen = Chosen(@".\OLD2017", ServerB);
            Assert.True(ScheduledTaskEngine.TaskCovers(chosen, $@"{Environment.MachineName}\OLD2017"));   // alias
            Assert.True(ScheduledTaskEngine.TaskCovers(chosen, @"srvb\inst"));                          // case
            Assert.False(ScheduledTaskEngine.TaskCovers(chosen, ServerA));
            Assert.False(ScheduledTaskEngine.TaskCovers(chosen, @".\OLD2017,56510"));                   // port significant
            Assert.False(ScheduledTaskEngine.TaskCovers(Chosen(), ServerA));
        }

        [Fact]
        public void ReportTask_ChosenWithAGhost_RowNamesOnlyTheResolvedServer_PlusTheGhostsRefusalRow()
        {
            var connections = new List<ServerConnection> { Conn(ServerA), Conn(ServerB) };
            var task = Chosen(ServerA, Ghost);
            task.TaskType = TaskType.Report;

            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);
            var servers = ReportPathServers(resolution);

            Assert.Equal(ServerA, ScheduledTaskEngine.ReportRunLabel(task, servers));
            var row = Assert.Single(ScheduledTaskEngine.BuildUnownedSkips(task, resolution, DateTime.UtcNow));
            Assert.Equal(Ghost, row.ServerName);

            // Two resolved servers: the capped name list, never "All Servers" (that is the All label).
            var two = Chosen(ServerA, ServerB);
            two.TaskType = TaskType.Report;
            Assert.Equal($"{ServerA}, {ServerB}",
                ScheduledTaskEngine.ReportRunLabel(two, ReportPathServers(ScheduledTaskEngine.ResolveTargets(two, connections))));
            // An All task keeps today's label.
            Assert.Equal("All Servers", ScheduledTaskEngine.ReportRunLabel(Task(null), new[] { ServerA, ServerB }));
        }

        [Theory]
        [InlineData(TaskType.Report)]
        [InlineData(TaskType.Assessment)]
        public async System.Threading.Tasks.Task ChosenTask_WithNothingOwned_NeverRunsTheOwnedPath_SoNeverReachesTheReportZeroTargetGuard(TaskType type)
        {
            var connections = new List<ServerConnection> { Conn(ServerA) };
            foreach (var task in new[] { Chosen(Ghost), Chosen() })
            {
                task.TaskType = type;
                var ran = false;
                var recorded = new List<ScheduledTaskExecution>();

                await ScheduledTaskEngine.RunThenRecordRefusalsAsync(
                    task, ScheduledTaskEngine.ResolveTargets(task, connections),
                    () => { ran = true; return System.Threading.Tasks.Task.CompletedTask; },
                    recorded.Add, () => DateTime.UtcNow);

                Assert.False(ran, $"{task.Targets}: the owned path (and with it the Report zero-target guard) ran");
                Assert.Single(recorded);
            }

            // Control: an All task with nothing declared DOES run the owned path (that is where the
            // Report zero-target guard lives), and records no refusal.
            var all = Task(null);
            all.TaskType = type;
            var allRan = false;
            var allRecorded = new List<ScheduledTaskExecution>();
            await ScheduledTaskEngine.RunThenRecordRefusalsAsync(
                all, ScheduledTaskEngine.ResolveTargets(all, new List<ServerConnection> { Conn("") }),
                () => { allRan = true; return System.Threading.Tasks.Task.CompletedTask; },
                allRecorded.Add, () => DateTime.UtcNow);
            Assert.True(allRan);
            Assert.Empty(allRecorded);
        }

        /// <summary>
        /// I-7 (SCHED-D3 = B): the task list's Status column is <c>GetLastExecution</c>, the newest row
        /// by stored <c>started_at</c> VALUE (<c>ORDER BY started_at DESC LIMIT 1</c> over
        /// <c>StartedAt.ToString("o")</c>). So a refused member's row must be newer than every row the
        /// fan-out wrote, or a later success hides the skip. Driven through the engine's own run seam
        /// with a fake history (a list plus that ordering) and a clock that ticks on every read; the
        /// real history service is a SQLite file beside the test binary and has no seam.
        /// </summary>
        [Fact]
        public async System.Threading.Tasks.Task ChosenSet_RefusalRowIsNewerThanEveryExecutedRow_SoItIsTheLastExecution()
        {
            var connections = new List<ServerConnection> { Conn(ServerA), Conn(ServerB) };
            var task = Chosen(ServerA, Ghost, ServerB);
            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);
            var history = new List<ScheduledTaskExecution>();
            var clock = new DateTime(2026, 9, 25, 2, 0, 0, DateTimeKind.Utc);
            DateTime Tick() => clock = clock.AddSeconds(1);

            await ScheduledTaskEngine.RunThenRecordRefusalsAsync(
                task, resolution,
                () =>
                {
                    // The fan-out: one Success row per owned target, stamped when it starts, as
                    // ExecuteOnServerAsync does.
                    foreach (var t in resolution.Targets)
                        history.Add(new ScheduledTaskExecution
                        {
                            TaskId = task.Id, TaskName = task.Name, ServerName = t.ServerName,
                            Status = "Success", StartedAt = Tick(),
                        });
                    return System.Threading.Tasks.Task.CompletedTask;
                },
                history.Add,
                Tick);

            // ScheduledTaskHistoryService.GetLastExecution, emulated on the stored form.
            var last = history
                .Where(e => e.TaskId == task.Id)
                .OrderByDescending(e => e.StartedAt.ToString("o"), StringComparer.Ordinal)
                .First();

            Assert.Equal(Ghost, last.ServerName);
            Assert.Equal(ScheduledRunVerdict.Warning, last.Status);
            var executed = history.Where(e => e.Status == "Success").ToList();
            Assert.Equal(2, executed.Count);
            Assert.All(executed, e => Assert.True(last.StartedAt > e.StartedAt,
                $"refusal row {last.StartedAt:o} is not newer than executed row {e.ServerName} {e.StartedAt:o}"));
        }

        private const string Ghost = @"GHOST\NOT-CONFIGURED";
        private const string Ghost2 = @"GHOST2\NOT-CONFIGURED";

        // The one shared anchor (SQLTriage.sln), which throws naming where it looked when there is no
        // source tree. Guarded by ShippedConfigResolutionCensusTests.Every_ReadRepoFile_helper_anchors_on_the_repo_root.
        private static string RepoRoot() => RawPassedScan.RepoRoot().FullName;
    }
}
