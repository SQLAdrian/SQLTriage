/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// A census of every ROUTABLE page and whether it has an authorization gate at all.
    ///
    /// <para><b>Why this exists.</b> The original <c>RbacService.HasPermission(</c> scan in
    /// <c>RbacServerModeLockoutTests</c> (retired 2026-08-17 with the method it policed, which is now
    /// <c>private</c>) asked one question — "does this file call the static
    /// <c>RbacService.HasPermission</c>?" — and a file with NO gate whatsoever answers no. It was therefore structurally blind to
    /// <c>Pages/Onboarding.razor</c>, the one page that can MINT THE FIRST ADMIN, which shipped
    /// with zero authorization checks and was exercised from a LAN address on 2026-08-01. So the
    /// scan was widened: enumerate the routes, and require each one to have a gate or be named on
    /// a reviewed list.</para>
    ///
    /// <para><b>What the round-2 version of this file got wrong, and why it mattered.</b> It
    /// described <see cref="ReadOnlySurfaces"/> as pages "whose content is covered by the view
    /// permissions every role has" and claimed the list had been "Reviewed 2026-08-01 … by the
    /// mutating calls each file makes". Neither statement was true. Re-deriving the list on
    /// 2026-08-02 — mechanically, by extracting every <c>Receiver.MutatingVerb(</c> call out of
    /// each listed file and reading the hits — found FIVE pages on the read-only list that write
    /// to a connected server, to this install's server catalogue, or to a stored credential:</para>
    /// <list type="bullet">
    /// <item><c>Pages/AgentJobGuard.razor</c> — <c>RemediationRunner.ApplyAsync</c>, the same call
    ///   that put <c>AgentJobSync</c> on the DEBT REGISTER two entries away. Named by the gate.</item>
    /// <item><c>Pages/AgentJobTimeline.razor</c> — <c>JobControl.Start/Stop/Enable/DisableJobAsync</c>,
    ///   i.e. starting and stopping SQL Agent jobs on a client's production server.</item>
    /// <item><c>Pages/XEvents.razor</c> — <c>XEventSvc.Create/Start/Stop/DropSessionAsync</c>,
    ///   Extended Events DDL on a connected server.</item>
    /// <item><c>Pages/EnvironmentView.razor</c> — <c>ConnectionManager.AddConnection</c>, writing
    ///   discovered instances (with credentials carried over) into this install's catalogue.</item>
    /// <item><c>Pages/Portal/PortalStatus.razor</c> — <c>PortalPublishRunner.SaveIntakeSas</c>,
    ///   writing the portal INTAKE CREDENTIAL.</item>
    /// </list>
    /// <para>A test whose allow-list carries a false justification is worse than no test: it
    /// launders the gap as reviewed. All five now carry gates (the first at page level, the rest at
    /// handler level, because their read surfaces are legitimately open to every role) and the
    /// wording below says only what was actually checked.</para>
    ///
    /// <para><b>What the lists mean, precisely.</b> Being on a list is A STATEMENT THAT SOMEONE
    /// LOOKED, and nothing more. <see cref="ReadOnlySurfaces"/> holds pages for which the
    /// mechanical mutating-call scan described above returned no call that changes state OUTSIDE
    /// this process — no write to a connected SQL Server, no write to persisted app configuration
    /// or credentials, no upload. It does NOT mean the page was read line by line, and it does not
    /// mean the page discloses nothing. <see cref="UngatedWriteSurfaces"/> is a DEBT REGISTER, not
    /// an approval: those pages can change something and still have no gate. Reviewed 2026-08-02.</para>
    ///
    /// <para><b>What round 4 changed here, 2026-08-02.</b> Round 3's scan could not see the verb
    /// <c>Run</c>. <c>Pages/Governance.razor</c> therefore sat on the READ-ONLY list while calling
    /// <c>QuickCheckRunner.RunAsync</c>, and a round-4 gate drove that call from a LAN origin with
    /// no credentials — the host logged "QuickCheck starting on tcp:localhost,56510". Adding
    /// Run|Start|Stop to the net cost three entries in total; all three (Governance, Benchmark,
    /// PerformanceTrends) were real, and all three are gated now. The <c>Process</c> receiver was
    /// also removed from the benign list, because round 4's B1 showed that
    /// <c>Process.Start(UseShellExecute)</c> on a local file is process creation on the host and an
    /// unauthenticated LAN caller reached it. THE LESSON, THIRD TIME OF ASKING: this scan's false
    /// negatives have cost five ungated write surfaces, then three, and every one of them was
    /// hiding behind a NARROWING — a verb left out, a receiver excused. Widen the net and handle
    /// the noise by name.</para>
    ///
    /// <para><b>What round 6 changed here, 2026-08-10.</b> The known weakness this file had been
    /// STATING and then leaning on — <see cref="RoutablePage.HasGate"/> is file-level, so one gated
    /// handler hides N ungated ones — is closed by a PER-HANDLER census beside the file-level one
    /// (see <see cref="EveryMutatingHandlerIsGatedOrRegistered"/>). It found six on
    /// <c>Pages/Alerts.razor</c> (seven after round 7 widened the verb net, below), a page that
    /// passes the file-level census because two OTHER
    /// handlers call <c>IsAuthorized("acknowledge_alerts")</c>: three of the six create and start
    /// Extended Events sessions on a connected server, the same call class that put
    /// <c>Pages/XEvents.razor</c> behind a gate in round 3. They are REGISTERED, not gated, and
    /// <see cref="HandlersRegisteredUngated"/> says why each one is still open. FOURTH TIME OF
    /// ASKING, and the same lesson in a new dimension: the previous three rounds widened the net
    /// horizontally (more verbs, fewer excused receivers) while the GRANULARITY stayed wrong.</para>
    ///
    /// <para><b>What round 7 changed here, the same day.</b> Round 6's per-handler census was
    /// verified by exercise and failed on three counts, every one of them this file's own recurring
    /// defect: a narrowing that makes the instrument report LESS.</para>
    /// <list type="number">
    /// <item>BINDING SYNTAX. <see cref="EventBinding"/> named only the nine <c>@on*</c> attributes,
    ///   so real ungated mutating handlers reached through component EventCallback parameters on
    ///   <c>Pages/QuickCheck.razor</c> were never enumerated. They write this install's persisted
    ///   report-section definitions for /audit, and they are on the register below.</item>
    /// <item>DECLARATION RESOLUTION. <see cref="MemberBody"/> took the first brace-matching
    ///   occurrence of a name, which for a lambda binding is the CALL SITE in the markup, so the
    ///   handler's "body" was markup and its mutating calls vanished. It now requires a declaration
    ///   site.</item>
    /// <item>VOCABULARY, again. The net had no "Evaluate", so <c>Engine.EvaluateAllAsync</c> behind
    ///   Alerts' ungated Run Now button was invisible: a SEVENTH handler on the page round 6 both
    ///   scanned AND audited by hand, because a hand audit that trusts the instrument inherits the
    ///   instrument's blind spot.</item>
    /// </list>
    /// <para>Round 6's stated limits claimed "Both directions of error therefore point at MORE
    /// review, not less." All three of those pointed at less. FIFTH TIME OF ASKING.</para>
    ///
    /// <para><b>What round 8 changed here, 2026-08-10.</b> Two things, and only one of them was the
    /// instrument.</para>
    /// <list type="number">
    /// <item>THE RULING. The owner ruled on what rounds 6 and 7 both wrote down as "needs a permission
    ///   ruling" and then left open: gate them. Nineteen of the twenty handlers discharged carry a
    ///   permission this tree already used for the same call class, and the choice is pinned per
    ///   handler in <see cref="RoundEightGatedHandlers"/> so a later re-gate onto a weaker
    ///   permission fails rather than reads as still-discharged. ONE entry stays on
    ///   <see cref="HandlersRegisteredUngated"/>, and the reason is written there rather than
    ///   implied by its absence.</item>
    /// <item>THE NET, AGAIN, ON BOTH AXES ROUND 7 HAD ALREADY WIDENED. Round 7 disclosed two verbs
    ///   it could not see (Move, Accept) and registered around them. Adding those plus Update, Set
    ///   and Assign surfaced SEVEN more ungated mutating handlers, and adding <c>@bind:after</c> to
    ///   <see cref="EventBinding"/> surfaced an eighth - <c>Pages/Alerts.razor::SaveGlobalDefaults</c>,
    ///   which persists the retention policy that decides when alert history is deleted, on a page
    ///   this census had already produced seven findings for. SIXTH TIME OF ASKING, and this time
    ///   both blind spots had been DISCLOSED IN WRITING by the previous round: a stated limit is
    ///   not a closed one.</item>
    /// </list>
    ///
    /// <para><b>What round 9 changed here, 2026-08-10, and what it did NOT.</b> Verification of
    /// round 8 found two things this file was blind to, and only one of them is closed.</para>
    /// <list type="number">
    /// <item>BINDING MECHANISM, not binding syntax. Every previous round widened
    ///   <see cref="EventBinding"/> and stayed inside markup. A handler subscribed in C#
    ///   (<c>ShortcutSvc.OnExportCsvRequested += Handler;</c>) has no attribute form at all, so it
    ///   was never ENUMERATED and therefore never asked whether it was gated. Proved by planting an
    ///   ungated handler calling the same <c>ReportPageCfg.DeleteSection</c> as a markup-bound
    ///   control: the markup twin was named, the subscribed one went 57/57 green. That is upstream
    ///   of the verb net, so no widening of <see cref="ActingVerbs"/> could ever have reached it.
    ///   CLOSED by <see cref="HandlerSubscription"/>, which enumerated the real shortcut handlers
    ///   this tree had (they went with Ctrl+R/P/E in lane ui-kill-and-shortcuts, 2026-09-23; the
    ///   specimen in MutationFive keeps the shape seen). SEVENTH TIME OF ASKING.</item>
    /// <item>PROPERTY ASSIGNMENT. <see cref="MutatingCalls"/> is call-shaped: <c>Engine.DryRun = _dryRun;</c> on an
    ///   injected singleton is a write with process-wide effect and matches no verb, because it is not a call. It was
    ///   found in a RENDER, not by this instrument; the one live instance is gated and pinned in
    ///   <see cref="RoundEightGatedHandlers"/>. NOW SEEN (lane bundle-census-blind-spots M2, 2026-11-13) by the IL arm,
    ///   <see cref="IlWrites"/>: every setter and every non-reader method a handler reaches on a SHARED service, read
    ///   from the compiled page type, whatever it is called (<see cref="MutationEight_ToggleDryRunIsNamedWhenItsGateIsRemoved"/>
    ///   plants exactly this one). PHASE 2 (2026-11-13): the arm DECIDES <see cref="EveryMutatingHandlerIsGatedOrRegistered"/>
    ///   (<see cref="IlArmGatesTheTreeCensus"/>). What it found is gated and pinned (<see cref="CensusBlindSpotsGatedHandlers"/>),
    ///   registered with its reason (<see cref="HandlersRegisteredUngated"/>), or reviewed member by member
    ///   (<see cref="IlReviewedMembers"/>); the read-only twin carries the arm too.</item>
    /// </list>
    ///
    /// <para><b>⚠ TRIPWIRE, NOT A GUARANTEE, with ONE structural arm</b> (generation rule 2; critic C15). Which files are
    /// routable pages (<see cref="EnumerateRoutablePages"/>), which handlers exist (<see cref="EventBinding"/>,
    /// <see cref="HandlerSubscription"/>, <see cref="MemberBody"/>), which are gated (<see cref="AnyGate"/>,
    /// <see cref="GatedMembers"/>, <see cref="PageLevelGateShape"/>) and the verb net (<see cref="MutatingCalls"/>) are
    /// all read from CHARACTERS, so formatting alone can defeat them. The IL arm makes the WRITE set structural (decoded
    /// instructions resolved to members, lifetimes from the real DI registrations), and nothing else.</para>
    /// </summary>
    // Lane bundle-census-blind-spots (2026-11-13): the IL arm reads product IL, so this class is in ProductCountGuardCensusTests'
    // population; it asserts emptinesses and presences only.
    [PinsNoProductNumber("pins no number: asserts emptinesses (no uncovered handler, no stale entry) and presences; the IL "
        + "arm prints its lists")]
    public class RbacPageGateCensusTests
    {
        private readonly ITestOutputHelper _out;
        public RbacPageGateCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>
        /// Read-only surfaces: dashboards, reports and diagnostic views. The mutating-call scan
        /// (see the class note) found nothing here that writes to a server, to persisted app
        /// configuration or to a credential. Local export to disk — <c>File.WriteAllBytesAsync</c>
        /// of a PDF or CSV into the user's output folder — is treated as part of a read surface and
        /// is NOT a mutation for this list's purpose; that is a judgement, and it is written down
        /// here so the next person can disagree with it knowingly rather than assume it was never
        /// considered.
        ///
        /// <para>The <c>Process.Start</c> that opens the exported file, or its folder, USED TO BE
        /// covered by that same sentence. It is not any more: round 4 drove exactly that shape on
        /// Pages/Portal/PortalStatus from an unauthenticated LAN origin and got a real process on
        /// the host. Process creation is now scanned like any other call, and the two read-only
        /// pages that still do it are named, with their exact call, in
        /// <see cref="ReadOnlyProcessStartExceptions"/>.</para>
        /// </summary>
        private static readonly string[] ReadOnlySurfaces =
        {
            "Components/Dashboards/LiveDashboard.razor",
            "Pages/About.razor",
            "Pages/AccessSurface.razor",
            "Pages/AdvancedReporting.razor",
            // Pages/AppMetrics.razor left this list 2026-11-13 (P8): the IL arm of the twin sees ICacheHotTier.InvalidateAll / .Compact.
            "Pages/BlitzDashboard.razor",
            // Pages/BlockingForensics.razor left this list 2026-11-13 (P8): PullDeadlocksAsync records deadlock_events.
            "Pages/Bpcheck.razor",
            "Pages/CapacityPlanning.razor",
            // Pages/ChangeLedger.razor left this list 2026-08-10, moved to the debt register below:
            // the Evaluate verb made ChangeItems.EvaluateFollowUpsAsync visible, and it writes.
            // Pages/ChangedObjects.razor left this list 2026-11-13 (P8): ScanServerAsync persists the object inventory diff.
            "Pages/CheckTrend.razor",
            "Pages/Checks.razor",
            // Pages/CioDashboard.razor left this list 2026-11-13 (P8): RecordGovernanceScore inserts governance_history.
            "Pages/CodeHotspots.razor",
            "Pages/ComplianceBoard.razor",
            "Pages/ComplianceMap.razor",
            "Pages/ComplianceTree.razor",
            "Pages/Dashboard.razor",
            "Pages/DbaDashboard.razor",
            "Pages/DiskIo.razor",
            "Pages/Documentation.razor",
            // Engine Booster (lane bundle-private-tier-gating M1, 2026-10-27): a VIEW of audit results already on this
            // install, with hrefs to existing fix pages that carry their own gates. Full-private build only, and dark
            // without the Consultant licence; it calls no writer (TheReadOnlyListIsActuallyReadOnly re-scans it).
            "Pages/EngineBooster.razor",
            "Pages/Guide.razor",
            "Pages/Health.razor",
            "Pages/Index.razor",
            "Pages/IndexAnalysis.razor",
            "Pages/InstanceOverview.razor",
            "Pages/Login.razor",
            "Pages/LongQueries.razor",
            "Pages/OffboardingTrace.razor",
            "Pages/PerformanceReport.razor",
            "Pages/Pevents.razor",
            "Pages/Playbooks.razor",
            "Pages/Pmemory.razor",
            "Pages/PmemoryAnalysis.razor",
            "Pages/Pquery.razor",
            "Pages/Premium.razor",
            "Pages/QueryStore.razor",
            // Pages/ReplicationMap.razor left this list on 2026-08-05: the map now offers
            // discovered replication participants for adding, and that button is gated on
            // manage_servers (handler level, the same permission /servers uses). The page
            // itself still writes nothing — the add goes to the /servers dialog — but a page
            // with a gate does not belong on the list of ungated read-only surfaces.
            "Pages/RiskReport.razor",
            "Pages/SchedulerHealth.razor",
            "Pages/ServerComparison.razor",
            // Pages/ServerConfigDiff.razor left this list 2026-11-13 (P8): CaptureBaselineAsync inserts server_config_baselines.
            "Pages/Services.razor",
            "Pages/SessionsTimeline.razor",         // lane live-session-sampler: read-only; shows session rows to every signed-in role, as /sessions does. Step 3 (lane live-sessions-timeline-bubbles): hosts QueryPlanModal with no ConnectionId: no CREATE INDEX; its Download, Plan Explorer and Save buttons are operator exports (risk accepted by Adrian, ruling 2026-11-22-1000)
            "Pages/TestPlan.razor",
            // Lane query-centric-drilldown (2026-10-14): reads the plan cache, sys.dm_exec_requests, the per-hash
            // missing-index DMVs and the stored blocking history; every call it makes is a Get*.
            "Pages/TopQueries.razor",
            "Pages/WaitEvents.razor",
        };

        /// <summary>
        /// DEBT REGISTER — pages that can WRITE something and still have no gate. Not approved;
        /// recorded, with the exact call named so the next triage does not have to re-derive it.
        ///
        /// <para>Round 2 registered ten. Round 3 (2026-08-02) discharged all ten — see
        /// <see cref="TheRoundTwoDebtRegisterIsDischarged"/>, which pins that by name so the list
        /// cannot quietly refill with the same entries. Round 3 then registered three more; round 4
        /// discharged one of them (VulnerabilityAssessment, gated on run_scripts after a LAN caller
        /// was shown clicking Run Assessment into SqlConnection.InternalOpenAsync). The two that
        /// remain write LOCAL preferences only — a roadmap schedule, an SoD baseline path — neither
        /// reaches a connected server or a credential, and each is left registered rather than
        /// gated because choosing the right permission for them needs a decision no round so far
        /// has been asked to make.</para>
        /// </summary>
        private static readonly string[] UngatedWriteSurfaces =
        {
            "Pages/DiagnosticsRoadmap.razor",       // UserSettings.SaveRoadmapSchedule / UpdateRoadmapScheduleLastRun — authors an unattended schedule
            "Pages/SodMatrix.razor",                // SodBaselineStore.Write / UserSettings.SetSodPreferredBaselinePath — writes the SoD baseline
            // Registered 2026-08-10 by round 7's Evaluate verb, and it had been on the READ-ONLY
            // list: OnInitializedAsync calls ChangeItems.EvaluateFollowUpsAsync, which reaches
            // ChangeItemService.MarkStillFailing and persists a status transition on this install's
            // change ledger. Registered rather than gated because the write is a best-effort sweep
            // on PAGE LOAD, not a control anyone clicks, and gating the load would hide the ledger
            // itself from readers who are meant to see it. Choosing what the sweep needs is a
            // ruling; naming it here is not.
            "Pages/ChangeLedger.razor",             // ChangeItems.EvaluateFollowUpsAsync — auto-flags overdue handed-off items StillFailing
            // P8 (lane bundle-census-blind-spots, 2026-11-13): moved here from ReadOnlySurfaces when the read-only twin gained the
            // IL arm and saw each page reach a write of state every user shares. Registered, NOT gated: no round has ruled a
            // permission for any of them. Each comment names the call, read from the member's body.
            "Pages/AppMetrics.razor",               // ICacheHotTier.InvalidateAll / .Compact — clears or compacts the process-wide hot-tier MemoryCache (CacheHotTier.cs:155, :164)
            "Pages/BlockingForensics.razor",        // BlockingForensicsService.PullDeadlocksAsync — reads system_health and records each deadlock (BlockingHistoryService.RecordDeadlockAsync, INSERT OR IGNORE INTO deadlock_events)
            "Pages/ChangedObjects.razor",           // ChangedObjectsService.ScanServerAsync — DiffAndPersistAsync writes the object inventory and object_scan_meta in this install's store
            "Pages/CioDashboard.razor",             // GovernanceHistoryService.RecordGovernanceScore — INSERT INTO governance_history; also opens the PDF it wrote (Process.Start), the exception it held while read-only
            "Pages/ServerConfigDiff.razor",         // ServerConfigBaselineService.CaptureBaselineAsync — INSERT INTO server_config_baselines and server_surface_area_baselines
        };

        /// <summary>
        /// The ten entries round 2 recorded as ungated write surfaces (nine pinned now: Pages/BuildProfile.razor
        /// was later deleted outright, so there is nothing left to gate). Every one of them is gated
        /// now. Pinned by name because "the debt register shrank" is only meaningful if the
        /// specific debts are the ones that went away.
        /// </summary>
        private static readonly string[] RoundTwoDebtRegister =
        {
            "Pages/AgentJobSync.razor",
            "Pages/EditAuditScripts.razor",
            "Pages/ImportResults.razor",
            "Pages/InstallationHelper.razor",
            "Pages/Portal/PublishToPortal.razor",
            "Pages/Remediation.razor",
            "Pages/RemediationLab.razor",
            "Pages/RemediationTuner.razor",
            "Pages/ScheduledTasks.razor",
        };

        /// <summary>
        /// LAN caller in both dormant and enforced mode, plus /portal-publish — which was on round
        /// 2's debt register, was NOT among the gate's twelve, and IS routable, so it could have
        /// been closed as out of scope. The union is thirteen (twelve pinned now: the /build-profile page was later deleted outright). Pinned by ROUTE rather than by path
        /// so a file rename cannot silently drop one.
        /// </summary>
        private static readonly string[] RoundThreeGatedRoutes =
        {
            "/agent-job-guard",
            "/agent-job-sync",
            "/editauditscripts",
            "/fullaudit",
            "/import-results",
            "/installation-helper",
            "/portal-publish",
            "/remediation",
            "/remediation-lab",
            "/remediation-tuner",
            "/scheduled-tasks",
            "/servers/baseline",
        };

        /// <summary>
        /// The routes round 4 gated, pinned by ROUTE so a file rename cannot silently drop one.
        /// Two came from the round-4 brief (/portal-status, /vulnerabilityassessment, /governance);
        /// /benchmark and /performance-trends came from the WIDENED SCAN in this file and were
        /// sitting on the read-only list above at db5ec28.
        /// </summary>
        private static readonly string[] RoundFourGatedRoutes =
        {
            "/benchmark",
            "/governance",
            "/trends",             // Pages/PerformanceTrends.razor
            "/portal-status",
            "/vulnerabilityassessment",
        };

        private static IEnumerable<string> AllowListed => ReadOnlySurfaces.Concat(UngatedWriteSurfaces);

        [Fact]
        public void EveryRoutablePageHasAGateOrIsOnTheReviewedList()
        {
            var ungated = EnumerateRoutablePages()
                .Where(p => !p.HasGate)
                .Where(p => !AllowListed.Contains(p.Path, StringComparer.OrdinalIgnoreCase))
                .ToList();

            Assert.True(
                ungated.Count == 0,
                "These routable pages have NO authorization check of any kind and are not on the reviewed list. "
                + "Add a gate (AppUserState.IsAuthorized / IsAuthorizedWithBreakGlass), or add the page to "
                + "ReadOnlySurfaces / UngatedWriteSurfaces with a note saying why:\n  "
                + string.Join("\n  ", ungated.Select(p => p.Path + "  (route " + p.Route + ")")));
        }

        [Fact]
        public void TheReviewedListHasNoStaleEntries()
        {
            var pages = EnumerateRoutablePages().ToDictionary(p => p.Path, p => p, StringComparer.OrdinalIgnoreCase);

            var stale = new List<string>();
            foreach (var entry in AllowListed)
            {
                if (!pages.TryGetValue(entry, out var page))
                {
                    stale.Add(entry + " — no such routable page any more; remove the entry.");
                    continue;
                }
                if (page.HasGate)
                    stale.Add(entry + " — now HAS a gate; remove it from the ungated list.");
            }

            // An allow-list nobody prunes is an allow-list that quietly becomes the whole app.
            Assert.True(stale.Count == 0, "Stale entries:\n  " + string.Join("\n  ", stale));
        }

        /// <summary>
        /// The claim this file used to make falsely, now made as an assertion instead of a comment.
        ///
        /// <para>Every page on <see cref="ReadOnlySurfaces"/> is re-scanned for calls that change
        /// state outside this process. If one appears, this fails and names it — so the next time
        /// somebody adds an Apply button to a dashboard, the list stops being true out loud
        /// instead of quietly. This is the mechanism that would have caught AgentJobGuard,
        /// AgentJobTimeline, XEvents, EnvironmentView and PortalStatus on 2026-08-01.</para>
        ///
        /// <para>⚠ KNOWN NARROWING (2026-08-13, no current offender). ReadPageAndCodeBehind scans
        /// the .razor and its .razor.cs only. It does not follow a page into an injected service,
        /// so SQL a page reaches through one is invisible here. Pages/IndexAnalysis.razor is the
        /// first entry in that shape: its four commands moved to Data/Services/
        /// IndexAnalysisService.cs. Nothing is wrong today — the four queries were byte-compared
        /// against the page at the base commit and are identical, all SELECTs — but a write added
        /// inside that service would not be seen by the census that vouches for the page. Same
        /// shape as the house lesson "authorization audits drive controls, not routes": the
        /// instrument is blind to a category, not to a route.</para>
        /// </summary>
        /// <remarks>Twin of the IL arm (lane bundle-census-blind-spots M2, ARMED in phase 2 row P8): the hits are the text
        /// net UNION <see cref="TwinIlWrites"/>, the IL arm over the whole page type, minus <see cref="IlReviewedMembers"/>.
        /// Measured 39 hits before the rows: five pages moved to <see cref="UngatedWriteSurfaces"/>, the rest are reviewed
        /// members.</remarks>
        [Fact]
        public void TheReadOnlyListIsActuallyReadOnly()
        {
            var offenders = new List<string>();
            var root = RawPassedScan.RepoRoot();

            foreach (var entry in ReadOnlySurfaces)
            {
                var text = ReadPageAndCodeBehind(root.FullName, entry);
                if (text == null) continue; // covered by TheReviewedListHasNoStaleEntries

                var hits = MutatingCalls(text).ToList();
                foreach (var member in TwinIlWrites(entry, null))
                    if (!hits.Contains(member, StringComparer.Ordinal)) hits.Add(member);

                // A pinned exception excuses EXACTLY the calls it records, and nothing else.
                if (ReadOnlyProcessStartExceptions.TryGetValue(entry, out var allowed))
                {
                    var unexpected = hits.Except(allowed, StringComparer.Ordinal).ToList();
                    if (unexpected.Count > 0)
                        offenders.Add(entry + " → " + string.Join(", ", unexpected)
                                      + "  (this page has a PINNED exception for "
                                      + string.Join(", ", allowed) + " and nothing else)");
                    continue;
                }

                if (hits.Count > 0)
                    offenders.Add(entry + " → " + string.Join(", ", hits));
            }

            Assert.True(offenders.Count == 0,
                "These pages are on the READ-ONLY list but call something that changes state outside this "
                + "process. Either gate them (page-level, or handler-level if the read surface should stay "
                + "open to every role) and remove them from the list, or — if the call really is benign — "
                + "add the receiver to KnownBenignReceivers WITH A REASON. Do not simply move them to the "
                + "debt register: that list is for pages someone decided to leave open, not for pages "
                + "nobody looked at.\n  "
                + string.Join("\n  ", offenders));
        }

        /// <summary>
        /// The thirteen routes this round gated. Asserts the gate is present AND that the page
        /// names a permission — a gate that renders AccessDenied but calls nothing is not a gate.
        /// </summary>
        [Theory]
        [MemberData(nameof(RoundThreeRoutes))]
        public void EachRoundThreeRouteIsGated(string route)
        {
            var page = EnumerateRoutablePages().SingleOrDefault(p =>
                p.Route.Equals(route, StringComparison.OrdinalIgnoreCase));

            Assert.True(page != null, "No routable page answers " + route + " any more. If it was removed, "
                                    + "remove it from RoundThreeGatedRoutes; if it was renamed, the gate must move with it.");
            Assert.True(page!.HasGate, route + " (" + page.Path + ") lost its authorization gate.");
            Assert.True(page.Permission != null,
                route + " (" + page.Path + ") has a gate that names no permission — "
                + "IsAuthorized/IsAuthorizedWithBreakGlass must be called with the permission the page needs.");
        }

        public static IEnumerable<object[]> RoundThreeRoutes => RoundThreeGatedRoutes.Select(r => new object[] { r });

        /// <summary>Round 4's five routes: the gate is present and names a permission.</summary>
        [Theory]
        [MemberData(nameof(RoundFourRoutes))]
        public void EachRoundFourRouteIsGated(string route)
        {
            var page = EnumerateRoutablePages().SingleOrDefault(p =>
                p.Route.Equals(route, StringComparison.OrdinalIgnoreCase));

            Assert.True(page != null, "No routable page answers " + route + " any more. If it was removed, "
                                    + "remove it from RoundFourGatedRoutes; if it was renamed, the gate must move with it.");
            Assert.True(page!.HasGate, route + " (" + page.Path + ") lost its authorization gate.");
            Assert.True(page.Permission != null,
                route + " (" + page.Path + ") has a gate that names no permission.");
        }

        public static IEnumerable<object[]> RoundFourRoutes => RoundFourGatedRoutes.Select(r => new object[] { r });

        /// <summary>
        /// Routes gated when they SHIPPED, not after a probe found them open. /export-pack (Export
        /// Pack, 2026-08-09) is the first entry: it renders this machine's key directory, its pack
        /// directory and whether this install holds an export key, and its two actions write a
        /// tokenised copy of the estate's audit artefacts to disk and retire the key every prior pack
        /// is joinable under. It carries `settings`, the same permission /portal-status and
        /// /portal-publish carry, for the same reasons.
        ///
        /// <para>It is deliberately NOT on <see cref="ReadOnlySurfaces"/>. Adding it there would have
        /// been the exact move that put PortalStatus on that list for a year while it wrote the
        /// portal intake credential.</para>
        ///
        /// <para>⚠ THE KNOWN WEAKNESS THIS NOTE USED TO RESTATE — the scan is file-level, so a page
        /// with one gated handler and five ungated ones passes — is CLOSED as of 2026-08-10 by the
        /// per-handler census in this file (<see cref="EveryMutatingHandlerIsGatedOrRegistered"/>).
        /// The reason for this page's belt and braces stands regardless: its gate is at PAGE level
        /// (an unauthorized circuit renders nothing) AND at handler level (<c>CanAct</c> opens both
        /// handlers), and <see cref="Portal.ExportPackCompositionTests"/> asserts those two facts
        /// about the real source rather than inferring them from this test passing.</para>
        /// </summary>
        private static readonly string[] GatedOnArrivalRoutes =
        {
            "/export-pack",
        };

        [Theory]
        [MemberData(nameof(ArrivalRoutes))]
        public void EachRouteGatedOnArrivalIsGated(string route)
        {
            var page = EnumerateRoutablePages().SingleOrDefault(p =>
                p.Route.Equals(route, StringComparison.OrdinalIgnoreCase));

            Assert.True(page != null, "No routable page answers " + route + " any more. If it was removed, "
                                    + "remove it from GatedOnArrivalRoutes; if it was renamed, the gate must move with it.");
            Assert.True(page!.HasGate, route + " (" + page.Path + ") lost its authorization gate.");
            Assert.True(page.Permission != null,
                route + " (" + page.Path + ") has a gate that names no permission.");
        }

        public static IEnumerable<object[]> ArrivalRoutes => GatedOnArrivalRoutes.Select(r => new object[] { r });

        /// <summary>
        /// Routes REALIGNED after shipping with a gate of the wrong kind — present, so every census
        /// above was satisfied, but keyed off the wrong authority. /audit-log (2026-08-15) is the
        /// first: it gated on the static <c>RbacService.HasPermission(UserState.Role, "settings")</c>,
        /// the permission matrix alone, and so was the one settings surface that could not see this
        /// <c>UserState.IsAuthorized("settings")</c> like its peers.
        ///
        /// <para>Added because this file named /audit-log NOWHERE before today — the route was
        /// covered only by the generic <see cref="EveryRoutablePageHasAGateOrIsOnTheReviewedList"/>,
        /// which asks whether A gate exists and not which one. That generic test was green
        /// throughout, which is precisely how the wrong gate survived a fortnight of census runs.
        /// The gate's BEHAVIOUR is proved by AuditLogViewerGateTests over the real component;
        /// RbacServerModeLockoutTests.MutationTwo goes red if the static call is restored. This pin
        /// is the cheap third leg: the route still exists and still carries a permission-naming
        /// gate.</para>
        /// </summary>
        private static readonly string[] RealignedGateRoutes =
        {
            "/audit-log",
        };

        [Theory]
        [MemberData(nameof(RealignedRoutes))]
        public void EachRealignedRouteStillCarriesAPermissionNamingGate(string route)
        {
            var page = EnumerateRoutablePages().SingleOrDefault(p =>
                p.Route.Equals(route, StringComparison.OrdinalIgnoreCase));

            Assert.True(page != null, "No routable page answers " + route + " any more. If it was removed, "
                                    + "remove it from RealignedGateRoutes; if it was renamed, the gate must move with it.");
            Assert.True(page!.HasGate, route + " (" + page.Path + ") lost its authorization gate.");
            Assert.True(page.Permission != null,
                route + " (" + page.Path + ") has a gate that names no permission — a realigned gate "
                + "that stops naming its permission is the same defect wearing a different face.");
        }

        public static IEnumerable<object[]> RealignedRoutes => RealignedGateRoutes.Select(r => new object[] { r });

        /// <summary>Round 2's ten registered debts are gated, by name.</summary>
        [Fact]
        public void TheRoundTwoDebtRegisterIsDischarged()
        {
            var pages = EnumerateRoutablePages().ToDictionary(p => p.Path, p => p, StringComparer.OrdinalIgnoreCase);

            var outstanding = RoundTwoDebtRegister
                .Where(entry => !pages.TryGetValue(entry, out var page) || !page.HasGate)
                .ToList();

            Assert.True(outstanding.Count == 0,
                "Round 2 recorded these as ungated write surfaces and round 3 claimed to discharge them. "
                + "They are ungated again (or gone):\n  " + string.Join("\n  ", outstanding));
        }

        [Fact]
        public void OnboardingIsGated_ItCanMintTheFirstAdmin()
        {
            var onboarding = EnumerateRoutablePages()
                .SingleOrDefault(p => p.Path.Equals("Pages/Onboarding.razor", StringComparison.OrdinalIgnoreCase));

            Assert.NotNull(onboarding);
            Assert.True(onboarding!.HasGate, "Pages/Onboarding.razor must gate every step — it mints the first admin.");

            // The gate has to be ABOVE the step switch, or the page still opens at step 1 (where
            // OnInitialized lands it once any user exists) with Detect / Add Server live. Assert on
            // the shipped markup: the gate block must precede the first `@if (_step`.
            var text = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "Onboarding.razor"));
            var gateAt = text.IndexOf("IsAuthorizedWithBreakGlass", StringComparison.Ordinal);
            var firstStepAt = text.IndexOf("_step == 0", StringComparison.Ordinal);

            Assert.True(gateAt >= 0 && firstStepAt > gateAt,
                "The Onboarding gate must be rendered BEFORE the step switch, so its `return` covers every step.");
        }

        /// <summary>
        /// THE GUARD ON THE ONE NARROWING IN THIS FILE.
        ///
        /// <para>De-anchoring the verb match (round 5) forced a reader-prefix filter, and a
        /// reader-prefix filter is the obvious way to quietly re-anchor the net: add "Tri" and
        /// TriggerRun vanishes again. Two assertions stop that. No reader prefix may be a prefix
        /// of an acting verb, and the four calls that round 5 was blind to must still survive the
        /// whole pipeline — the ones that were four lines from the pinned set and invisible.</para>
        /// </summary>
        [Fact]
        public void ReaderPrefixesNeverHideAnActingVerbPrefix()
        {
            // THE array the net is built from, not a hand-kept copy of it. Until round 7 this test
            // held its own transcription of the verb list, so a verb added to the regex and not to
            // the copy would leave the guard measuring a vocabulary the scanner no longer uses. The
            // two agreed on 2026-08-10; they now cannot disagree.
            var verbs = ActingVerbs;

            var swallowed = (from p in ReaderPrefixes
                             from v in verbs
                             where v.StartsWith(p, StringComparison.Ordinal)
                             select p + " swallows " + v + "*").ToList();

            Assert.True(swallowed.Count == 0,
                "A reader prefix that is also the start of an acting verb re-anchors the net by the "
                + "back door — which is exactly the defect round 5 fixed:\n  "
                + string.Join("\n  ", swallowed));

            // End-to-end, through NoisyMethods and ReaderPrefixes as well as the regex.
            var probe = @"
                ShortcutSvc.TriggerRun();
                ShortcutSvc.TriggerExportPdf();
                ShortcutSvc.TriggerExportCsv();
                ShortcutSvc.TriggerCommandPalette();
                Bus.RaiseSomething();
                Hub.BroadcastToAll();
                Svc.DispatchWork();
                Svc.NotifySubscribers();
                Conn.GetEnabledConnections();
                Flags.IsSoftEnabled();
                s.TrimStart();
            ";
            var found = MutatingCalls(probe).ToList();

            foreach (var expected in new[]
                     {
                         "ShortcutSvc.TriggerRun", "ShortcutSvc.TriggerExportPdf",
                         "ShortcutSvc.TriggerExportCsv", "ShortcutSvc.TriggerCommandPalette",
                         "Bus.RaiseSomething", "Hub.BroadcastToAll",
                         "Svc.DispatchWork", "Svc.NotifySubscribers",
                     })
            {
                Assert.True(found.Contains(expected),
                    expected + " must be visible to the census. It was not before 2026-08-02, and a "
                    + "Ctrl+R on an Access Denied page ran checks in somebody else's circuit. "
                    + "Found: " + string.Join(", ", found));
            }

            // …and the reader/plumbing noise still does not land on the register.
            Assert.DoesNotContain("Conn.GetEnabledConnections", found);
            Assert.DoesNotContain("Flags.IsSoftEnabled", found);
            Assert.DoesNotContain("s.TrimStart", found);
        }

        // ── Round 6: the PER-HANDLER census (2026-08-10) ─────────────────

        /// <summary>
        /// THE DEFECT THIS ROUND FIXES, which the class note above already stated as a known
        /// weakness and then leaned on anyway: <see cref="RoutablePage.HasGate"/> is FILE-LEVEL. It
        /// asks whether the page or its code-behind contains ANY recognised authorization call, so a
        /// page with one gated handler and five ungated ones passes. That was proven by mutation in
        /// the E3 wave, and it is not hypothetical here: <c>Pages/Alerts.razor</c> carries two
        /// <c>acknowledge_alerts</c> gates and six other handlers with none, three of which run
        /// Extended Events DDL on a connected server (see <see cref="HandlersRegisteredUngated"/>).
        ///
        /// <para><b>What this census can see, and it is designed from that.</b> Source analysis, no
        /// runtime. It reads the event bindings out of the markup, finds each handler's body, runs
        /// the SAME <see cref="MutatingCalls"/> net the read-only-list test uses over that body, and
        /// asks whether that ONE handler is covered. Coverage is any of:</para>
        /// <list type="number">
        /// <item>a PAGE-LEVEL gate, meaning a gate whose refusal covers the whole body: an
        ///   <c>@if</c> on a gate that <c>return;</c>s out of the render, or one that holds the
        ///   entire body in its <c>else</c> branch, or <c>@attribute [Authorize]</c>;</item>
        /// <item>a gate call inside the handler's own body;</item>
        /// <item>a reference from the handler's body to a GATED MEMBER, i.e. a member whose body
        ///   calls a gate (<c>CanAct</c>, <c>MayExport</c>) or a field assigned from one
        ///   (<c>_canControl = UserState.IsAuthorized("run_scripts")</c>). One level of
        ///   indirection, because that is the shape the gated pages in this tree actually use.</item>
        /// </list>
        ///
        /// <para><b>Honest limits, stated rather than discovered later.</b> The condition resolver
        /// is one level deep, so a gate reached through two hops reads as ungated and lands on the
        /// register with a reason saying so. Markup regions that hide a control behind
        /// <c>@if (_canX)</c> are NOT read as gating the handler: a hidden control is not an
        /// unreachable one, and this file's own history is a list of narrowings that cost ungated
        /// write surfaces. Both directions of error therefore point at MORE review, not less.</para>
        /// </summary>
        internal sealed record HandlerFinding(string Page, string Handler, IReadOnlyList<string> Calls)
        {
            public string Key => Page + "::" + Handler;
            public override string ToString() => Key + " -> " + string.Join(", ", Calls);
        }

        /// <summary>
        /// PER-HANDLER DEBT REGISTER. Same meaning as <see cref="UngatedWriteSurfaces"/> one level
        /// down: recorded, with the exact calls named, NOT approved. An entry here is a statement
        /// that somebody looked and did not gate it, and the value says why.
        ///
        /// <para><b>Round 8, 2026-08-10. This register held THIRTEEN entries and now holds one.</b>
        /// permissions used are the ones this tree already has, and each was chosen from a measured
        /// precedent rather than invented - <c>run_scripts</c> for the three Extended Events deploys
        /// and Test Query on <c>Pages/Alerts.razor</c>, because <c>Pages/XEvents.razor</c> gates the
        /// identical <c>XEventService</c> calls with it; <c>manage_alerts</c> for everything on that
        /// page that writes an alert definition or drives the evaluation engine, because
        /// <c>Pages/AlertingConfig.razor</c> gates its whole page on it and four alert-configuration
        /// API endpoints carry it; <c>settings</c> for the rest. The discharge is pinned by name in
        /// <see cref="TheRoundEightDischargeHolds"/>, so this list cannot quietly refill with the
        /// same entries the way round 2's did.</para>
        ///
        /// <para><b>The one that stayed open, and why it is not a narrowing.</b> Every other entry
        /// was a write to a connected server, to an alert definition, to this install's report layout
        /// or report metadata, or a process on the host. This one is a display preference, and the
        /// measurement is in <c>Data/UserSettingsService.cs:568</c>: it sets one bool and calls
        /// SaveSettings, so it DOES write this install's shared settings file - it is not excused for
        /// being in-process. It is left open because gating it takes the diagnostics pane away from
        /// the Viewer and Operator roles that are meant to read /audit, and the pane's CONTENT is
        /// already rendered to them; the only thing the write can do to another user is flip a panel
        /// open or shut. Adrian's ruling was "gate the ungated mutating handlers", and this is the
        /// one where following it literally would cost a real workflow for no boundary, so it is
        /// registered loudly instead of gated quietly. Overturning it is one line here plus a
        /// <c>MayEditReportLayout</c> reference in the handler.</para>
        /// </summary>
        private static readonly Dictionary<string, string> HandlersRegisteredUngated =
            new(StringComparer.Ordinal)
            {
                ["Pages/CapacityConsolidation.razor::RetryConfigRead"] =
                    "ConsolidationCollector.RetryConfigRead - added 2026-12-01 (lane antigravity-waves-1-7-land, "
                    + "ruling W1R4, W7-05). It writes nothing to a store or a server: when the collector's last "
                    + "read of its own settings failed, it reads them again from this install's local store and "
                    + "takes the stored on/off and cadence into memory, which the collector's timer does on every "
                    + "tick anyway; while the settings are known it does nothing. The handlers that change the "
                    + "settings (ToggleGlobal, the per-server switches) keep their _canControl test.",
                ["Pages/QuickCheck.razor::ToggleDiagnosticPane"] =
                    "UserSettings.SetShowDiagnosticPane - newly visible 2026-08-10 with the Set verb. "
                    + "Writes this install's shared settings file (UserSettingsService.cs:568 sets the "
                    + "bool and calls SaveSettings), so the effect on another user is that the "
                    + "diagnostics panel on /audit is open or shut. Left open deliberately: the pane's "
                    + "contents are already rendered to every role that can reach the page, and gating "
                    + "the toggle would take a reader's own view control away to protect nothing. This "
                    + "is a judgement rather than a debt.",
                ["Pages/ReportBundles.razor::CvBeforeAfterAsync"] =
                    "ChangeVerificationService.WriteBeforeAfterPdf - added 2026-10-20 (lane "
                    + "change-plan-3-verification-loop, ruling C19 of 2026-10-20-0220-*). Writes a "
                    + "Before/after PDF of a stored change plan into this install's output folder and reads "
                    + "nothing new from any server. It carries the same gate as the Change plan button it "
                    + "sits beside (GenerateChangePlanAsync: CanGenerate, one server, never all servers), "
                    + "which writes its own PDF and .sql to the same folder ungated. A judgement, not a debt.",

                // ── Lane bundle-census-blind-spots phase 2 (2026-11-13): writes only the IL arm sees ──
                // P3. Not gated: no permission has been ruled for the change ledger.
                ["Pages/QuickCheck.razor::ConfirmLog"] =
                    "ChangeItemService.LogChange inserts a change_items row and, with a vendor named, HandToVendor updates it "
                    + "to handed-off (both in this install's encrypted store, ChangeItemService.cs:145 and :202). HandToVendor is "
                    + "the write Pages/ChangeLedger.razor makes with no gate, and that page sits on UngatedWriteSurfaces: no round "
                    + "has ruled a permission for the change ledger, so this is registered beside it, not gated. A debt.",
                ["Pages/ReportBundles.razor::CvMarkApplied"] =
                    "ChangeVerificationService.MarkApplied stores the applied time on a stored change plan "
                    + "(ChangeVerificationService.cs:49, _store.MarkApplied). Same condition as the Change plan button and "
                    + "CvBeforeAfterAsync beside it (CanGenerate, one server, never all servers), which is not a permission: "
                    + "registered under ruling C19, not gated.",
                ["Pages/ReportBundles.razor::CvFreshBaseline"] =
                    "ChangeVerificationService.TakeFreshBaseline adds a Before capture, due now, to a stored change plan "
                    + "(ChangeVerificationService.cs:34, _store.AddBefore). Same condition as the Change plan button and "
                    + "CvBeforeAfterAsync (CanGenerate, one server), which is not a permission: registered under ruling C19.",
                // P5. The ToggleDiagnosticPane judgement above: a display preference.
                ["Pages/Sessions.razor::OnMaxDisplayChanged"] = SessionsPreferenceReason,
                ["Pages/Sessions.razor::OnRefreshIntervalChanged"] = SessionsPreferenceReason,
                ["Pages/Sessions.razor::OnSearchChanged"] = SessionsPreferenceReason,
                ["Pages/Sessions.razor::ToggleAutoRefresh"] = SessionsPreferenceReason,
                ["Pages/Sessions.razor::ToggleHideSleeping"] = SessionsPreferenceReason,
                ["Pages/Sessions.razor::ToggleShowOnlyBlocked"] = SessionsPreferenceReason,
                // P6. A local export of content already rendered to the caller.
                ["Pages/QuickCheck.razor::OnPdfConfirmed"] = PdfExportReason,
                ["Pages/Sessions.razor::OnPdfConfirmed"] = PdfExportReason,
            };

        private const string SessionsPreferenceReason =
            "Sessions.SaveSettingsAsync calls UserSettingsService.SetSessionsAutoRefresh, ...RefreshInterval, ...HideSleeping, "
            + "...ShowOnlyBlocked, ...HideLowIO, ...SearchText and ...MaxDisplay; each sets one install-wide Sessions-page "
            + "preference and calls SaveSettings (UserSettingsService.cs:1048-1067), so it DOES write this install's shared "
            + "settings file. Left open by the ToggleDiagnosticPane judgement: a display preference of a page every role can "
            + "read, and gating it takes a reader's own view control away to protect nothing.";

        private const string PdfExportReason =
            "PrintService.PrintToPdfAsync writes a WebView2 PDF of the page the caller is looking at into this install's "
            + "output folder, plus one audit row (PrintService.cs:46). Registered: a local export of content already "
            + "rendered to the caller, the export judgement this file's ReadOnlySurfaces note states, not a write to a "
            + "server, a credential or another user's view.";

        /// <summary>
        /// Every mutating handler on every routable page is covered by a gate, or is on the
        /// per-handler register with a reason.
        /// </summary>
        [Fact]
        public void EveryMutatingHandlerIsGatedOrRegistered()
        {
            var offenders = CensusMutatingHandlers()
                .Where(f => !HandlersRegisteredUngated.ContainsKey(f.Key))
                .ToList();

            Assert.True(offenders.Count == 0,
                "These HANDLERS mutate and are covered by no gate. The page they are on may well have "
                + "a gate elsewhere - that is the whole point of this census, and why the file-level "
                + "one passes. Gate the handler (or the page), or add it to HandlersRegisteredUngated "
                + "with the reason:\n  " + string.Join("\n  ", offenders));
        }

        /// <summary>
        /// The register cannot rot. An entry that is now gated, or whose handler no longer exists,
        /// fails here - the same discipline <see cref="TheReviewedListHasNoStaleEntries"/> applies
        /// to the page-level lists.
        /// </summary>
        [Fact]
        public void ThePerHandlerRegisterHasNoStaleEntries()
        {
            if (ProductBuildProfile.IsCommunity) { _out.WriteLine(StaleCheckSkippedInCommunity("HandlersRegisteredUngated", HandlersRegisteredUngated.Count)); return; }

            var live = CensusMutatingHandlers().Select(f => f.Key).ToHashSet(StringComparer.Ordinal);

            var stale = HandlersRegisteredUngated.Keys
                .Where(k => !live.Contains(k))
                .Select(k => k + " - no longer an ungated mutating handler (gated, renamed or gone); remove the entry.")
                .ToList();

            Assert.True(stale.Count == 0, "Stale per-handler register entries:\n  " + string.Join("\n  ", stale));
        }

        /// <summary>Row P15 (lane bundle-census-blind-spots, 2026-11-13, a NARROWING): the two stale checks,
        /// <see cref="ThePerHandlerRegisterHasNoStaleEntries"/> and <see cref="TheIlReviewedRegisterHasNoStaleEntries"/>, assert
        /// only in full (with or without private). Community Content-Removes pages and compiles out <c>#if</c> blocks that
        /// entries' IL reach lives in (Sessions, PerformanceTrends, ReportBundles' Cv* calls and more), so a live entry reads
        /// stale there. Rows: (a) full asserts; (b) full+private asserts; (c) community returns early and prints this line.
        /// The landing run's full legs prove the register.</summary>
        private static string StaleCheckSkippedInCommunity(string register, int entries) =>
            $"P15: {register} stale check NOT run in {ProductBuildProfile.Edition}: {entries} entries not checked, because this "
            + "build removes pages and #if blocks their reach lives in, so a live entry reads stale here; the full legs check it.";

        // ── Round 8: the discharge, pinned by name AND by permission ─────

        /// <summary>
        /// The twenty handlers round 8 gated on Adrian's ruling, each with the permission it was
        /// gated on. Pinned by name because "the register emptied" is only meaningful if the
        /// specific debts are the ones that went away - the lesson
        /// <see cref="RoundTwoDebtRegister"/> exists for - and pinned by PERMISSION because a
        /// handler re-gated on a weaker one would otherwise read as still discharged.
        ///
        /// <para>Thirteen came off <see cref="HandlersRegisteredUngated"/>. The other seven were
        /// never on it: they became visible the same day, when the verb net gained Move/Accept/
        /// Update/Set/Assign and <see cref="EventBinding"/> gained <c>@bind:after</c>.</para>
        ///
        /// <para>A twenty-first entry joined in round 9, from a source that is not this census at
        /// all: a render. Its provenance is written beside it.</para>
        /// </summary>
        private static readonly (string Key, string Permission)[] RoundEightGatedHandlers =
        {
            // Extended Events DDL and operator-supplied SQL on a CONNECTED SERVER. Same permission
            // Pages/XEvents.razor gates the identical XEventService calls with.
            ("Pages/Alerts.razor::DeployComprehensiveSession", "run_scripts"),
            ("Pages/Alerts.razor::DeployDeadlockSession",      "run_scripts"),
            ("Pages/Alerts.razor::DeployErrorSession",         "run_scripts"),
            ("Pages/Alerts.razor::TestQuery",                  "run_scripts"),

            // The alert definitions and the evaluation engine. Same permission /alerting-config
            // gates its whole page on, and the four alert-config API endpoints require.
            ("Pages/Alerts.razor::ToggleEngine",        "manage_alerts"),
            ("Pages/Alerts.razor::RunNow",              "manage_alerts"),
            ("Pages/Alerts.razor::ToggleAlert",         "manage_alerts"),
            ("Pages/Alerts.razor::OnSeverityChanged",   "manage_alerts"),
            ("Pages/Alerts.razor::SaveEdit",            "manage_alerts"),
            ("Pages/Alerts.razor::SaveTemplate",        "manage_alerts"),
            ("Pages/Alerts.razor::SaveGlobalDefaults",  "manage_alerts"),

            // This install's persisted /audit report layout, and the acceptance decisions that
            // change what every later reader of a report sees.
            ("Pages/QuickCheck.razor::HandleSectionSaved", "settings"),
            ("Pages/QuickCheck.razor::HandleSectionAdded", "settings"),
            ("Pages/QuickCheck.razor::DeleteSection",      "settings"),
            ("Pages/QuickCheck.razor::ToggleSection",      "settings"),
            ("Pages/QuickCheck.razor::MoveSection",        "settings"),
            ("Pages/QuickCheck.razor::ConfirmAcceptance",  "settings"),
            ("Pages/QuickCheck.razor::RevokeAcceptance",   "settings"),

            // Risk-owner assignment (whose MARKUP already tested this permission while the handler
            // did not) and process creation on the host.
            ("Pages/ReportBundles.razor::SaveOwnerRowAsync", "settings"),
            ("Pages/ReportBundles.razor::OpenInExplorer",    "settings"),

            // ROUND 9, 2026-08-10. Not found by this census: found in a RENDER, by the verifier,
            // sitting live in the same flex row as a disabled Stop and a disabled Run Now. It is a
            // property assignment (Engine.DryRun = _dryRun) on a singleton service, and this file's
            // net is call-shaped, so neither census could see it. Ruled onto manage_alerts because
            // the blast radius is identical to ToggleEngine's: while it is on, ten sites in
            // AlertEvaluationService suppress every notification and every history write, for every
            // user. Teaching the census to read property assignments is a separate lane.
            ("Pages/Alerts.razor::ToggleDryRun", "manage_alerts"),
        };

        [Fact]
        public void TheRoundEightDischargeHolds()
        {
            var live = CensusMutatingHandlers().Select(f => f.Key).ToHashSet(StringComparer.Ordinal);

            var regressed = RoundEightGatedHandlers
                .Where(h => live.Contains(h.Key))
                .Select(h => h.Key + " (was gated on " + h.Permission + ")")
                .ToList();

            Assert.True(regressed.Count == 0,
                "Round 8 gated these on Adrian's ruling and the census can see them ungated again:\n  "
                + string.Join("\n  ", regressed));
        }

        /// <summary>
        /// Not just "has A gate" but "has THE gate it was ruled onto". A handler re-gated on a
        /// permission every role holds would pass <see cref="TheRoundEightDischargeHolds"/> while
        /// being open to everyone, which is the shape of every mistake this file records.
        /// </summary>
        [Theory]
        [MemberData(nameof(RoundEightHandlers))]
        public void EachRoundEightHandlerIsGatedOnItsRuledPermission(string key, string permission)
        {
            var parts = key.Split("::", StringSplitOptions.None);
            var (markup, code) = ReadSources(parts[0]);
            Assert.True(markup != null, parts[0] + " is gone; move the entry with the file or drop it.");

            string combined = Strip(markup!) + "\n" + Strip(code!);
            var body = MemberBody(combined, parts[1]);
            Assert.True(body != null, key + " no longer declares that handler.");

            var direct = new Regex(@"IsAuthorized(?:WithBreakGlass)?\s*\(\s*""" + Regex.Escape(permission) + @"""");
            bool covered = direct.IsMatch(body!)
                || MembersGatedOn(combined, permission)
                       .Any(m => Regex.IsMatch(body!, @"\b" + Regex.Escape(m) + @"\b"));

            Assert.True(covered,
                key + " must be covered by a gate naming \"" + permission + "\", either in its own "
                + "body or through a member whose body names it. Body was:\n" + body);
        }

        public static IEnumerable<object[]> RoundEightHandlers =>
            RoundEightGatedHandlers.Select(h => new object[] { h.Key, h.Permission });

        /// <summary>Members whose own body calls a gate naming exactly this permission.</summary>
        private static ISet<string> MembersGatedOn(string code, string permission)
        {
            var gate = new Regex(@"IsAuthorized(?:WithBreakGlass)?\s*\(\s*""" + Regex.Escape(permission) + @"""");
            var found = new HashSet<string>(StringComparer.Ordinal);

            foreach (Match m in Regex.Matches(code, @"\b([A-Za-z_][A-Za-z0-9_]*)\s*(?:\([^()]*\))?\s*(?:=>|\{)"))
            {
                string name = m.Groups[1].Value;
                if (Keywords.Contains(name) || found.Contains(name)) continue;
                string? body = MemberBody(code, name);
                if (body != null && gate.IsMatch(body)) found.Add(name);
            }

            // P16 (lane bundle-census-blind-spots, 2026-11-13, a NARROWING; twin of P9 in GatedMembers): a class, struct,
            // record or interface declaration's NAME is never a gated member, so a pinned handler whose text names the page
            // class cannot read as gated on the permission. Rows: MembersGatedOnNeverCountsATypeName.
            found.ExceptWith(Regex.Matches(code, @"\b(?:class|struct|record|interface)\s+([A-Za-z_][A-Za-z0-9_]*)").Select(t => t.Groups[1].Value));
            return found;
        }

        /// <summary>Row P16 (P9's rows): (a) a type declaration's name is not a member gated on the permission, even when its
        /// body holds the gate; (b) a method and a property whose body holds a gate naming the permission are, as before.
        /// (MembersGatedOn has no field-assignment arm, so a field is not a row here, as today.)</summary>
        [Fact]
        public void MembersGatedOnNeverCountsATypeName()
        {
            const string code =
                "public partial class Settings {\n"
                + "    private bool MayX => UserState.IsAuthorized(\"settings\");\n"
                + "    private void Apply() { if (!UserState.IsAuthorized(\"settings\")) return; Save(); }\n"
                + "}\n";
            var gated = MembersGatedOn(code, "settings");
            Assert.DoesNotContain("Settings", gated);   // (a)
            Assert.Contains("MayX", gated);             // (b) property
            Assert.Contains("Apply", gated);            // (b) method
        }

        // ── Round 10, 2026-08-26 (the alerts honesty lane, finding alerts-r2-10) ─────────

        /// <summary>
        /// The five Definitions-tab writes on <c>Pages/Alerts.razor</c> gated on
        /// <c>manage_alerts</c> this round, each with the permission it was gated on. Same
        /// discipline as <see cref="RoundEightGatedHandlers"/>: pinned by NAME so an un-gate fails
        /// here, and by PERMISSION so a re-gate onto a weaker one fails too.
        ///
        /// <para>These were INLINE <c>@onchange</c> lambdas that called
        /// <c>Definitions.UpdateAlert</c> directly — warning threshold, critical threshold, frequency
        /// seconds, next-alert delay and the send-email checkbox — in the same table row as a
        /// Severity select that was already <c>disabled="@(!MayManageAlerts)"</c>. A Viewer or
        /// Operator could raise every threshold (silencing the alert) from a page telling them
        /// severity was Admin-only. A lambda has no name, so the by-name
        /// <c>RbacRound8AlertsHandlerGateTests</c> census never enumerated them, and the per-handler
        /// net here resolves a lambda's CALLED names to their declarations — and
        /// <c>Definitions.UpdateAlert</c> has none in this page — so it skipped them too. They are now
        /// named handlers gated exactly like <c>OnSeverityChanged</c>, and
        /// <see cref="No_inline_alerts_lambda_performs_an_ungated_write"/> pins the SHAPE so the blind
        /// spot cannot reopen. EIGHTH TIME OF ASKING, same lesson (gate-change-shapes-are-a-blind-spot),
        /// a new axis: the binding is a lambda that does the write itself rather than delegating.</para>
        /// </summary>
        private static readonly (string Key, string Permission)[] RoundTenGatedHandlers =
        {
            ("Pages/Alerts.razor::OnWarningThresholdChanged",  "manage_alerts"),
            ("Pages/Alerts.razor::OnCriticalThresholdChanged", "manage_alerts"),
            ("Pages/Alerts.razor::OnFrequencySecondsChanged",  "manage_alerts"),
            ("Pages/Alerts.razor::OnNextAlertDelayChanged",    "manage_alerts"),
            ("Pages/Alerts.razor::OnSendEmailChanged",         "manage_alerts"),
        };

        [Fact]
        public void TheRoundTenDischargeHolds()
        {
            var live = CensusMutatingHandlers().Select(f => f.Key).ToHashSet(StringComparer.Ordinal);

            var regressed = RoundTenGatedHandlers
                .Where(h => live.Contains(h.Key))
                .Select(h => h.Key + " (was gated on " + h.Permission + ")")
                .ToList();

            Assert.True(regressed.Count == 0,
                "Round 10 gated these alerts-r2-10 handlers and the census can see them ungated again:\n  "
                + string.Join("\n  ", regressed));
        }

        [Theory]
        [MemberData(nameof(RoundTenHandlers))]
        public void EachRoundTenHandlerIsGatedOnItsRuledPermission(string key, string permission)
        {
            var parts = key.Split("::", StringSplitOptions.None);
            var (markup, code) = ReadSources(parts[0]);
            Assert.True(markup != null, parts[0] + " is gone; move the entry with the file or drop it.");

            string combined = Strip(markup!) + "\n" + Strip(code!);
            var body = MemberBody(combined, parts[1]);
            Assert.True(body != null, key + " no longer declares that handler.");

            var direct = new Regex(@"IsAuthorized(?:WithBreakGlass)?\s*\(\s*""" + Regex.Escape(permission) + @"""");
            bool covered = direct.IsMatch(body!)
                || MembersGatedOn(combined, permission)
                       .Any(m => Regex.IsMatch(body!, @"\b" + Regex.Escape(m) + @"\b"));

            Assert.True(covered,
                key + " must be covered by a gate naming \"" + permission + "\", either in its own "
                + "body or through a member whose body names it. Body was:\n" + body);
        }

        public static IEnumerable<object[]> RoundTenHandlers =>
            RoundTenGatedHandlers.Select(h => new object[] { h.Key, h.Permission });

        // ── Lane bundle-census-blind-spots phase 2, rows P1 and P2 (2026-11-13) ─────────

        /// <summary>
        /// The handlers gated when the IL arm (<see cref="IlWrites"/>) first decided the tree census, each with its
        /// permission. Same discipline as <see cref="RoundEightGatedHandlers"/>: pinned by NAME so an un-gate fails here, and
        /// by PERMISSION so a re-gate onto a weaker one fails too. The permission is the one the same page already uses for
        /// the same act (Adrian's round-8 ruling, "gate the ungated mutating handlers"): QuickCheck's ClearResults empties
        /// the process-wide results RunChecks produces under execute_checks; PerformanceTrends' two Learn handlers persist
        /// performance_baselines, and execute_checks is that page's one permission (MayForceRollup).
        /// </summary>
        private static readonly (string Key, string Permission)[] CensusBlindSpotsGatedHandlers =
        {
            ("Pages/QuickCheck.razor::ClearResults",            "execute_checks"),
            ("Pages/PerformanceTrends.razor::LearnBaseline",     "execute_checks"),
            ("Pages/PerformanceTrends.razor::LearnAllBaselines", "execute_checks"),
        };

        [Fact]
        public void TheCensusBlindSpotsDischargeHolds()
        {
            var live = CensusMutatingHandlers().Select(f => f.Key).ToHashSet(StringComparer.Ordinal);

            var regressed = CensusBlindSpotsGatedHandlers
                .Where(h => live.Contains(h.Key))
                .Select(h => h.Key + " (was gated on " + h.Permission + ")")
                .ToList();

            Assert.True(regressed.Count == 0,
                "Lane bundle-census-blind-spots gated these on what the IL arm found, and the census can see them ungated "
                + "again:\n  " + string.Join("\n  ", regressed));
        }

        /// <summary>Not just "has A gate" but "has THE gate it was ruled onto"; the round-8 check, row by row.</summary>
        [Theory]
        [MemberData(nameof(CensusBlindSpotsHandlers))]
        public void EachCensusBlindSpotsHandlerIsGatedOnItsRuledPermission(string key, string permission)
            => EachRoundEightHandlerIsGatedOnItsRuledPermission(key, permission);

        public static IEnumerable<object[]> CensusBlindSpotsHandlers =>
            CensusBlindSpotsGatedHandlers.Select(h => new object[] { h.Key, h.Permission });

        /// <summary>
        /// THE INLINE-LAMBDA SHAPE, pinned so alerts-r2-10 cannot reopen. The per-handler census
        /// resolves a markup lambda to the NAMED methods it calls and analyses THEIR declarations; a
        /// dotted service write performed inside the lambda itself
        /// (<c>Definitions.UpdateAlert(alert)</c>) has no local declaration, so it is skipped and
        /// never asked whether it is gated. This reads the shipped Alerts markup and, over every
        /// event-binding LAMBDA, runs the SAME <see cref="MutatingCalls"/> net the census uses: a
        /// lambda that performs a dotted mutating call in its own body — rather than delegating to a
        /// named handler the census can see and gate — is a finding. After alerts-r2-10 every such
        /// write delegates to a gated named handler, so the offender list is empty; a future inline
        /// write reopens it here rather than silently in production.
        ///
        /// <para>Scoped to <c>Pages/Alerts.razor</c>, the page finding alerts-r2-10 names. A
        /// tree-wide inline-lambda arm (folding this into <see cref="AnalysePage"/>) is a larger,
        /// separate change to the delicate analyser and is left as a follow-up.</para>
        /// </summary>
        [Fact]
        public void No_inline_alerts_lambda_performs_an_ungated_write()
        {
            var markup = Strip(File.ReadAllText(
                Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "Alerts.razor")));

            var offenders = InlineLambdaWrites(markup);

            Assert.True(offenders.Count == 0,
                "These Alerts.razor event bindings perform a persisted write INSIDE an inline lambda, "
                + "where no by-name census can see the call and gate it. Move each write into a NAMED "
                + "handler that checks MayManageAlerts (as OnSeverityChanged and the r2-10 handlers do), "
                + "so the lambda only delegates:\n  " + string.Join("\n  ", offenders));
        }

        /// <summary>
        /// MUTATION for <see cref="No_inline_alerts_lambda_performs_an_ungated_write"/>: a delegating
        /// lambda is clean, an inline dotted write is caught, and a lambda whose only call is bare
        /// (a local handler the census resolves on its own) is not a false positive.
        /// </summary>
        [Fact]
        public void TheInlineLambdaShapeNetCatchesADirectWriteAndNotADelegation()
        {
            const string delegating =
                @"<input @onchange=""(e) => OnWarningThresholdChanged(alert, e)"" />";
            const string inlineWrite =
                @"<input @onchange=""(e) => { alert.Thresholds.Warning = 1; Definitions.UpdateAlert(alert); }"" />";
            const string bareLocal =
                @"<input @onchange=""(e) => EditAlert(alert)"" />";

            Assert.Empty(InlineLambdaWrites(Strip(delegating)));
            Assert.Empty(InlineLambdaWrites(Strip(bareLocal)));

            var caught = InlineLambdaWrites(Strip(inlineWrite));
            Assert.True(caught.Count == 1, "got: " + string.Join(" | ", caught));
            Assert.Contains("Definitions.UpdateAlert", caught[0]);
        }

        /// <summary>Every event-binding lambda whose OWN body performs a dotted mutating call, with
        /// no gate inside the lambda. A bare-name binding (<c>@onchange="X"</c>) and a lambda that
        /// only delegates to a named method produce no dotted mutating call and are not
        /// findings.</summary>
        private static List<string> InlineLambdaWrites(string markup)
        {
            var offenders = new List<string>();
            foreach (Match b in EventBinding.Matches(markup))
            {
                var value = b.Groups[1].Value;
                if (!value.Contains("=>", StringComparison.Ordinal)) continue;   // bare name: the by-name census resolves it
                if (AnyGate.IsMatch(value)) continue;                            // an inline gate, unusual but covered
                var calls = MutatingCalls(value).ToList();
                if (calls.Count == 0) continue;
                offenders.Add(value.Trim() + "  ->  " + string.Join(", ", calls));
            }
            return offenders;
        }

        /// <summary>
        /// An empty scan proves nothing. This pins that the census is actually reading the tree:
        /// it finds handlers, it classifies pages into the three gate shapes, and the numbers are
        /// not zero.
        /// </summary>
        [Fact]
        public void ThePerHandlerCensusActuallyScansTheTree()
        {
            int pageLevel = 0, handlerLevel = 0, ungated = 0, handlersSeen = 0;

            foreach (var page in EnumerateRoutablePages())
            {
                var (markup, code) = ReadSources(page.Path);
                if (markup == null) continue;

                // The SAME classifier the analyser uses. See PageGateShapeFor for why that matters.
                if (PageGateShapeFor(markup, code!) != null) { pageLevel++; continue; }
                if (!HasAnyGate(Strip(markup) + Strip(code!))) { ungated++; continue; }
                handlerLevel++;
                handlersSeen += ActionHandlers(Strip(markup)).Count;
            }

            // Measured 2026-08-10 on this tree at round 7: 30 / 12 / 46, with 113 handlers examined
            // on the handler-gated pages. (Round 6 recorded 101 for that last number; round 7's
            // widened binding net is the whole of the difference, and the three shape counts are
            // unchanged by it.) Round 8's @bind:after binding raises the handler count again and
            // leaves the three shape counts alone: gating a handler does not change which of the
            // three shapes its PAGE has. The floors are well under those so ordinary page work does
            // not trip them, and well over zero so an empty scan cannot pass.
            string seen = $"page-level={pageLevel} handler-gated={handlerLevel} ungated={ungated} "
                        + $"handlers-on-handler-gated-pages={handlersSeen}";

            Assert.True(pageLevel >= 20, seen);
            Assert.True(handlerLevel >= 5,
                "Fewer handler-gated pages than this tree has. Either a lot of pages just gained a "
                + "page-level gate, or the classifier widened and the per-handler census now has "
                + "almost nothing to look at - which is exactly how this round's own first cut "
                + "failed. " + seen);
            Assert.True(ungated >= 20, seen);
            Assert.True(handlersSeen >= 20,
                "A census that reads no handler passes every assertion for the wrong reason. " + seen);
        }

        // ── Mutation proofs, run every time rather than done once by hand ────

        /// <summary>
        /// MUTATION (i): a page with ONE GATED and ONE UNGATED handler. The file-level census passes
        /// it - that is the defect - and the per-handler census names the ungated one and only that
        /// one. Driven over synthetic source so the proof runs on every build instead of being a
        /// note about something somebody did once.
        /// </summary>
        [Fact]
        public void MutationOne_OneGatedHandlerDoesNotCoverAnUngatedOneOnTheSamePage()
        {
            const string markup = @"
@page ""/probe""
<button @onclick=""GatedSave"">Save</button>
<button @onclick=""UngatedDeploy"">Deploy</button>
";
            const string code = @"
@code {
    private void GatedSave()
    {
        if (!UserState.IsAuthorized(""manage_servers"")) return;
        Store.SaveThing();
    }

    private void UngatedDeploy()
    {
        XEventService.CreateSessionAsync(cs, ""x"", ""y"");
    }
}
";
            // The OLD instrument: any gate anywhere in the file. It passes, which is the defect.
            Assert.True(HasAnyGate(Strip(markup) + Strip(code)),
                "premise: the file-level census sees the gate on the other handler and passes");

            var findings = AnalysePage("Pages/Probe.razor", markup, code, ilArm: false);

            Assert.True(findings.Count == 1,
                "expected exactly the ungated handler, got: " + string.Join(" | ", findings));
            Assert.Equal("UngatedDeploy", findings[0].Handler);
            Assert.Contains("XEventService.CreateSessionAsync", findings[0].Calls);
        }

        /// <summary>
        /// MUTATION (ii): REMOVING a page-level gate. With the gate the page's mutating handlers are
        /// all covered and the census is silent; with the same source minus the gate block, every
        /// one of them is named. The two runs differ ONLY in the gate, so the census is measuring
        /// the gate and not something correlated with it.
        /// </summary>
        [Fact]
        public void MutationTwo_RemovingThePageLevelGateExposesEveryHandlerOnIt()
        {
            const string gateBlock = @"
@if (!MayAct)
{
    <AccessDenied RequiredRole=""Admin"" Message=""no"" />
    return;
}
";
            const string body = @"
<button @onclick=""RunOne"">One</button>
<button @onclick=""RunTwo"">Two</button>
";
            const string code = @"
@code {
    private bool MayAct => UserState.IsAuthorized(""run_scripts"");

    private void RunOne() { Runner.RunAsync(); }
    private void RunTwo() { Store.SaveThing(); }
}
";
            string withGate = "@page \"/probe\"\n" + gateBlock + body;
            string withoutGate = "@page \"/probe\"\n" + body;

            Assert.Equal("early-return", PageLevelGateShape(Strip(withGate), GatedMembers(Strip(withGate) + Strip(code))));
            Assert.Empty(AnalysePage("Pages/Probe.razor", withGate, code, ilArm: false));

            var exposed = AnalysePage("Pages/Probe.razor", withoutGate, code, ilArm: false);
            Assert.True(exposed.Count == 2,
                "removing the page gate must expose BOTH handlers, got: " + string.Join(" | ", exposed));
            Assert.Contains(exposed, f => f.Handler == "RunOne");
            Assert.Contains(exposed, f => f.Handler == "RunTwo");
        }

        /// <summary>
        /// The other page-level shape in this tree, pinned so a refactor from one to the other does
        /// not read as a lost gate: <c>@if (!gate) { AccessDenied } else { the whole page }</c>,
        /// which Pages/Servers.razor uses and which has no <c>return;</c> in it at all.
        /// </summary>
        [Fact]
        public void TheIfElsePageGateShapeIsRecognised()
        {
            const string markup = @"
@page ""/probe""
@if (!UserState.IsAuthorized(""manage_servers""))
{
    <AccessDenied RequiredRole=""Admin"" Message=""no"" />
}
else
{
    <button @onclick=""SaveIt"">Save</button>
}
";
            const string code = @"@code { private void SaveIt() { Store.SaveThing(); } }";

            Assert.Equal("if-else", PageLevelGateShape(Strip(markup), GatedMembers(Strip(markup) + Strip(code))));
            Assert.Empty(AnalysePage("Pages/Probe.razor", markup, code, ilArm: false));
        }

        /// <summary>
        /// A gate that sits BELOW the controls it is supposed to protect is not a page gate. This is
        /// the Onboarding lesson (the gate has to be above the step switch) expressed as a property
        /// of the census rather than of one page.
        /// </summary>
        [Fact]
        public void AGateBelowTheControlsIsNotAPageGate()
        {
            const string markup = @"
@page ""/probe""
<button @onclick=""SaveIt"">Save</button>
@if (!UserState.IsAuthorized(""manage_servers""))
{
    <AccessDenied RequiredRole=""Admin"" Message=""no"" />
    return;
}
";
            const string code = @"@code { private void SaveIt() { Store.SaveThing(); } }";

            Assert.Null(PageLevelGateShape(Strip(markup), GatedMembers(Strip(markup) + Strip(code))));
            Assert.Contains(AnalysePage("Pages/Probe.razor", markup, code, ilArm: false), f => f.Handler == "SaveIt");
        }

        /// <summary>Indirection through a gated member, and through a field assigned from a gate,
        /// both count as covering a handler. Pins the two shapes this tree uses.</summary>
        [Fact]
        public void AHandlerCoveredByAGatedMemberOrAGatedFieldIsNotAnOffender()
        {
            const string markup = @"
@page ""/probe""
<button @onclick=""ViaProperty"">A</button>
<button @onclick=""ViaField"">B</button>
<button @onclick=""ViaNothing"">C</button>
";
            const string code = @"
@code {
    private bool CanAct => UserState.IsAuthorized(""settings"");
    private bool _canControl;
    protected override void OnInitialized() { _canControl = UserState.IsAuthorized(""run_scripts""); }

    private void ViaProperty() { if (!CanAct) return; Runner.RunAsync(); }
    private void ViaField()    { if (!_canControl) return; Collector.StartAll(); }
    private void ViaNothing()  { Collector.StartAll(); }
}
";
            var findings = AnalysePage("Pages/Probe.razor", markup, code, ilArm: false);
            Assert.True(findings.Count == 1, "got: " + string.Join(" | ", findings));
            Assert.Equal("ViaNothing", findings[0].Handler);
        }

        /// <summary>
        /// MUTATION (iii), round 7: a handler reached through a child component's EventCallback
        /// parameter is enumerated. Round 6's net named the nine <c>@on*</c> attributes only, so the
        /// SAME handler with the SAME body and the SAME (absent) gate was a finding when bound
        /// <c>@onclick=</c> and invisible when bound <c>OnSave=</c>. This pins the difference away.
        /// </summary>
        [Fact]
        public void MutationThree_AHandlerBoundToAComponentEventCallbackIsEnumerated()
        {
            const string markup = @"
@page ""/probe""
<button @onclick=""GatedSave"">Save</button>
<SectionEditorModal IsVisible=""true"" OnSave=""UngatedUpsert"" OnCancel=""() => _open = false"" />
";
            const string code = @"
@code {
    private bool _open;

    private void GatedSave()
    {
        if (!UserState.IsAuthorized(""settings"")) return;
        Store.SaveThing();
    }

    private void UngatedUpsert(ReportSection s)
    {
        ReportPageCfg.UpsertSection(_pageDef.Id, s);
    }
}
";
            Assert.Contains("UngatedUpsert", ActionHandlers(Strip(markup)));

            var findings = AnalysePage("Pages/Probe.razor", markup, code, ilArm: false);
            Assert.True(findings.Count == 1, "got: " + string.Join(" | ", findings));
            Assert.Equal("UngatedUpsert", findings[0].Handler);
            Assert.Contains("ReportPageCfg.UpsertSection", findings[0].Calls);
        }

        /// <summary>
        /// MUTATION (iv), round 7: a lambda binding resolves the handler's DECLARATION, not the
        /// markup that follows the call site. Round 6's <see cref="MemberBody"/> took the first
        /// brace-matching occurrence of the name in <c>markup + codebehind</c>, and for a lambda
        /// binding that is the call site, so the "body" it analysed was markup and the handler was
        /// dropped for having no mutating call. The markup below carries a brace after the binding
        /// on purpose: that is the data dependence which made the old miss silent.
        /// </summary>
        [Fact]
        public void MutationFour_ALambdaBindingResolvesTheDeclarationAndNotTheMarkup()
        {
            const string markup = @"
@page ""/probe""
<SectionList OnDelete=""s => DeleteThing(s)"" OnToggle=""s => ToggleThing(s)"">
    <div class=""execution-info"">
        @if (_open) { <span>open</span> }
    </div>
</SectionList>
";
            const string code = @"
@code {
    private bool _open;
    private bool CanAct => UserState.IsAuthorized(""settings"");

    private void DeleteThing(ReportSection s)
    {
        ReportPageCfg.DeleteSection(_pageDef.Id, s.Id);
    }

    private void ToggleThing(ReportSection s)
    {
        if (!CanAct) return;
        ReportPageCfg.UpsertSection(_pageDef.Id, s);
    }
}
";
            string combined = Strip(markup) + "\n" + Strip(code);

            var body = MemberBody(combined, "DeleteThing");
            Assert.NotNull(body);
            Assert.Contains("ReportPageCfg.DeleteSection", body!);
            Assert.DoesNotContain("execution-info", body);

            var findings = AnalysePage("Pages/Probe.razor", markup, code, ilArm: false);
            Assert.True(findings.Count == 1,
                "the gated sibling must stay covered and the ungated one must be named; got: "
                + string.Join(" | ", findings));
            Assert.Equal("DeleteThing", findings[0].Handler);
        }

        /// <summary>
        /// MUTATION (v), round 9: the verifier's probe, kept. Two handlers, one call, one
        /// difference: <c>MarkupBound</c> is bound by attribute and <c>SubscribedBound</c> by
        /// <c>+=</c> in <c>OnInitialized</c>. Before <see cref="HandlerSubscription"/> the census
        /// named the first and not the second while passing green. The gated third handler is here
        /// so a fix that simply names every subscribed handler regardless of its gate fails too.
        /// </summary>
        [Fact]
        public void MutationFive_AHandlerBoundByEventSubscriptionIsEnumerated()
        {
            const string markup = @"
@page ""/probe""
<button @onclick=""MarkupBound"">Delete</button>
";
            const string code = @"
@code {
    protected override void OnInitialized()
    {
        ShortcutSvc.OnExportCsvRequested += SubscribedBound;
        ShortcutSvc.OnRunRequested += SubscribedGated;
        _total += _count;
    }

    private void MarkupBound()
    {
        ReportPageCfg.DeleteSection(_pageDef.Id, ""markup"");
    }

    private void SubscribedBound()
    {
        ReportPageCfg.DeleteSection(_pageDef.Id, ""kbd"");
    }

    private void SubscribedGated()
    {
        if (!UserState.IsAuthorized(""settings"")) return;
        ReportPageCfg.DeleteSection(_pageDef.Id, ""gated"");
    }
}
";
            var subscribed = SubscribedHandlers(Strip(markup) + "\n" + Strip(code));
            Assert.Contains("SubscribedBound", subscribed);
            Assert.Contains("SubscribedGated", subscribed);
            Assert.DoesNotContain("_count", subscribed);

            var named = AnalysePage("Pages/Probe.razor", markup, code, ilArm: false)
                .Select(f => f.Handler).ToList();

            Assert.Contains("MarkupBound", named);
            Assert.Contains("SubscribedBound", named);
            Assert.DoesNotContain("SubscribedGated", named);
        }

        // ── Lane bundle-census-blind-spots M2: writes the text net cannot see, planted by un-gating ──
        //
        // Each fact edits the REAL page's text the way MutationTwo does (the gate is removed from the text handed to
        // AnalysePage) and asks that the handler be named. None of the three handlers makes a call the verb net can
        // see: a property write (BlobExport.UploadMethod =, Engine.DryRun =), a non-verb call (UseSqldbaDefault,
        // MarkApplied). The IL arm reads the compiled page type, whose writes are the same whatever the text says,
        // and coverage is read from the text, so removing the gate from the text exposes the write.

        /// <summary>M2-a: Settings' <c>ApplySqldbaDefaults</c> (the consent modal's Accept) with the page gate removed.
        ///
        /// <para>The IL arm finds its three writes (AzureBlobExportService.UploadMethod=, UseSqldbaDefault,
        /// AuditLogService.LogConfigurationChange). Phase 1 skipped this fact: <see cref="GatedMembers"/> read
        /// <c>public partial class Settings {</c> as a member whose body holds a gate, and the handler names "Settings" in a
        /// string, so the handler read covered. Phase-2 row P9 narrowed <see cref="GatedMembers"/> (a type declaration's name
        /// is never a gated member, <see cref="GatedMembersNeverCountATypeName"/>), and this fact runs. The fact prints what it
        /// saw.</para>
        /// </summary>
        [Fact]
        public void MutationSix_ApplySqldbaDefaultsIsNamedWhenThePageGateIsRemoved()
        {
            var (markup, code) = ReadSources("Pages/Settings.razor");
            Assert.True(markup != null, "Pages/Settings.razor is gone; move this fact with it.");
            const string gate = "@if (!UserState.IsAuthorizedWithBreakGlass(\"settings\"))";
            Assert.True(markup!.Split(gate).Length == 2, "the Settings page gate must occur exactly once");
            Assert.NotNull(PageGateShapeFor(markup, code!));

            var ungated = markup.Replace(gate, "@if (false)");
            Assert.Null(PageGateShapeFor(ungated, code!));

            var named = AnalysePage("Pages/Settings.razor", ungated, code!);
            var body = MemberBody(Strip(ungated) + "\n" + Strip(code!), "ApplySqldbaDefaults");
            var type = InjectedServiceIl.ComponentType("Pages/Settings.razor")!;
            _out.WriteLine("ApplySqldbaDefaults text body found: " + (body != null));
            _out.WriteLine("ApplySqldbaDefaults IL writes: " + string.Join(", ", IlWrites(type, "ApplySqldbaDefaults").Select(w => w.Member + " [" + w.PathText + "]")));
            _out.WriteLine("named: " + string.Join(" | ", named.Select(f => f.Handler)));
            var gatedHere = GatedMembers(Strip(ungated) + "\n" + Strip(code!))
                .Where(g => body != null && Regex.IsMatch(body, @"\b" + Regex.Escape(g) + @"\b")).ToList();
            _out.WriteLine("covered by: AnyGate=" + (body != null && AnyGate.IsMatch(body)) + " gated members in body=" + string.Join(", ", gatedHere));
            Assert.Contains(named, f => f.Handler == "ApplySqldbaDefaults");
        }

        // M2-b (CvMarkApplied) is no longer a fact here (phase-2 row P10): CanGenerate is not a permission, so removing it
        // proved nothing. It is the lane-check mutation that deletes CvMarkApplied's HandlersRegisteredUngated row and turns
        // EveryMutatingHandlerIsGatedOrRegistered RED naming ChangeVerificationService.MarkApplied, a write the text net
        // cannot see (it has no Mark verb).

        /// <summary>M2-c: Alerts' <c>ToggleDryRun</c> with its gate removed (the round-9 property write). Not in community:
        /// that build Content-Removes Pages/Alerts.razor, so there is no compiled page for the IL arm to read.</summary>
        [Fact]
        public void MutationEight_ToggleDryRunIsNamedWhenItsGateIsRemoved()
        {
            if (InjectedServiceIl.ComponentType("Pages/Alerts.razor") == null) return;   // community: the page is removed

            var (markup, code) = ReadSources("Pages/Alerts.razor");
            Assert.True(markup != null, "Pages/Alerts.razor is gone; move this fact with it.");
            const string gate = "if (!MayManageAlerts) { Toast.ShowWarning(ManageAlertsRefusal); return; }\r\n        _dryRun = ";
            var text = markup!.Replace("\r\n", "\n").Replace("\n", "\r\n");
            Assert.True(text.Split(gate).Length == 2, "ToggleDryRun's gate must occur exactly once, before the write");
            var ungated = text.Replace(gate, "_dryRun = ");

            var named = AnalysePage("Pages/Alerts.razor", ungated, code!);
            Assert.Contains(named, f => f.Handler == "ToggleDryRun");
        }

        /// <summary>
        /// The verb the seventh Alerts handler needed. Driven end to end through
        /// <see cref="MutatingCalls"/> so a later narrowing of the vocabulary fails here rather than
        /// silently un-finding <c>Engine.EvaluateAllAsync</c>.
        /// </summary>
        [Fact]
        public void TheNetSeesAnEvaluateCall()
        {
            var found = MutatingCalls("await Engine.EvaluateAllAsync();").ToList();
            Assert.Contains("Engine.EvaluateAllAsync", found);
        }

        // ── The per-handler analyser ─────────────────────────────────────

        /// <summary>
        /// Every way this tree hands a click to a method: a DOM event attribute, and a child
        /// component's EventCallback parameter.
        ///
        /// <para><b>Round 7, 2026-08-10.</b> This regex used to name the nine <c>@on*</c> attributes
        /// and nothing else, so a handler reached through a component parameter
        /// (<c>OnSave="X"</c>, <c>OnDelete="s =&gt; X(s)"</c>) was never enumerated and
        /// <see cref="AnalysePage"/> never looked at it. That was not a stated limit and it points
        /// the wrong way: LESS review, not more. Measured cost on this tree, 2026-08-10: four real
        /// ungated mutating handlers on <c>Pages/QuickCheck.razor</c> - HandleSectionSaved and
        /// HandleSectionAdded (bound <c>OnSave=</c> / <c>OnAdd=</c>), DeleteSection and ToggleSection
        /// (bound <c>OnDelete="s =&gt; DeleteSection(s)"</c>, so blind to this regex AND to
        /// <see cref="MemberBody"/>), every one of them writing this install's persisted
        /// report-section definitions through <c>ReportPageCfg.UpsertSection</c> /
        /// <c>DeleteSection</c> - on a page that PASSES the file-level census because it has an
        /// IsAuthorized elsewhere. Exactly the shape round 6 exists to catch, invisible on a syntax
        /// difference. The axis this time is the BINDING SYNTAX rather than the verb or the
        /// granularity.</para>
        ///
        /// <para><c>On[A-Z]</c> is the convention every EventCallback parameter in this tree follows.
        /// A PascalCase attribute that is not a callback contributes a name that is never declared as
        /// a member, and <see cref="MemberBody"/> returns null for it, so the noise costs nothing.</para>
        ///
        /// <para><b>Round 8, 2026-08-10: <c>@bind:after</c>.</b> Round 7 widened this regex on the
        /// binding-syntax axis and STILL left a syntax out. <c>Pages/Alerts.razor</c> binds four
        /// Global Settings inputs with <c>@bind:after="SaveGlobalDefaults"</c>, and that handler
        /// calls <c>Definitions.UpdateGlobalDefaults</c> - which persists this install's global alert
        /// configuration, including the RetentionDays that decides when alert history is DELETED.
        /// It was ungated, on a page this census had already produced seven entries for, and no
        /// round had ever enumerated it. Measured cost of adding <c>@bind:after</c> and
        /// <c>@bind:set</c> to this regex: exactly that one handler, no noise. Same lesson, same
        /// axis, one round later.</para>
        /// </summary>
        private static readonly Regex EventBinding = new(
            @"(?:@on(?:click|change|submit|input|dblclick|keyup|keydown|blur|focus)|@bind:(?:after|set)|\bOn[A-Z][A-Za-z0-9_]*)\s*=\s*""([^""]*)""",
            RegexOptions.Compiled);

        /// <summary>
        /// A handler bound by C# EVENT SUBSCRIPTION rather than by markup attribute, which is how
        /// every page-level keyboard shortcut in this tree WAS wired: <c>ShortcutSvc.OnRunRequested +=
        /// OnShortcutRun;</c> in <c>OnInitialized</c>. Lane ui-kill-and-shortcuts (2026-09-23) removed
        /// those keys and subscriptions; the synthetic probe in
        /// <c>MutationFive_AHandlerBoundByEventSubscriptionIsEnumerated</c> keeps this scanner able to
        /// see the shape, which any page subscribing to a service event still uses.
        ///
        /// <para><b>Why this exists, round 9, 2026-08-10.</b> Rounds 6, 7 and 8 each widened
        /// <see cref="EventBinding"/> on the binding-SYNTAX axis and each disclosed the next syntax
        /// it could not see. All three stayed inside markup. Verification of round 8 planted an
        /// ungated mutating handler on <c>Pages/QuickCheck.razor</c> calling the same
        /// <c>ReportPageCfg.DeleteSection</c> as a markup-bound control probe, changed NOTHING but
        /// the binding, and the census went 57/57 green while naming the markup-bound twin. The
        /// handler was never ENUMERATED, so it was never asked whether it was gated: a miss upstream
        /// of the verb net, which no amount of widening <see cref="ActingVerbs"/> could reach. This
        /// file had documented its binding limits three times and never that a whole binding
        /// MECHANISM sat outside the enumeration.</para>
        ///
        /// <para><b>Why the receiver must be dotted.</b> <c>Svc.Event += Handler;</c> is the shape;
        /// requiring at least one <c>.</c> keeps numeric and string accumulation
        /// (<c>_total += count;</c>) out. Measured cost across <c>Pages/**</c> at the time of
        /// writing: twenty matches, all twenty real event subscriptions, no noise. A name that is
        /// not a declared member costs nothing anyway, because <see cref="MemberBody"/> returns null
        /// for it.</para>
        ///
        /// <para><b>Still outside the enumeration, stated rather than discovered later.</b> A
        /// subscription whose right side is a lambda (<c>Svc.Event += () =&gt; Foo();</c>), one
        /// wired through <c>new EventHandler(Foo)</c>, and one built anywhere other than a
        /// <c>;</c>-terminated statement. Also <c>-=</c>, deliberately: unsubscription is not a
        /// binding. And this reads the page's own sources only, so a handler passed to a service
        /// that subscribes it elsewhere is invisible here.</para>
        /// </summary>
        private static readonly Regex HandlerSubscription = new(
            @"\b[A-Za-z_][A-Za-z0-9_]*(?:\s*\.\s*[A-Za-z_][A-Za-z0-9_]*)+\s*\+=\s*([A-Za-z_][A-Za-z0-9_]*)\s*;",
            RegexOptions.Compiled);

        private static readonly Regex AnyGate = new(
            @"UserState\s*\.\s*IsAuthorized|IsAuthorizedWithBreakGlass|RbacService\.HasPermission",
            RegexOptions.Compiled);

        private static readonly Regex GateAssignment = new(
            @"\b([A-Za-z_][A-Za-z0-9_]*)\s*=\s*[^;\r\n]*(?:IsAuthorized|IsAuthorizedWithBreakGlass|HasPermission)\s*\(",
            RegexOptions.Compiled);

        private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
        {
            "if", "for", "foreach", "while", "switch", "catch", "using", "lock", "try", "else",
            "do", "return", "new", "get", "set", "await",
        };

        internal static bool HasAnyGate(string text) => AnyGate.IsMatch(text);

        /// <summary>
        /// Removes comment spans so the brace matching and the gate search read code. Same honest
        /// limit as everywhere else in this file: an unquoted // inside a string swallows the rest
        /// of that line, which can only make this MISS a gate and never invent one - and a missed
        /// gate lands a handler on the register, where a human reads it.
        /// </summary>
        internal static string Strip(string text)
        {
            text = Regex.Replace(text, @"@\*[\s\S]*?\*@", " ");
            text = Regex.Replace(text, @"<!--[\s\S]*?-->", " ");
            text = Regex.Replace(text, @"/\*[\s\S]*?\*/", " ");
            return Regex.Replace(text, @"//[^\r\n]*", "");
        }

        private static int MatchBlock(string text, int openBrace)
        {
            int depth = 0;
            for (int i = openBrace; i < text.Length; i++)
            {
                if (text[i] == '{') depth++;
                else if (text[i] == '}' && --depth == 0) return i;
            }
            return -1;
        }

        /// <summary>
        /// The shape of a gate that covers the WHOLE page body, or null when there is none.
        /// "early-return", "if-else" or "attribute".
        /// </summary>
        internal static string? PageLevelGateShape(string markup, ISet<string> gatedMembers)
        {
            if (markup.Contains("@attribute [Authorize", StringComparison.Ordinal)) return "attribute";

            var firstBinding = EventBinding.Match(markup);
            int limit = firstBinding.Success ? firstBinding.Index : markup.Length;

            foreach (Match m in Regex.Matches(markup, @"@if\s*\("))
            {
                // A gate below the controls it claims to protect is not a page gate.
                if (m.Index > limit) break;

                int condEnd = markup.IndexOf(')', m.Index + m.Length - 1);
                if (condEnd < 0) continue;
                string head = markup.Substring(m.Index, condEnd - m.Index + 1);

                bool namesAGate = AnyGate.IsMatch(head)
                    || gatedMembers.Any(g => Regex.IsMatch(head, @"\b" + Regex.Escape(g) + @"\b"));
                if (!namesAGate) continue;

                int brace = markup.IndexOf('{', condEnd);
                if (brace < 0) continue;
                int close = MatchBlock(markup, brace);
                if (close < 0) continue;

                if (Regex.IsMatch(markup.Substring(brace, close - brace), @"^\s*return;\s*$", RegexOptions.Multiline))
                    return "early-return";
                if (Regex.IsMatch(markup.Substring(close + 1), @"^\s*else\b"))
                    return "if-else";
            }
            return null;
        }

        /// <summary>
        /// Members whose body calls a gate (<c>CanAct</c>, <c>MayExport</c>) plus fields assigned
        /// from one. A handler that references any of these is covered.
        /// </summary>
        internal static ISet<string> GatedMembers(string code)
        {
            var gated = new HashSet<string>(StringComparer.Ordinal);

            foreach (Match m in Regex.Matches(code, @"\b([A-Za-z_][A-Za-z0-9_]*)\s*(?:\([^()]*\))?\s*(?:=>|\{)"))
            {
                string name = m.Groups[1].Value;
                if (Keywords.Contains(name) || gated.Contains(name)) continue;
                string? body = MemberBody(code, name);
                if (body != null && AnyGate.IsMatch(body)) gated.Add(name);
            }

            foreach (Match m in GateAssignment.Matches(code))
                gated.Add(m.Groups[1].Value);

            // P9 (lane bundle-census-blind-spots, 2026-11-13, a NARROWING): a class, struct, record or interface declaration's
            // NAME is never a gated member. MemberBody reads `partial class Settings {` as a declaration whose body holds every
            // gate on the page, so any handler whose text named the class (in a string, a log line) read covered. Rows:
            // GatedMembersNeverCountATypeName; MutationSix is the real page.
            gated.ExceptWith(Regex.Matches(code, @"\b(?:class|struct|record|interface)\s+([A-Za-z_][A-Za-z0-9_]*)").Select(t => t.Groups[1].Value));

            return gated;
        }

        /// <summary>Row P9: (a) a type declaration's name is not a gated member, even when its body holds the gate; (b) a
        /// method, a property and a field whose body (or assignment) holds a gate are, as before.</summary>
        [Fact]
        public void GatedMembersNeverCountATypeName()
        {
            const string code =
                "public partial class Settings {\n"
                + "    private bool MayX => UserState.IsAuthorized(\"settings\");\n"
                + "    private void Apply() { if (!UserState.IsAuthorized(\"settings\")) return; Save(); }\n"
                + "    protected override void OnInitialized() { _canY = UserState.IsAuthorized(\"settings\"); }\n"
                + "}\n";
            var gated = GatedMembers(code);
            Assert.DoesNotContain("Settings", gated);   // (a)
            Assert.Contains("MayX", gated);             // (b) property
            Assert.Contains("Apply", gated);            // (b) method
            Assert.Contains("_canY", gated);            // (b) field assigned from a gate
        }

        /// <summary>The body of the first member declared with this name, brace-matched or
        /// expression-bodied. Null when the name is only ever called, never declared.</summary>
        internal static string? MemberBody(string code, string name)
        {
            foreach (Match m in Regex.Matches(code, @"\b" + Regex.Escape(name) + @"\s*(?:\(|=>|\{)"))
            {
                // ROUND 7, 2026-08-10: this used to take the FIRST brace-matching occurrence of the
                // name anywhere in `markup + codebehind`, and for a lambda binding the CALL SITE in
                // the markup comes first. `OnDelete="s => DeleteSection(s)"` therefore resolved
                // DeleteSection's "body" to the markup that follows it, which contains no mutating
                // call, so the handler was dropped with calls.Count == 0 while looking analysed. The
                // miss was data-dependent (whether a { or a ; came first after the call site), i.e.
                // silent and unpredictable rather than a stated limit. A declaration always carries
                // its return type immediately before the name; a call site never does.
                if (!IsDeclarationSite(code, m.Index)) continue;

                string tail = code.Substring(m.Index);
                var expr = Regex.Match(tail, @"^" + Regex.Escape(name) + @"\s*(?:\([^()]*\))?\s*=>");
                if (expr.Success)
                {
                    int semi = tail.IndexOf(';', expr.Length);
                    if (semi > 0) return tail.Substring(0, semi);
                }

                int brace = code.IndexOf('{', m.Index + m.Length - 1);
                if (brace < 0) continue;
                int semicolon = code.IndexOf(';', m.Index + m.Length - 1);
                if (semicolon >= 0 && semicolon < brace) continue;   // a call, not a declaration
                int close = MatchBlock(code, brace);
                if (close > 0) return code.Substring(m.Index, close - m.Index + 1);
            }
            return null;
        }

        /// <summary>
        /// Tokens that can sit immediately before a name at a CALL site and look like a return type
        /// because they are ordinary identifiers. <c>await Foo()</c> is the one that matters here.
        /// </summary>
        private static readonly HashSet<string> NotATypeToken = new(StringComparer.Ordinal)
        {
            "await", "return", "new", "throw", "yield", "case", "is", "as", "in", "out", "ref",
            "when", "else", "do", "while", "if", "for", "foreach", "switch", "lock", "using",
            "try", "catch", "finally", "and", "or", "not", "from", "select", "where", "let",
            "into", "orderby", "group", "by", "on", "equals", "checked", "unchecked", "default",
            "typeof", "nameof", "sizeof", "stackalloc",
        };

        /// <summary>
        /// Whether the name starting at <paramref name="index"/> is a DECLARATION rather than a call
        /// or a markup binding, judged by what immediately precedes it.
        ///
        /// <para>A member declaration always carries its return type right before the name
        /// (<c>void Foo()</c>, <c>Task&lt;bool&gt; Foo()</c>, <c>bool CanAct =&gt;</c>). A call site
        /// never does: it is preceded by <c>.</c>, <c>(</c>, <c>=</c>, <c>=&gt;</c>, a statement
        /// terminator, a quote, or a keyword such as <c>await</c>. Both directions of error here
        /// point at MORE review, which is the property this file has repeatedly failed to hold:
        /// treating a declaration as a call drops it out of <see cref="GatedMembers"/>, so the
        /// handlers it covered land on the register where a human reads them.</para>
        /// </summary>
        private static bool IsDeclarationSite(string code, int index)
        {
            string before = code.Substring(0, index).TrimEnd();
            if (before.Length == 0) return false;                       // no return type = not a declaration
            if (before.EndsWith("=>", StringComparison.Ordinal)) return false;   // a lambda body, not a member

            char last = before[before.Length - 1];
            if (last == '>' || last == ']') return true;                // Task<T>, string[], List<T>[]
            if (!char.IsLetterOrDigit(last) && last != '_') return false;

            var token = Regex.Match(before, @"[A-Za-z_][A-Za-z0-9_]*$").Value;
            return !NotATypeToken.Contains(token);
        }

        /// <summary>Handler names bound to events in the markup. A lambda contributes every method
        /// it invokes, so <c>@onchange="e =&gt; ToggleAlert(a, v)"</c> names ToggleAlert.</summary>
        internal static IReadOnlyList<string> ActionHandlers(string markup)
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            foreach (Match b in EventBinding.Matches(markup))
            {
                string value = b.Groups[1].Value.Trim();
                var bare = Regex.Match(value, @"^@?([A-Za-z_][A-Za-z0-9_]*)$");
                if (bare.Success) { names.Add(bare.Groups[1].Value); continue; }
                foreach (Match c in Regex.Matches(value, @"\b([A-Za-z_][A-Za-z0-9_]*)\s*\("))
                    if (c.Groups[1].Value != "nameof") names.Add(c.Groups[1].Value);
            }
            return names.ToList();
        }

        /// <summary>Handler names bound by C# event subscription. See
        /// <see cref="HandlerSubscription"/> for why this is a separate enumeration and what it
        /// still cannot see.</summary>
        internal static IReadOnlyList<string> SubscribedHandlers(string code)
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            foreach (Match m in HandlerSubscription.Matches(code))
                names.Add(m.Groups[1].Value);
            return names.ToList();
        }

        /// <summary>
        /// The page-gate shape for one page's RAW sources, or null. THE SINGLE CLASSIFIER: this
        /// round's own first cut had the analyser stripping comments and the sanity check not, and
        /// the two disagreed about 29 pages - a divergence that made the census toothless while
        /// every assertion still passed. Both callers go through here now.
        /// </summary>
        internal static string? PageGateShapeFor(string rawMarkup, string rawCodeBehind)
        {
            string markup = Strip(rawMarkup);
            return PageLevelGateShape(markup, GatedMembers(markup + "\n" + Strip(rawCodeBehind)));
        }

        /// <summary>The census for ONE page, from its raw sources. Internal to the tests so the
        /// mutation proofs drive the same code path the tree scan does.
        ///
        /// <para>⚠ TRIPWIRE, NOT A GUARANTEE (critic C15): the handlers, their bodies and their gates are read from
        /// characters. With <paramref name="ilArm"/> (lane bundle-census-blind-spots M2, critic C2) a handler's calls are
        /// <see cref="MutatingCalls"/> of its text body UNION its <see cref="IlWrites"/> from the compiled page type, when
        /// the file exists on disk and <see cref="InjectedServiceIl.ComponentType"/> is not null (null = this build
        /// Content-Removes the file). A real file that maps to no type THROWS. The IL arm runs only where
        /// <see cref="MemberBody"/> found the handler, so a handler the text cannot declare is still invisible to it. An
        /// IL write is covered when the text body of ANY page method on its IL path is gated (critic C14). The synthetic
        /// facts (path Pages/Probe.razor) pass ilArm: false explicitly.</para>
        /// </summary>
        internal static List<HandlerFinding> AnalysePage(string path, string rawMarkup, string rawCodeBehind, bool ilArm = true)
            => AnalysePageCore(path, rawMarkup, rawCodeBehind, ilArm, null, null);

        /// <param name="reviewedSeen">When not null, every <see cref="IlReviewedMembers"/> entry an UNCOVERED handler reaches
        /// is added here (the stale rule of <see cref="TheIlReviewedRegisterHasNoStaleEntries"/>).</param>
        private static List<HandlerFinding> AnalysePageCore(string path, string rawMarkup, string rawCodeBehind, bool ilArm,
                                                            List<(string Handler, IlWrite Write)>? ilRows,
                                                            ISet<string>? reviewedSeen)
        {
            string markup = Strip(rawMarkup);
            string code = markup + "\n" + Strip(rawCodeBehind);
            var gated = GatedMembers(code);

            var findings = new List<HandlerFinding>();
            if (PageGateShapeFor(rawMarkup, rawCodeBehind) != null) return findings;

            var ilType = ilArm ? IlComponentFor(path) : null;

            var handlers = new SortedSet<string>(ActionHandlers(markup), StringComparer.Ordinal);
            foreach (var subscribed in SubscribedHandlers(code)) handlers.Add(subscribed);

            foreach (var handler in handlers)
            {
                string? body = MemberBody(code, handler);
                if (body == null) continue;   // the IL arm too: it runs only where the text found the handler

                var calls = new List<string>();
                if (!IsCovered(body, gated)) calls.AddRange(MutatingCalls(body));

                if (ilType != null)
                    foreach (var w in IlWrites(ilType, handler))
                    {
                        if (PathCovered(w, ilType, code, gated)) continue;
                        if (IlReviewedMembers.ContainsKey(w.Member)) { reviewedSeen?.Add(w.Member); continue; }   // row 12
                        ilRows?.Add((handler, w));
                        if (!calls.Contains(w.Member, StringComparer.Ordinal)) calls.Add(w.Member);
                    }

                if (calls.Count == 0) continue;
                findings.Add(new HandlerFinding(path, handler, calls));
            }
            return findings;
        }

        private static bool IsCovered(string body, ISet<string> gated) =>
            AnyGate.IsMatch(body) || gated.Any(g => Regex.IsMatch(body, @"\b" + Regex.Escape(g) + @"\b"));

        /// <summary>Critic C14: an IL write is covered when the TEXT body of any page method on its IL path is gated
        /// (the handler, or a private page method it calls that carries the gate itself).</summary>
        private static bool PathCovered(IlWrite w, Type component, string code, ISet<string> gated)
        {
            foreach (var m in w.Path)
            {
                if (m.DeclaringType == null || U3IlGraph.Root(m.DeclaringType) != component) continue;
                var body = MemberBody(code, m.Name);
                if (body != null && IsCovered(body, gated)) return true;
            }
            return false;
        }

        /// <summary>The compiled type for a REAL page file, or null for a path with no file on disk (a synthetic probe)
        /// or one this build Content-Removes. A real file with no type throws (<see cref="InjectedServiceIl.ComponentType"/>).</summary>
        private static Type? IlComponentFor(string path)
        {
            var full = Path.Combine(RawPassedScan.RepoRoot().FullName, path.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(full) ? InjectedServiceIl.ComponentType(path) : null;
        }

        // ── The IL arm (lane bundle-census-blind-spots M2; critic C2, C4, C5, C14) ───────────────────

        /// <summary>
        /// PHASE 2 (critic C5, ruling R5; phase-2 rows P1-P14, 2026-11-13). True: the IL arm decides the tree census
        /// (<see cref="CensusMutatingHandlers"/>, so <see cref="EveryMutatingHandlerIsGatedOrRegistered"/> and the stale-entry
        /// and discharge checks read the text net UNION the IL arm). Phase 1 measured 68 uncovered rows on 23 handlers; each
        /// real write is gated (<see cref="CensusBlindSpotsGatedHandlers"/>) or has a <see cref="HandlersRegisteredUngated"/>
        /// row, and each other member an uncovered handler reaches has an <see cref="IlReviewedMembers"/> reason.
        /// </summary>
        internal const bool IlArmGatesTheTreeCensus = true;

        /// <summary>
        /// REVIEWED MEMBERS (phase-2 row P7; RENAMED from IlReviewedNonWriting: an audit append IS a write, so each entry says
        /// what the member does, read from its body, not that it writes nothing). <c>Type.Member</c> as the IL arm keys it.
        /// A member here is not counted by the IL arm (row 12), on a handler or on a read-only page (the twin, P8). An entry
        /// that no uncovered handler and no read-only page reaches fails <see cref="TheIlReviewedRegisterHasNoStaleEntries"/>.
        /// Not one of them writes a server, a credential, a setting or a store a reader acts on; a member that did would be a
        /// gate or a register row, never an entry here.
        /// </summary>
        private static readonly Dictionary<string, string> IlReviewedMembers = new(StringComparer.Ordinal)
        {
            // Audit appends: one Enqueue of an AuditLogEntry, the trail that records the act itself.
            ["AuditLogService.LogExportOperation"] = "Appends one ExportOperation audit row (AuditLogService.cs:2473).",
            ["AuditLogService.LogSecurityEvent"] = "Appends one SecurityEvent audit row (AuditLogService.cs:2459).",
            ["AuditLogService.LogComplianceReportExported"] = "Appends one ComplianceReportExported audit row (AuditLogService.cs:2495).",
            ["AuditLogService.LogSessionEvent"] = "Appends one SessionEvent audit row (AuditLogService.cs:2578).",

            // Reads, probes and computations on the tree census's handlers.
            ["EnvironmentDiscoveryService.DiscoverAsync"] =
                "Walks the network from a seed server probing the SQL instances it reaches and hands each TopologyDelta to the "
                + "caller's onDelta callback (EnvironmentDiscoveryService.cs:130); it stores nothing. The catalogue write is "
                + "the page's own, in its text, where the text net reads it.",
            ["HistoricalPerformanceService.TryGetHourlyWaitStats"] =
                "Reads the hourly rollup rows and returns them with whether the read failed, as a HistoryRead "
                + "(HistoricalPerformanceService.cs:412; lane bundle-history-stores-honest); writes nothing.",
            ["HistoricalPerformanceService.TryGetCpuHistory"] =
                "Reads one server's hourly or daily CPU history rows and returns them with whether the read failed, as a "
                + "HistoryRead (HistoricalPerformanceService.TryGetCpuHistory; lane resource-history-capture); writes nothing.",
            ["HistoricalPerformanceService.TryGetDriveVolumes"] =
                "Reads the drives one server has hourly or daily drive history rows for, and the newest drive read's status, and "
                + "returns them with whether the read failed, as a HistoryRead (HistoricalPerformanceService.TryGetDriveVolumes; "
                + "lane live-timeline-drive-capture-4c); writes nothing.",
            ["HistoricalPerformanceService.TryGetDriveHistory"] =
                "Reads one drive's hourly or daily drive history rows for one server and returns them with whether the read failed, "
                + "as a HistoryRead (HistoricalPerformanceService.TryGetDriveHistory; lane live-timeline-drive-capture-4c); writes nothing.",
            ["HistoricalPerformanceService.TryGetOwnImpactHours"] =
                "Reads one server's own-impact hour rows and returns them with whether the read failed, as a HistoryRead "
                + "(HistoricalPerformanceService.TryGetOwnImpactHours; Scheduler Health's own impact card through OwnImpactView; "
                + "lane service-heavy-collectors-cadence-and-history-size, Part G, C2-09); writes nothing.",
            ["PerformanceBaselineService.DetectAnomaliesAsync"] =
                "Reads the stored baseline (GetBaseline) and the hourly rollups and returns the anomaly points "
                + "(PerformanceBaselineService.cs:306); writes nothing.",
            ["PremiumConsolidationEngine.AnalyzeAsync"] =
                "Probes the estate (_probe.ProbeEstateAsync) and prices the consolidation plan it returns "
                + "(PremiumConsolidationEngine.cs:54); writes nothing.",
            ["PrintService.PrintViaBrowserAsync"] =
                "window.print in the caller's own browser through JS interop, plus one ExportOperation audit row "
                + "(PrintService.cs:266).",

            // Reads on the read-only pages (the twin, P8).
            // Lane live-session-sampler (2026-11-20): Pages/SessionsTimeline.razor's subscription.
            ["LiveSessionSampler.Subscribe"] =
                "Adds this viewer to the process-wide sampler of one server (LiveSessionSampler.Subscribe). The sampler's batch "
                + "only SELECTs DMVs (S10), runs only while a subscriber is watching (S1), and keeps its samples in this "
                + "process's memory; it writes no server, no file and no setting.",
            ["AccessSurfaceService.AnalyzeAsync"] =
                "Reads one server's principals and permissions through AccessSurfaceCollector and returns the analysed paths "
                + "(AccessSurfaceService.cs:44); stores nothing.",
            ["IBundleAccessor.TryGetReportAsset"] = "A lookup in the loaded bundle manifest under its lock; null on Free (BundleAccessor.cs:406).",
            ["IBundleAccessor.EnumerateReportHandles"] = "Lists the loaded bundle manifest's report keys under its lock (BundleAccessor.cs:420).",
            ["IAuditOutputScanner.ScanAsync"] =
                "Parses the sp_Blitz and sp_triage CSVs already in the output folder (AuditOutputScanner.cs:224, Scan :227); "
                + "writes nothing.",
            ["IBlitzDashboardService.Build"] = "Builds the dashboard data from the check catalogue and the files it is given (BlitzDashboardService.cs:164).",
            ["ForecastService.ForecastAllInstancesAsync"] =
                "Reads the cached time series of each instance and fits a linear forecast (ForecastService.cs:110); writes nothing.",
            ["ConsolidationAnalysisService.AnalyzeAsync"] =
                "Probes the estate (ProbeEstateAsync) and computes the consolidation report it returns (ConsolidationAnalysisService.cs:60).",
            ["CodeHotspotsCacheService.ComputeDeltaDatabases"] = CodeHotspotsDeltaReason,
            ["CodeHotspotsCacheService.ComputeDeltaObjects"] = CodeHotspotsDeltaReason,
            ["CodeHotspotsCacheService.ComputeDeltaStatements"] = CodeHotspotsDeltaReason,
            ["CodeHotspotsCacheService.ComputeDeltaLeftOut"] = CodeHotspotsDeltaReason,
            ["ISeatRegister.Filter"] =
                "Splits instance names into seated and excluded (SeatRegister.cs:701). Its RefreshIfStale reloads this "
                + "process's snapshot of the seat store when the store's version moved: a read of the store, never a write to it.",
            ["ComplianceScoreService.ComputeScorecard"] = "Scores a framework's control families from the results it is given (ComplianceScoreService.cs:86).",
            ["AssessmentRehydrationService.EnsureLastRunLoaded"] =
                "Only when the process-wide QuickCheckStateService holds no run (not run, not running, no results), reloads the "
                + "last stored run from governance history into it (AssessmentRehydrationService.cs:66, :75). It hydrates shared "
                + "memory from this install's own store, the class the Load reader prefix is excused for; it writes no store.",
            ["HealthMetricsCollectorService.CollectServerAsync"] =
                "Refreshes one server's entry in HealthCheckService's process-wide health cache (GetHealthStatusAsync, "
                + "HealthCheckService.cs:253, the entry the background collector refreshes) from reads of that server "
                + "(HealthMetricsCollectorService.cs:180); no store and no server is written.",
            ["RbacService.DescribeEnforcementPosture"] = "Describes the access-control posture under its lock (RbacService.cs:1466); writes nothing.",
            ["PrincipalTraceService.SweepEstateAsync"] =
                "Traces every enabled server's principals within its budgets and returns the snapshot "
                + "(PrincipalTraceService.cs:95); persists nothing.",
            ["IGovernanceService.ComputeIndicativeAsync"] = "Computes an indicative governance score from the results it is given (GovernanceService.cs:85).",
        };

        private const string CodeHotspotsDeltaReason =
            "Aggregates the statement deltas between this process's cached plan-cache snapshots at one grain "
            + "(CodeHotspotsCacheService.cs:750-787, MovedStatements builds a local list); writes nothing.";

        /// <summary>Row 12's stale half (P7): every <see cref="IlReviewedMembers"/> entry is reached by an uncovered handler
        /// of the tree census or by a read-only page's twin arm in this build.</summary>
        [Fact]
        public void TheIlReviewedRegisterHasNoStaleEntries()
        {
            if (ProductBuildProfile.IsCommunity) { _out.WriteLine(StaleCheckSkippedInCommunity("IlReviewedMembers", IlReviewedMembers.Count)); return; }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            CensusMutatingHandlers(seen);
            foreach (var entry in ReadOnlySurfaces) TwinIlWrites(entry, seen);

            var stale = IlReviewedMembers.Keys.Where(k => !seen.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            Assert.True(stale.Count == 0,
                "IlReviewedMembers entries no uncovered handler and no read-only page reaches any more; remove them:\n  "
                + string.Join("\n  ", stale));
        }

        /// <summary>The twin (P8): the IL arm over the WHOLE compiled page type of a <see cref="ReadOnlySurfaces"/> entry (every
        /// declared method but constructors and compiler-generated ones), minus <see cref="IlReviewedMembers"/>, which are
        /// added to <paramref name="reviewedSeen"/> when it is not null. Empty for a page this build Content-Removes.</summary>
        private static List<string> TwinIlWrites(string entry, ISet<string>? reviewedSeen)
        {
            var found = new List<string>();
            var type = IlComponentFor(entry);
            if (type == null) return found;
            var names = I1ConfigStoreAnalyzer.DeclaredMethods(type)
                .Where(m => !InjectedServiceIl.IsCompilerGenerated(m) && m is not ConstructorInfo)
                .Select(m => m.Name).Distinct(StringComparer.Ordinal);
            foreach (var member in names.SelectMany(n => IlWrites(type, n)).Select(w => w.Member).Distinct(StringComparer.Ordinal))
            {
                if (IlReviewedMembers.ContainsKey(member)) { reviewedSeen?.Add(member); continue; }
                found.Add(member);
            }
            return found;
        }

        /// <summary>A shared write a handler reaches: <c>Type.Member</c> (<c>Type.P=</c> for a setter or a static field
        /// store) and the IL path, handler first, the method holding the call last (person-written methods; a lambda or
        /// state machine folds to its owner).</summary>
        internal sealed record IlWrite(string Member, IReadOnlyList<MethodBase> Path)
        {
            public string PathText => string.Join(" -> ", Path.Select(m => m.Name));
        }

        /// <summary>
        /// Every write on a SHARED service the handler named <paramref name="handler"/> (all overloads) reaches, from the
        /// compiled component type. STRUCTURE: decoded instructions resolved to members.
        ///
        /// <para>REACH: each method's <see cref="InjectedServiceIl.Pieces"/> (own body, state-machine MoveNext, ldftn'd
        /// lambdas); the component's own methods it calls, and static product methods (walked, never themselves a write),
        /// depth at most 3; and the <see cref="InjectedServiceIl.HelperEdges"/> reach (inside a product method handed an
        /// injected shared service T, the calls on T).</para>
        ///
        /// <para>SHARED: a product type registered Singleton in AddSharedServices (<see cref="SharedContainer"/>), or an
        /// UNREGISTERED product type that is an <c>[Inject]</c> declared type of the component or the type argument of a
        /// <c>GetService(typeof(T))</c> / <c>GetRequiredService&lt;T&gt;</c> in the reach. A call counts when
        /// <see cref="InjectedServiceIl.IsCallOn"/> a shared type and it is a setter (<c>P=</c>) or an ordinary method whose
        /// name does not start with a <see cref="ReaderPrefixes"/> entry (the SAME array). Getters, event accessors and
        /// object members never count. Any other unregistered product type counts only for a SETTER whose receiver
        /// (<see cref="InjectedServiceIl.ArgumentPusher"/>) is a call on a shared type
        /// (<c>ConnectionManager.CurrentServer.Database = x</c>). An <c>stsfld</c> to a product static field in the reach is
        /// a write <c>Type.Field=</c> (process-wide state); a static READONLY field is not (only its type initialiser can
        /// store it).</para>
        ///
        /// <para>NOT COUNTED, each a stated limit (critic C5, ruling R2): per-circuit services (Scoped or Transient: the
        /// three *ViewState hold one caller's selection; per-circuit writes are the text net's job); constructors
        /// (<c>newobj</c>), operators (<c>op_*</c>), compiler-generated members (a name containing <c>&lt;</c>), calls whose
        /// declaring type is the component or a type nested in it; a model edited from a local or a field; a framework
        /// receiver (<c>Nav.NavigateTo</c>, <c>JS.InvokeVoidAsync</c>).</para>
        ///
        /// <para>The product census: this overload reads <see cref="U3IlGraph.Product"/> and the shared container's
        /// registrations (<see cref="SharedProductTypes"/>, <see cref="SharedContainer.Of"/>). The core below takes them as
        /// arguments (fix round 1, FR2) so the specimen facts (<see cref="IlWriteArm_StaticFieldStore_IsAWrite"/> and its
        /// siblings) drive the same code over the TEST assembly's graph, where no registration exists.</para>
        /// </summary>
        internal static List<IlWrite> IlWrites(Type component, string handler) =>
            IlWrites(U3IlGraph.Product(), component, handler, SharedProductTypes(), SharedContainer.Of);

        /// <summary>The <see cref="IlWrites(Type, string)"/> core over <paramref name="g"/>'s assembly ("product" below
        /// means that assembly): <paramref name="singletons"/> are the registered shared types, <paramref name="sharingOf"/>
        /// classifies any type (Unregistered, PerCircuit or Singleton).</summary>
        internal static List<IlWrite> IlWrites(U3IlGraph g, Type component, string handler, IEnumerable<Type> singletons,
                                               Func<Type, SharedContainer.Sharing> sharingOf)
        {
            bool InAsm(Type? t) => t != null && t.Assembly == g.Asm;
            var shared = new HashSet<Type>(singletons);
            var injectedShared = new List<Type>();
            foreach (var (_, t) in InjectedServiceIl.Injected(component, g))
            {
                if (!InAsm(t)) continue;
                var sharing = sharingOf(t);
                if (sharing == SharedContainer.Sharing.PerCircuit) continue;
                if (sharing == SharedContainer.Sharing.Unregistered) shared.Add(t);
                if (!injectedShared.Contains(t)) injectedShared.Add(t);
            }

            // Pass 1: the reach, as (piece, path, only-calls-on-this-type or null for all shared calls).
            var units = new List<(MethodBase Piece, List<MethodBase> Path, Type? Only)>();
            var visited = new HashSet<(MethodBase, Type?)>();

            void Collect(MethodBase m, List<MethodBase> path, int depth, Type? only)
            {
                if (!visited.Add((m, only))) return;
                foreach (var piece in InjectedServiceIl.Pieces(m, g))
                {
                    units.Add((piece, path, only));
                    if (depth >= 3) continue;
                    foreach (var c in g.CallsOf(piece))
                    {
                        var callee = InjectedServiceIl.Def(c.Callee);
                        if (!g.IsProduct(callee) || InjectedServiceIl.IsCompilerGenerated(callee) || callee.DeclaringType == null) continue;
                        var onComponent = U3IlGraph.Root(callee.DeclaringType) == component;
                        var next = new List<MethodBase>(path) { callee };
                        if (only == null && (onComponent || (callee.IsStatic && !IsExtension(callee))))
                        {
                            Collect(callee, next, depth + 1, null);
                            continue;
                        }
                        if (onComponent) continue;
                        foreach (var t in only == null ? injectedShared : new List<Type> { only })
                            if (InjectedServiceIl.TakesT(callee, t)) Collect(callee, next, depth + 1, t);
                    }
                }
            }

            foreach (var root in I1ConfigStoreAnalyzer.DeclaredMethods(component).Where(m => m.Name == handler))
                Collect(root, new List<MethodBase> { root }, 0, null);

            // Located services: an unregistered product type handed to GetService(typeof(T)) or GetRequiredService<T>.
            var bodies = units.Select(u => u.Piece).Distinct().ToDictionary(p => p, p => InjectedServiceIl.Decode(p));
            foreach (var body in bodies.Values)
            {
                if (body == null) continue;
                for (var k = 0; k < body.Ins.Count; k++)
                {
                    Type? located = null;
                    if (body.Ins[k].Op == OpCodes.Ldtoken) located = body.TypeAt(k);
                    else if (body.CalleeAt(k) is MethodInfo mi && mi.IsGenericMethod
                             && (mi.Name == "GetRequiredService" || mi.Name == "GetService"))
                        located = mi.GetGenericArguments().FirstOrDefault();
                    if (located != null && InAsm(located)
                        && sharingOf(located) == SharedContainer.Sharing.Unregistered
                        && (body.Ins[k].Op != OpCodes.Ldtoken || LocatesByType(body, k)))
                        shared.Add(located);
                }
            }

            // Pass 2: the writes.
            var writes = new List<IlWrite>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Add(string member, List<MethodBase> path)
            {
                if (seen.Add(member)) writes.Add(new IlWrite(member, path));
            }

            foreach (var (piece, path, only) in units)
            {
                var body = bodies[piece];
                if (body == null) continue;
                for (var k = 0; k < body.Ins.Count; k++)
                {
                    var op = body.Ins[k].Op;
                    if (op == OpCodes.Stsfld && only == null)
                    {
                        var f = body.FieldAt(k);
                        // A static READONLY field can be stored only by its type initialiser: set once, not a write.
                        if (f?.DeclaringType != null && InAsm(f.DeclaringType) && !f.Name.Contains('<')
                            && !f.IsInitOnly
                            && !f.DeclaringType.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false))
                            Add(InjectedServiceIl.ShortName(f.DeclaringType) + "." + f.Name + "=", path);
                        continue;
                    }
                    if (op != OpCodes.Call && op != OpCodes.Callvirt) continue;
                    var callee = body.CalleeAt(k);
                    if (callee?.DeclaringType == null || !CountsAsAWrite(callee, component)) continue;

                    Type? on = only != null
                        ? (InjectedServiceIl.IsCallOn(callee, only) ? only : null)
                        : shared.FirstOrDefault(t => InjectedServiceIl.IsCallOn(callee, t));
                    if (on != null)
                    {
                        Add(KeyType(callee) + "." + InjectedServiceIl.Member(callee), path);
                        continue;
                    }

                    // Row 16: a setter on an unregistered model whose receiver comes from a call on a shared type.
                    if (only == null && InjectedServiceIl.IsSetter(callee) && InAsm(callee.DeclaringType)
                        && sharingOf(callee.DeclaringType) == SharedContainer.Sharing.Unregistered)
                    {
                        int args;
                        try { args = callee.GetParameters().Length; } catch (Exception) { continue; }
                        var r = InjectedServiceIl.ArgumentPusher(body, k, args);
                        if (r is { } ri && (body.Ins[ri].Op == OpCodes.Call || body.Ins[ri].Op == OpCodes.Callvirt)
                            && body.CalleeAt(ri) is { } rc && shared.Any(t => InjectedServiceIl.IsCallOn(rc, t)))
                            Add(KeyType(callee) + "." + InjectedServiceIl.Member(callee), path);
                    }
                }
            }
            return writes;
        }

        private static bool IsExtension(MethodBase m) =>
            m.IsStatic && m.IsDefined(typeof(System.Runtime.CompilerServices.ExtensionAttribute), false);

        /// <summary>The ldtoken at k is a <c>typeof(T)</c> handed to a service locator (GetTypeFromHandle, then a
        /// GetService or GetRequiredService call within the next few instructions).</summary>
        private static bool LocatesByType(InjectedServiceIl.IlBody body, int k)
        {
            for (var j = k + 1; j < body.Ins.Count && j <= k + 4; j++)
                if (body.CalleeAt(j) is { } c && (c.Name == "GetService" || c.Name == "GetRequiredService")) return true;
            return false;
        }

        /// <summary>A setter, or an ordinary method whose name does not start with a <see cref="ReaderPrefixes"/> entry;
        /// never a getter, an event accessor, a constructor, an operator, a compiler-generated member, a static method that
        /// is not an extension, or a member of the component itself.</summary>
        private static bool CountsAsAWrite(MethodBase callee, Type component)
        {
            if (callee is ConstructorInfo || callee.DeclaringType == null) return false;
            if (U3IlGraph.Root(callee.DeclaringType) == component) return false;
            if (callee.Name.StartsWith("op_", StringComparison.Ordinal) || callee.Name.Contains('<')) return false;
            if (callee.IsStatic && !IsExtension(callee)) return false;
            if (InjectedServiceIl.IsGetterOrAccessor(callee)) return false;
            if (InjectedServiceIl.IsSetter(callee)) return true;
            if (callee.IsSpecialName) return false;
            return !ReaderPrefixes.Any(p => callee.Name.StartsWith(p, StringComparison.Ordinal));
        }

        private static string KeyType(MethodBase callee)
        {
            if (IsExtension(callee))
            {
                var ps = callee.GetParameters();
                if (ps.Length > 0) return InjectedServiceIl.ShortName(ps[0].ParameterType);
            }
            return InjectedServiceIl.ShortName(callee.DeclaringType!);
        }

        private static HashSet<Type>? _sharedProductTypes;

        /// <summary>Every product type registered Singleton (ServiceType or ImplementationType) in the shared container;
        /// a fresh copy each call, so a caller may add its own unregistered injected or located types.</summary>
        private static HashSet<Type> SharedProductTypes()
        {
            _sharedProductTypes ??= new HashSet<Type>(SharedContainer.Descriptors()
                .Where(d => d.Lifetime == Microsoft.Extensions.DependencyInjection.ServiceLifetime.Singleton)
                .SelectMany(d => new[] { d.ServiceType, d.ImplementationType })
                .Where(t => t != null && InjectedServiceIl.IsProduct(t))
                .Select(t => t!));
            return new HashSet<Type>(_sharedProductTypes);
        }

        // ── Lane bundle-census-blind-spots M2: the IL arm's own facts ────────────────────────────

        /// <summary>
        /// MEASURE (critic C5; kept in phase 2 as an information fact): asserts nothing. Prints, for every handler on the pages the tree census reads (a
        /// gate somewhere in the file, no page-level gate), each IL write the text coverage rules (C14 path coverage
        /// included) leave UNCOVERED, as (page::handler, Type.Member, IL path), and writes the same list as JSON beside the
        /// test assembly (il-write-arm-measure.json). Also prints the twin measure: the IL arm over the WHOLE page type of
        /// each <see cref="ReadOnlySurfaces"/> entry. The orchestrator writes the phase-2 rows from this list.
        /// </summary>
        [Fact]
        public void IlWriteArm_Measure_PrintsUncoveredWrites()
        {
            var rows = new List<Dictionary<string, string>>();
            var skipped = new List<string>();
            foreach (var page in EnumerateRoutablePages())
            {
                var (markup, code) = ReadSources(page.Path);
                if (markup == null) continue;
                if (!HasAnyGate(Strip(markup) + Strip(code!))) continue;
                if (IlComponentFor(page.Path) == null) { skipped.Add(page.Path); continue; }

                var ilRows = new List<(string Handler, IlWrite Write)>();
                var textOnly = AnalysePageCore(page.Path, markup, code!, false, null, null).Select(f => f.Handler).ToHashSet(StringComparer.Ordinal);
                AnalysePageCore(page.Path, markup, code!, true, ilRows, null);
                foreach (var (handler, w) in ilRows)
                    rows.Add(new Dictionary<string, string>
                    {
                        ["handler"] = page.Path + "::" + handler,
                        ["member"] = w.Member,
                        ["path"] = w.PathText,
                        ["textNetNamesHandler"] = textOnly.Contains(handler) ? "yes" : "no",
                        ["registered"] = HandlersRegisteredUngated.ContainsKey(page.Path + "::" + handler) ? "yes" : "no",
                    });
            }

            _out.WriteLine($"IL WRITE ARM (information; IlReviewedMembers excluded): {rows.Count} uncovered (handler, member) rows on "
                           + $"{rows.Select(r => r["handler"]).Distinct().Count()} handlers; IL arm skipped (removed in this build): "
                           + (skipped.Count == 0 ? "none" : string.Join(", ", skipped)));
            foreach (var r in rows)
                _out.WriteLine($"  {r["handler"]} | {r["member"]} | {r["path"]} | text-net-names-it={r["textNetNamesHandler"]} registered={r["registered"]}");
            var members = rows.Select(r => r["member"]).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal).ToList();
            _out.WriteLine($"DISTINCT MEMBERS ({members.Count}) outside IlReviewedMembers:");
            foreach (var m in members) _out.WriteLine("  " + m);

            // The twin (TheReadOnlyListIsActuallyReadOnly), measured not assumed: the arm over the whole page type.
            var twin = ReadOnlySurfaces.SelectMany(entry => TwinIlWrites(entry, null).Select(m => entry + " -> " + m)).ToList();
            _out.WriteLine($"TWIN TheReadOnlyListIsActuallyReadOnly with the IL arm over the whole page type: {twin.Count} hit(s)");
            foreach (var t in twin) _out.WriteLine("  " + t);

            var json = JsonSerializer.Serialize(new { rows, members, skipped, twin }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "il-write-arm-measure.json"), json);
        }

        /// <summary>
        /// Critic C1, the mapping: every routable page and every shell component on disk maps to its ONE compiled type, or
        /// is Content-Removed from this build. Rows: (a) a page compiled in this build maps to its type; (b, c) in full and
        /// in community every page this build removes maps to null (a private-only page in full, a community-removed page
        /// or FullAuditUpsellPill in community); in full+private the remove list is an upper bound
        /// (<see cref="InjectedServiceIl.RemovedPagesInThisBuild"/>), so only the mapping above is asserted there; (d) a
        /// path in no remove list with no type throws.
        /// </summary>
        [Fact]
        public void EveryRoutablePageAndShellComponentMapsToItsCompiledType()
        {
            var unmapped = new List<string>();
            var removed = InjectedServiceIl.RemovedPagesInThisBuild();
            foreach (var rel in EnumerateRoutablePages().Select(p => p.Path).Concat(ShellSurfaceRegistry.ShellComponents)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var t = InjectedServiceIl.ComponentType(rel);
                    if (t == null && !removed.Contains(rel)) unmapped.Add(rel + " -> null, yet not removed in this build");
                }
                catch (InvalidOperationException ex) { unmapped.Add(rel + " -> " + ex.Message); }
            }
            Assert.True(unmapped.Count == 0, "These files map to no compiled type:\n  " + string.Join("\n  ", unmapped));

            // (a)
            Assert.Equal("SQLTriage.Pages.Settings", InjectedServiceIl.ComponentType("Pages/Settings.razor")?.FullName);
            // (b, c)
            if (!ProductBuildProfile.PrivateCondition)
                foreach (var rel in removed) Assert.Null(InjectedServiceIl.ComponentType(rel));
            // (d)
            Assert.Throws<InvalidOperationException>(() => InjectedServiceIl.ComponentType("Pages/NoSuchPage_BundleCensusBlindSpots.razor"));
        }

        /// <summary>
        /// Rows 2 and 2b (ruling R2): a write on a per-circuit service is NOT counted, and a write on a shared one IS.
        /// QuickCheck's <c>SetFilterFromCard</c> writes <c>View.SelectedFilter</c> on <c>QuickCheckViewState</c> (AddScoped);
        /// its <c>RunChecks</c> writes <c>State.StatusMessage</c> on <c>QuickCheckStateService</c> (AddSingleton,
        /// process-wide by design). Mutation M2-d (the filter widened to any registration) turns this RED. A
        /// <c>View.</c> write, never a <c>State.</c> write, carries the negative half.
        /// </summary>
        [Fact]
        public void ThePerCircuitFilterIsRead_AViewStateWriteIsNotAWriteAndAStateWriteIs()
        {
            var quickCheck = InjectedServiceIl.ComponentType("Pages/QuickCheck.razor");
            Assert.NotNull(quickCheck);

            Assert.Contains(IlWrites(quickCheck!, "RunChecks"), w => w.Member == "QuickCheckStateService.StatusMessage=");
            Assert.DoesNotContain(IlWrites(quickCheck!, "SetFilterFromCard"), w => w.Member.StartsWith("QuickCheckViewState.", StringComparison.Ordinal));
        }

        // ── Fix round 1 (FR2, FR5 C14): the arm's own specimens, over the TEST assembly's graph ──────────
        // Specimens: Tests/SQLTriage.Tests/IlWriteArmSpecimens.cs (top-level types; why, in its header). No registration
        // exists in the test assembly, so these facts hand the core their own singleton list and classifier.

        private static readonly Type[] SpecimenSingletons = { typeof(IlWriteArmSpecimens.SpecimenShared) };

        private static SharedContainer.Sharing SpecimenSharing(Type t) =>
            SpecimenSingletons.Contains(t) ? SharedContainer.Sharing.Singleton : SharedContainer.Sharing.Unregistered;

        private static List<IlWrite> SpecimenWrites(string handler) =>
            IlWrites(U3IlGraph.For(typeof(IlWriteArmSpecimens.SpecimenPage).Assembly), typeof(IlWriteArmSpecimens.SpecimenPage),
                     handler, SpecimenSingletons, SpecimenSharing);

        /// <summary>FR2 row (a): an <c>stsfld</c> to a static field is the write <c>Type.Field=</c>. Mutant G2-stsfld
        /// (the arm's Add removed) turns this RED.</summary>
        [Fact]
        public void IlWriteArm_StaticFieldStore_IsAWrite()
        {
            Assert.Contains(SpecimenWrites(nameof(IlWriteArmSpecimens.SpecimenPage.WriteStatic)), w => w.Member == "SpecimenStatics.Cache=");
        }

        /// <summary>FR2 rows (b) and (c), row 16 of the brief: a setter on an unregistered model whose receiver is a getter
        /// on a SHARED type is a write (<c>Shared.Current.Name = x</c>); the same setter on a model in a local is not.
        /// Mutant G2-row16 (the receiver test made never true) turns this RED.</summary>
        [Fact]
        public void IlWriteArm_ModelSetterOnASharedReceiver_IsAWrite_OnALocal_IsNot()
        {
            Assert.Contains(SpecimenWrites(nameof(IlWriteArmSpecimens.SpecimenPage.WriteThroughShared)), w => w.Member == "SpecimenModel.Name=");
            Assert.DoesNotContain(SpecimenWrites(nameof(IlWriteArmSpecimens.SpecimenPage.WriteLocalModel)), w => w.Member == "SpecimenModel.Name=");
        }

        /// <summary>FR2 rows (d) and (e): an unregistered type handed to <c>GetService(typeof(T))</c> is shared, so a call
        /// on it is a write; the same call on that type when the handler neither injects nor locates it is not. Mutant
        /// G2-located (the located type never added) turns this RED.</summary>
        [Fact]
        public void IlWriteArm_LocatedService_IsAWrite_AnUnlocatedOne_IsNot()
        {
            Assert.Contains(SpecimenWrites(nameof(IlWriteArmSpecimens.SpecimenPage.LocateAndSave)), w => w.Member == "SpecimenLocated.Save");
            Assert.DoesNotContain(SpecimenWrites(nameof(IlWriteArmSpecimens.SpecimenPage.SaveUnlocated)), w => w.Member == "SpecimenLocated.Save");
        }

        /// <summary>FR5, critic C14: an IL write is covered when the text body of ANY page method on its IL path is gated.
        /// The specimen's handler names only a relay that holds no gate, so the handler's own text does not cover it
        /// (asserted first); the relay names the gated method, so the path does. Mutant G2-pathc14 (only the handler
        /// read) turns this RED.</summary>
        [Fact]
        public void IlWriteArm_PathCoverage_ReadsEveryPageMethodOnThePath()
        {
            var component = typeof(IlWriteArmSpecimens.SpecimenPage);
            const string handler = nameof(IlWriteArmSpecimens.SpecimenPage.GuardedThroughHelper);
            var code = Strip(File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "IlWriteArmSpecimens.cs")));
            var gated = GatedMembers(code);

            var w = SpecimenWrites(handler).FirstOrDefault(x => x.Member == "SpecimenShared.Save");
            Assert.True(w != null, "the arm must see the guarded write SpecimenShared.Save");
            _out.WriteLine("path: " + w!.PathText);
            var handlerBody = MemberBody(code, handler);
            Assert.NotNull(handlerBody);
            Assert.False(IsCovered(handlerBody!, gated), "premise: the handler's own text must not cover the write");
            Assert.True(PathCovered(w, component, code, gated), "a gated page method on the IL path must cover the write: " + w.PathText);
        }


        /// <summary>Every ungated mutating handler in the tree. Pages with no gate at all are left
        /// to the FILE-level census and its reviewed lists: this round is about the pages that pass
        /// that census while hiding an ungated handler behind a gated one.</summary>
        internal static List<HandlerFinding> CensusMutatingHandlers(ISet<string>? reviewedSeen = null)
        {
            var findings = new List<HandlerFinding>();
            foreach (var page in EnumerateRoutablePages())
            {
                var (markup, code) = ReadSources(page.Path);
                if (markup == null) continue;
                if (!HasAnyGate(Strip(markup) + Strip(code!))) continue;
                findings.AddRange(AnalysePageCore(page.Path, markup, code!, IlArmGatesTheTreeCensus, null, reviewedSeen));
            }
            return findings;
        }

        private static (string? Markup, string? CodeBehind) ReadSources(string relativePath)
        {
            var full = Path.Combine(RawPassedScan.RepoRoot().FullName,
                                    relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) return (null, null);
            return (File.ReadAllText(full), File.Exists(full + ".cs") ? File.ReadAllText(full + ".cs") : "");
        }

        // ── Scanner ──────────────────────────────────────────────────────

        internal sealed record RoutablePage(string Path, string Route, bool HasGate, string? Permission);

        /// <summary>
        /// Every .razor file carrying an <c>@page</c> directive, with whether it (or its
        /// code-behind) contains a recognised authorization gate, and which permission that gate
        /// names.
        ///
        /// <para>⚠ TRIPWIRE, NOT A GUARANTEE (critic C15): the directive and the gate are matched in CHARACTERS, so a
        /// page whose route or gate is written another way is invisible or misread here.</para>
        /// </summary>
        internal static List<RoutablePage> EnumerateRoutablePages()
        {
            var root = RawPassedScan.RepoRoot();
            var pageDirective = new Regex(@"^\s*@page\s+""([^""]+)""", RegexOptions.Multiline | RegexOptions.Compiled);

            // The gates this codebase recognises. AppUserState.IsAuthorized / IsAuthorizedWithBreakGlass
            // are the sanctioned ones; the static RbacService.HasPermission counts as A gate here
            // (it denies) even though RbacServerModeLockoutTests separately forbids new ones.
            var gate = new Regex(
                @"UserState\s*\.\s*IsAuthorized|IsAuthorizedWithBreakGlass|RbacService\.HasPermission|<AuthorizeView|@attribute\s*\[Authorize",
                RegexOptions.Compiled);
            var permission = new Regex(
                @"IsAuthorized(?:WithBreakGlass)?\s*\(\s*""([a-z_]+)""", RegexOptions.Compiled);

            var pages = new List<RoutablePage>();
            foreach (var scanRoot in new[] { "Pages", "Components" })
            {
                var dir = new DirectoryInfo(Path.Combine(root.FullName, scanRoot));
                if (!dir.Exists) continue;

                foreach (var file in dir.EnumerateFiles("*.razor", SearchOption.AllDirectories))
                {
                    var text = File.ReadAllText(file.FullName);
                    var match = pageDirective.Match(text);
                    if (!match.Success) continue;

                    // A page's gate may live in its .razor.cs — read both before deciding.
                    var codeBehind = file.FullName + ".cs";
                    if (File.Exists(codeBehind)) text += File.ReadAllText(codeBehind);

                    var perm = permission.Match(text);
                    pages.Add(new RoutablePage(
                        Path.GetRelativePath(root.FullName, file.FullName).Replace('\\', '/'),
                        match.Groups[1].Value,
                        gate.IsMatch(text),
                        perm.Success ? perm.Groups[1].Value : null));
                }
            }
            return pages;
        }

        private static string? ReadPageAndCodeBehind(string root, string relativePath)
        {
            var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) return null;
            var text = File.ReadAllText(full);
            if (File.Exists(full + ".cs")) text += File.ReadAllText(full + ".cs");
            return text;
        }

        /// <summary>
        /// Receivers whose "mutating-looking" calls do not change state outside this process.
        /// Every entry needs a reason; an unexplained entry is how a scan gets neutered.
        /// </summary>
        private static readonly Dictionary<string, string> KnownBenignReceivers = new(StringComparer.Ordinal)
        {
            ["File"] = "local export of a report the caller is already allowed to see",
            ["Directory"] = "creating the local output folder for that export",
            // ["Process"] WAS here, excused as "opening the local output folder in Explorer".
            // Removed 2026-08-02. B1 of round 4 falsified the excuse: Pages/Portal/PortalStatus's
            // OpenLastPayload is the same Process.Start(UseShellExecute) shape, and an
            // unauthenticated LAN viewer clicked it into a real process on the host (OpenWith,
            // PID 27908). Process creation is not a read, whatever the path is. The two read-only
            // pages that still do it are named in ReadOnlyProcessStartExceptions with their exact
            // call, so they are an exception somebody wrote down rather than a whole receiver
            // nobody looks at again.
            ["builder"] = "RenderTreeBuilder.AddAttribute/AddContent — building this circuit's own render tree",
            ["Debug"] = "System.Diagnostics.Debug.WriteLine — a no-op in release",
            ["Stopwatch"] = "timing",
            ["SHA256"] = "SHA256.Create() is a factory, not a write",
            ["MD5"] = "hash factory",
            ["DotNetObjectReference"] = "Create() is a JS-interop handle, not a write",
            ["Convert"] = "format conversion",
            ["Encoding"] = "format conversion",
            ["Task"] = "task combinators",
            ["JS"] = "JS interop into the caller's own browser",
            ["JSRuntime"] = "JS interop into the caller's own browser",
            ["Activator"] = "reflection factory",
            ["CultureInfo"] = "format conversion",
            // Added 2026-08-02, newly visible once the verb match stopped being prefix-anchored.
            // AssessmentRehydrationService.EnsureLastRunLoaded is an idempotent COLD-START RESTORE:
            // it returns immediately unless QuickCheckStateService is empty, and when it does run it
            // reads GovernanceHistoryService (this install's own local history) and populates
            // in-memory state. It reaches no server and writes no file. /compliance-map and
            // /compliance-tree call it because they read QuickCheckStateService.Results directly and
            // otherwise render their empty state until somebody visits /audit first.
            ["Rehydration"] = "AssessmentRehydrationService cold-start restore — reads local history into in-memory state; touches no server and no file",
            // Added 2026-08-10 with the Evaluate verb. FullTierGate is a static classifier over the
            // unlocked bundle: Evaluate(IBundleAccessor?) returns a FullTierState enum and writes
            // nothing anywhere. It is excused by RECEIVER rather than by method name because every
            // member of that class is the same pure question asked three ways.
            ["FullTierGate"] = "Licensing.FullTierGate.Evaluate — a pure classifier returning FullTierState; reads the unlocked bundle and writes nothing",
            // Added 2026-11-25 (lane live-timeline-tiles, fix 1). Components/Shared/LiveTimeAxis is a static class of four pure
            // functions over DateTime values and the ring's span (Start, X, Width, At): no I/O, no state, no handler.
            // Pages/SessionsTimeline.razor's LiveTimeAxis.Start(newest) is the window's left edge, which the Start verb matched.
            // Excused by RECEIVER, as FullTierGate is, because every member of that class is the same pure arithmetic.
            ["LiveTimeAxis"] = "Components.Shared.LiveTimeAxis.Start/X/Width/At — pure time arithmetic over the ring's window; no I/O and no state",
        };

        /// <summary>
        /// Method names that match a mutating verb but operate on a local collection, a DateTime,
        /// or the DI container. Filtered by METHOD, never by receiver: filtering <c>list.Add</c> by
        /// naming every local variable would be endless, and would silently swallow a real call the
        /// day somebody names a service <c>list</c>.
        /// </summary>
        private static readonly HashSet<string> NoisyMethods = new(StringComparer.Ordinal)
        {
            "Add", "AddRange", "AddFirst", "AddLast", "AddOrUpdate",
            "AddDays", "AddHours", "AddMinutes", "AddSeconds", "AddMilliseconds",
            "AddYears", "AddMonths", "AddTicks",
            "AddSingleton", "AddScoped", "AddTransient", "AddLogging",
            "Remove", "RemoveAt", "RemoveAll", "RemoveRange",
            "Create",   // Foo.Create() factories; a real write reads Create<Noun>
            // Added with the Run/Start/Stop verbs below.
            "StartsWith", "StartNew", "AddWithValue",
            // Added 2026-08-02 with the de-anchored verb match: string/Task/ComponentBase
            // plumbing whose names now match because the verb sits mid-name.
            "TrimStart", "TrimEnd", "PadStart", "PadEnd",
            "InvokeAsync",        // ComponentBase.InvokeAsync — marshals onto this circuit's own renderer
            "InvokeVoidAsync",    // JS interop; the JS/JSRuntime receivers are already excused, this covers the other injection names
            "SetParametersAsync",
            // Added 2026-08-10 with the Set verb: ToHashSet is a LINQ operator that materialises a
            // NEW collection from a sequence and writes nothing anywhere. It matched on three pages
            // (QuickCheck's two Export handlers, ComplianceMap, VulnerabilityAssessment) and one of
            // those is on ReadOnlySurfaces, so without this the read-only test fails on a copy.
            "ToHashSet",
            // Same round, same verb: ComponentBase's own lifecycle hook, reached as
            // base.OnParametersSet() by Components/Shared/DynamicPanel.razor. The sibling
            // OnParametersSetAsync is covered by the Async form being a different name, so both are
            // listed rather than matched by prefix.
            "OnParametersSet", "OnParametersSetAsync",
        };

        /// <summary>
        /// Method-name prefixes that make a call a READ by this codebase's own naming convention.
        ///
        /// <para>Needed only because the verb match is no longer prefix-anchored (see
        /// <see cref="MutatingCalls"/>): once a verb may sit anywhere in the name,
        /// <c>GetEnabledConnections</c> and <c>IsSoftEnabled</c> match on "Enable".</para>
        ///
        /// <para>Bounded deliberately. <see cref="ReaderPrefixesNeverHideAnActingVerbPrefix"/>
        /// fails if any entry here would swallow a name that begins with an acting verb, so this
        /// list cannot grow into a way of re-anchoring the net by the back door. <c>Try</c> and
        /// <c>Ensure</c> are NOT here: TryDeleteX and EnsureLastRunLoaded both act. Nor is
        /// <c>Can</c>, which would also swallow <c>Cancel…</c>.</para>
        /// </summary>
        /// <summary>
        /// The acting-verb vocabulary. ONE array, read by <see cref="MutatingCalls"/> to build its
        /// regex and by <see cref="ReaderPrefixesNeverHideAnActingVerbPrefix"/> to guard the reader
        /// prefixes against it, so the net and its guard cannot describe different vocabularies.
        ///
        /// <para><b>Round 8, 2026-08-10.</b> Round 7 disclosed its own residual in writing —
        /// <c>ReportPageCfg.MoveSection</c> and <c>AcceptedFindings.Accept</c> were invisible
        /// because Move and Accept were not verbs here — and then registered around it. This round
        /// adds them, plus the siblings the same reading gives: <c>Update</c> (the twin of Save and
        /// Upsert), <c>Set</c>, <c>Assign</c>, and <c>Reject</c> for the Accept pair. MEASURED cost
        /// on this tree, before any gating: EIGHT more ungated mutating handlers, six of which write
        /// persisted state on pages this census already had entries for.</para>
        /// <list type="bullet">
        /// <item>Move → <c>Pages/QuickCheck.razor::MoveSection</c> (the disclosed one).</item>
        /// <item>Accept → <c>Pages/QuickCheck.razor::ConfirmAcceptance</c> (the other disclosed one).</item>
        /// <item>Update → <c>Pages/Alerts.razor::OnSeverityChanged</c>, <c>::SaveEdit</c> (both
        ///   <c>Definitions.UpdateAlert</c>) and <c>::SaveTemplate</c> (<c>Templates.Update</c>),
        ///   i.e. THREE more on the very page round 6 audited by hand and round 7 re-audited.</item>
        /// <item>Set → <c>Pages/QuickCheck.razor::ToggleDiagnosticPane</c>. The one entry left on
        ///   <see cref="HandlersRegisteredUngated"/>, with its reason.</item>
        /// <item>Assign → <c>Pages/ReportBundles.razor::SaveOwnerRowAsync</c>
        ///   (<c>ReportBundleSvc.AssignOwner</c>), whose markup was ALREADY behind
        ///   <c>IsAuthorized("settings")</c> while the handler itself had no gate: the exact shape
        ///   this census exists for, hiding behind a verb.</item>
        /// <item>Reject → nothing on this tree. Added anyway as Accept's pair, so the day somebody
        ///   writes the other half of an approve/reject control the net already names it.</item>
        /// </list>
        /// <para>The eighth was not a verb at all: <c>Pages/Alerts.razor::SaveGlobalDefaults</c>,
        /// bound <c>@bind:after=</c> and therefore invisible to <see cref="EventBinding"/>. See that
        /// field. SIXTH TIME OF ASKING, and the axis was the same one round 7 named.</para>
        ///
        /// <para><b>Measured and NOT added, so the next round does not re-derive it.</b> A superset
        /// of 43 candidate verbs was run over this tree on 2026-08-10. Everything the extra 37
        /// produced was in-process noise: <c>Clear</c> (eight sites, every one a local collection or
        /// a view-state reset), <c>Insert</c> (<c>List.Insert</c>), <c>Replace</c>
        /// (<c>string.Replace</c>), and <c>Send</c>/<c>Upload</c>/<c>Post</c>, which produced zero
        /// real sites and one reader (<c>Uploader.LastUploadStatus</c>). They are left out because
        /// they were measured, not because the net was kept small.</para>
        /// </summary>
        internal static readonly string[] ActingVerbs =
        {
            "Save","Write","Delete","Apply","Upsert","Create","Import","Publish","Deploy",
            "Install","Execute","Enable","Disable","Drop","Revoke","Purge","Add","Remove",
            "Run","Start","Stop","Trigger","Invoke","Request","Fire","Dispatch","Raise",
            "Notify","Broadcast","Evaluate",
            // Round 8, 2026-08-10. See the note above for what each one cost, by name.
            "Move","Accept","Reject","Update","Set","Assign",
        };

        private static readonly string[] ReaderPrefixes =
        {
            "Get", "Is", "Has", "Read", "Format",
            // "Load" earns its place on a false positive the new Fire verb produced:
            // IAuditOutputScanner.LoadFiredChecksAsync parses sp_Blitz CSVs already on disk, and
            // "Fired" is a noun in it. Every Load* in this tree hydrates memory from local state.
            "Load",
            // "Find" earns its place on the per-handler census (2026-08-10): ReplicationMap's
            // ScanAsync and LoadSample call ReplicationTopology.FindAddable, which RETURNS the
            // participants that could be added and adds none. "Add" is a noun in it, the same shape
            // as "Fired" above. Bounded by the same guard as every other entry here: no acting verb
            // in this file's vocabulary starts with "Find", and
            // ReaderPrefixesNeverHideAnActingVerbPrefix fails if one ever does.
            "Find",
        };

        /// <summary>
        /// READ-ONLY LIST EXCEPTIONS, pinned by their exact call set.
        ///
        /// <para>These two pages stay on <see cref="ReadOnlySurfaces"/> even though the scan finds
        /// a call on them, and the exception is recorded here rather than hidden by excusing a
        /// receiver globally. Both are the "export a report, then show the operator where it went"
        /// shape. They are the SAME SHAPE as round 4's B1 — <c>Process.Start</c> with
        /// <c>UseShellExecute</c>, i.e. process creation on the host, reachable by whoever can
        /// reach the page — and the difference is that the path is a file the app has just written
        /// with an extension it chose, not a payload lying on disk. That is a weaker exposure, not
        /// no exposure, and NO ROUND HAS YET BEEN ASKED TO DECIDE IT. It is left open deliberately
        /// and named here so the next reviewer overturns it knowingly.</para>
        ///
        /// <para>The value is the exact call set. A new call on either page fails the test, so the
        /// exception cannot quietly widen into "this page is excused".</para>
        /// </summary>
        private static readonly Dictionary<string, string[]> ReadOnlyProcessStartExceptions =
            new(StringComparer.OrdinalIgnoreCase)
            {
                // Pages/CioDashboard.razor's Process.Start exception went with the page to UngatedWriteSurfaces (P8, 2026-11-13).
                // explorer.exe /select,"<path>" — reveals the exported report in its folder
                ["Pages/PerformanceReport.razor"] = new[] { "Process.Start" },
                // opens the offboarding trace PDF it just wrote to the output folder
                ["Pages/OffboardingTrace.razor"] = new[] { "Process.Start" },
            };

        /// <summary>
        /// Extracts <c>Receiver.MutatingVerb(</c> calls, minus the local-collection and
        /// format-conversion noise. Deliberately a coarse net: this test exists to make somebody
        /// LOOK, and a false positive costs one line of explanation while a false negative cost
        /// five ungated write surfaces.
        ///
        /// <para>⚠ TRIPWIRE, NOT A GUARANTEE (generation rule 2): a regex over CHARACTERS. It cannot see a property
        /// write, a verb it does not list, or a call it cannot spell; <see cref="IlWrites"/> is the structural arm beside
        /// it (lane bundle-census-blind-spots M2).</para>
        /// </summary>
        internal static IEnumerable<string> MutatingCalls(string text)
        {
            // `Add` is in the list because ConnectionManager.AddConnection — writing a discovered
            // instance, credentials and all, into this install's server catalogue — is exactly the
            // kind of call a narrower net misses. It WAS missed: an earlier draft of this regex
            // omitted Add to keep the noise down, and EnvironmentView.razor passed the census while
            // making that call. Noise is handled by NoisyMethods below, not by narrowing the net.
            // Run|Start|Stop were added 2026-08-02. Without them the net could not see
            // Pages/Governance.razor's QuickCheckRunner.RunAsync — the call a round-4 gate DROVE
            // from a LAN origin into "QuickCheck starting on tcp:localhost,56510" — while
            // Governance sat on the READ-ONLY list. Widening them cost three entries in total
            // (Governance, Benchmark's BenchmarkService.RunBenchmarkAsync and PerformanceTrends'
            // HistoricalPerf.RunRollupAsync), all three of which were real and are now gated. That
            // is the same lesson as the Add verb one revision earlier: handle noise by method name,
            // never by narrowing the net.
            //
            // THE VERB MAY SIT ANYWHERE IN THE METHOD NAME (fixed 2026-08-02, round 5).
            //
            // Until this revision the alternation sat immediately after `receiver.`, so the net
            // only ever matched methods whose name BEGAN with a verb. Run over
            // Components/Layout/MainLayout.razor it therefore returned exactly
            // {AutoUpdate.StartBackgroundCheck, Tour.Start, _maintenanceTimer.Start} — precisely
            // the three calls pinned in ReviewedActingComponents — and was structurally unable to
            // see ShortcutSvc.TriggerRun / TriggerExportPdf / TriggerExportCsv sitting four lines
            // away, which fired a privileged run in OTHER circuits. Because the pinned set matched
            // what the blind scan found, the census PASSED with the defect live.
            //
            // Round 4 had already widened the verb VOCABULARY (Run|Start|Stop) and still missed
            // it: the hole was the ANCHORING, not the words. Both were wrong, and only one of them
            // was being fixed each round.
            //
            // Trigger|Invoke|Request|Fire|Dispatch|Raise|Notify|Broadcast were added at the same
            // time. They are the vocabulary of "hand this off to somebody else's handler" — the
            // shape that turns a control into a confused deputy.
            // Evaluate was added 2026-08-10, round 7. Without it the net could not see
            // Pages/Alerts.razor's `Engine.EvaluateAllAsync` behind the ungated Run Now button, and
            // AlertEvaluationService.EvaluateAllAsync calls _history.AutoAcknowledge - the same
            // effect the two GATED handlers on that page are gated for. The page was audited by hand
            // in round 6 and the seventh handler was still missed, because a hand audit that trusts
            // the instrument inherits the instrument's blind spot. Same lesson, VOCABULARY axis.
            var call = new Regex(
                @"\b([A-Za-z_][A-Za-z0-9_]*)\s*\.\s*([A-Za-z0-9_]*(?:"
                + string.Join("|", ActingVerbs) + @")[A-Za-z0-9_]*)\s*\(",
                RegexOptions.Compiled);

            // Drop comment lines before scanning — a mention of ExecuteChecksAsync in a comment is
            // not a call, and treating it as one is exactly the kind of noise that gets a guard
            // switched off.
            var code = string.Join("\n", text.Split('\n')
                .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal))
                .Where(l => !l.TrimStart().StartsWith("///", StringComparison.Ordinal))
                .Where(l => !l.TrimStart().StartsWith("*", StringComparison.Ordinal)));

            var seen = new SortedSet<string>(StringComparer.Ordinal);
            foreach (Match m in call.Matches(code))
            {
                var receiver = m.Groups[1].Value;
                var method = m.Groups[2].Value;
                if (KnownBenignReceivers.ContainsKey(receiver)) continue;

                // ExecuteReader returns a result set: it is how this app READS from SQL Server.
                // ExecuteNonQuery / ExecuteChecks / ExecuteAsync are NOT excused — those are the
                // shapes that write, and ScheduledTasks.DeployOlaMaintenanceAsync uses the first
                // of them.
                if (method.StartsWith("ExecuteReader", StringComparison.Ordinal)) continue;
                if (NoisyMethods.Contains(method)) continue;

                // De-anchoring the verb (above) means a READER whose name merely CONTAINS one now
                // matches — GetEnabledConnections, IsSoftEnabled, ReadLatestRun, CanPublish. These
                // are filtered by an explicit prefix list on the METHOD name, the same mechanism as
                // NoisyMethods and for the same reason: never by receiver.
                //
                // This is the one narrowing in the file, so it is bounded on purpose:
                // ReaderPrefixesNeverHideAnActingVerbPrefix asserts that no prefix here can swallow
                // a name that STARTS with an acting verb, so the de-anchoring cannot be quietly
                // undone by growing this list.
                if (ReaderPrefixes.Any(p => method.StartsWith(p, StringComparison.Ordinal))) continue;

                seen.Add(receiver + "." + method);
            }
            return seen;
        }
    }
}
