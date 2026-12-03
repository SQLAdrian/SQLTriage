/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// A census of every NON-ROUTABLE component — the class of surface the page census is
    /// structurally blind to.
    ///
    /// <para><b>Why this exists.</b> <see cref="RbacPageGateCensusTests"/> enumerates
    /// <c>@page</c> directives. A shared component has no route, so it has no <c>@page</c>, so the
    /// page census cannot see it however carefully it is written. On 2026-08-02 a round-4 gate
    /// walked in through exactly that gap: <c>Components/Shared/ServerModeToggle.razor</c> is
    /// rendered by <c>StatusBar</c>, <c>StatusBar</c> is part of <c>MainLayout</c>, and so a
    /// control that STARTS AND STOPS SERVER MODE appeared on every route in the app — including
    /// the AccessDenied pages rounds 1–3 had just put in front of the gated routes. A caller who
    /// was correctly denied /scheduled-tasks was handed, on the denial page itself, a button that
    /// could stop the server.</para>
    ///
    /// <para>Enumerating the class rather than fixing the one component is the point. The scan
    /// below found four more writers hiding in <c>Components/</c> with no gate of any kind. Three
    /// still ship: <c>DynamicDashboard</c> (<c>SqlCommand.ExecuteNonQueryAsync</c> of an action cell's DDL,
    /// with a "query" double-hop mode where the cell VALUE is a SELECT returning the DDL, plus
    /// <c>EXEC msdb.dbo.sp_start_job</c>), <c>QueryPlanModal</c> (CREATE INDEX against the instance
    /// the plan came from) and <c>PanelEditorModal</c> (runs the T-SQL the caller typed, and a
    /// <c>SELECT TOP 1 * FROM (&lt;caller sql&gt;)</c> fallback). The fourth, <c>ConnectionDialog</c>,
    /// was deleted in lane small-followups-0924 because no page rendered it any more. None of the
    /// four that ship is reachable by URL; all four are reachable by a caller looking at a page.</para>
    ///
    /// <para><b>How the allow-lists are kept honest.</b> Round 2's page census carried a list
    /// described as "reviewed … by the mutating calls each file makes" when nobody had done that,
    /// and round 3 found nine writers on it. So no list here is trusted on its word:</para>
    /// <list type="bullet">
    /// <item><see cref="Edges"/> — one entry PER EDGE, not per component, so an excuse cannot
    ///   spread from the call it was written for to the next call somebody adds. An entry naming a
    ///   permission is asserted against the shipped markup: the file must declare
    ///   <c>UserState.IsAuthorized("&lt;permission&gt;")</c> behind a named <c>May…</c> property
    ///   and READ it. An entry with a null permission has to say what the call actually is.</item>
    /// <item><see cref="InertInteractiveComponents"/> — components with interactive controls and no
    ///   edge at all. Re-derived mechanically on every run by
    ///   <see cref="TheInertListIsActuallyInert"/>; the prose justification says what the component
    ///   IS, and the scan is what makes the claim true.</item>
    /// </list>
    ///
    /// <para>The three-list shape (gated / reviewed-acting / inert) collapsed into these two on
    /// 2026-08-06. "Gated" is no longer a list a human maintains: it is derived from the register
    /// entries that name a permission, so a component cannot be described as gated in one place
    /// while an unregistered call sits in it.</para>
    ///
    /// <para><b>THE INSTRUMENT, upgraded 2026-08-06.</b> This census used to ask
    /// <see cref="RbacPageGateCensusTests.MutatingCalls"/> — a 29-verb lexicon — whether a call
    /// looked like a mutation. That question is unanswerable by a word list, and this lane proved
    /// it five times: the lexicon has no bare <c>Set</c>, no <c>Toggle</c>, no <c>Update</c>, and
    /// a call-shaped regex cannot match a property write at all. It now asks
    /// <see cref="ShellSurfaceRegistry.EdgesIn"/> instead — every call and every property
    /// assignment on an injected service, whatever it is named — and an edge that is not on
    /// <see cref="Edges"/> FAILS. Unknown is red.</para>
    ///
    /// <para>The lexicon was not thrown away; it was narrowed to where the edge scanner is blind.
    /// The edge scanner only sees receivers it can resolve to an injected type, so a call on a
    /// local <c>SqlCommand</c> / <c>SqlConnection</c> / <c>Process</c> is invisible to it — and
    /// those are exactly the calls that gated DynamicDashboard, QueryPlanModal and PanelEditorModal
    /// in the first place. See <see cref="ActingCallsIn"/>.</para>
    ///
    /// <para><b>What the upgrade caught on its first run</b>, none of it visible to the lexicon:
    /// the two ungated selectors in <c>DynamicDashboard</c> that retarget the process-wide
    /// connection (<c>SetCurrentServer</c>, and <c>CurrentServer.Database=</c> — a write THROUGH a
    /// returned object that no shape in the scanner could see until this round added one);
    /// <c>DashboardConfigService.UpdateConfig</c>, an install-wide layout write interlocked only by
    /// a local UI preference this file's own comment calls "not an authorization check";
    /// <c>ActivateFullAuditCard</c> and <c>AdminGuard</c>, both recorded as INERT — "makes no
    /// acting call" — while calling <c>LicenseService.TryActivate/Deactivate</c> and
    /// <c>AdminAuthService.SetInitialPassword/Unlock</c> respectively. The same false-justification
    /// shape as the DashboardToolbar contradiction that created ShellSurfaceRegistry.</para>
    ///
    /// <para><b>What this file no longer owns, since 2026-08-02.</b> The ALWAYS-RENDERED SHELL —
    /// MainLayout, NavMenu, StatusBar, DashboardToolbar, and everything MainLayout renders
    /// transitively — moved to <see cref="ShellSurfaceRegistry"/>. Two reasons, both structural.
    /// First, the INSTRUMENT: this census asks whether a call matches an acting verb, and a cold
    /// gate defeated that by adding <c>UserSettings.SetAnonymiseServerNames(false)</c> to
    /// MainLayout — a bare <c>Set</c>, invisible to the lexicon, live from the LAN denial page,
    /// census green at 42 passed. The shell census asks instead whether EVERY edge is on the
    /// record, so an unrecognised call fails rather than passes. Second, the CONTRADICTION: round
    /// 5's commit put DashboardToolbar on the INERT list ("makes no acting call") while recording
    /// a DashboardToolbar acting edge on <c>DiLifetimeCensusTests.ReviewedLayoutEdges</c>. One
    /// register now serves both censuses, and a shell component may not appear on these lists at
    /// all.</para>
    /// </summary>
    public class RbacComponentGateCensusTests
    {
        /// <summary>
        /// A reviewed component edge. Same contract as
        /// <see cref="ShellSurfaceRegistry.ReviewedEdge"/>, deliberately: one shape for both
        /// censuses so a reader does not have to hold two conventions.
        /// <paramref name="Permission"/> non-null means the component must PROVE the gate —
        /// declare <c>private bool MayXxx =&gt; UserState.IsAuthorized("&lt;permission&gt;")</c>
        /// and read it. Null means the edge is deliberately ungated and
        /// <paramref name="Reason"/> has to say what the call actually is.
        /// </summary>
        internal sealed record ReviewedComponentEdge(string? Permission, string Reason);

        /// <summary>
        /// THE REGISTER. Key format <c>"&lt;relative path&gt; → &lt;Type&gt;.&lt;Member&gt;"</c>,
        /// with a trailing <c>=</c> for a property assignment, matching
        /// <see cref="ShellSurfaceRegistry.Edges"/>. Derived mechanically on 2026-08-06 from what
        /// each file actually calls — every entry below was read at its call site, not inferred
        /// from the member's name.
        ///
        /// <para>Reads are on the register beside writes. That is the cost of asking nothing about
        /// the member's name, and it is the point: an entry costs one line, and a false negative
        /// has cost this lane five rounds.</para>
        /// </summary>
        private static readonly Dictionary<string, ReviewedComponentEdge> Edges =
            new(StringComparer.Ordinal)
            {
                // ══ lane server-capture-nopants-gate (2026-10-09) ══
                ["Components/Shared/CaptureOverheadBanner.razor → CaptureOverheadRegistry.Captures"] =
                    new(null, "Read: the in-memory list of captures the product started, rendered as the overhead notice."),
                ["Components/Shared/CaptureOverheadBanner.razor → CaptureOverheadRegistry.Changed"] =
                    new(null, "Subscription: re-renders the notice when the list changes. No I/O."),
                ["Components/Shared/DynamicDashboard.razor → INoPantsGate.TryPass"] =
                    new(null, "Read: the No-Pants gate itself (a settings read). It refuses; it never acts. NoPantsGateIlCensusTests."),
                ["Components/Shared/QueryPlanModal.razor → INoPantsGate.TryPass"] =
                    new(null, "Read: the No-Pants gate itself (a settings read). It refuses; it never acts. NoPantsGateIlCensusTests."),

                // ══ Components/Shared/LiveDataOffNotice.razor (lane service-first-U3, E29a) ═══════════════

                // Lane desktop-defers-to-service: the notice now calls AlertEngineGate.Gate and HostRole.Status (reads that
                // decide only which line shows); the former MayRun edge is gone.

                // ══ FindingProvenance.razor (lane service-first-U5a). InstanceCapNotice.razor and its four rows are deleted
                //    with the free instance cap (lane bundle-community-public-download A7). ══

                // Lane bundle-licence-seats stage 2: the card's host warning (Adrian's line 5, a warning only).
                ["Components/Shared/ActivateFullAuditCard.razor → IBundleAccessor.LeaseInstallHost"] =
                    new(null, "Read: the deciding v2 lease's install host, compared with this computer's name for a warning line. No I/O."),

                // ══ Components/Shared/LicenceRequestPanel.razor (lane bundle-licence-seats, M3 stage 3a) ══
                ["Components/Shared/LicenceRequestPanel.razor → AppUserState.IsAuthorized"] =
                    new(null, "The gate itself (MayRequest, the card's settings permission), read in the markup and in both handlers."),
                ["Components/Shared/LicenceRequestPanel.razor → IServerConnectionManager.GetRegisteredConnections"] =
                    new(null, "Read: the registered enabled servers the operator may tick for the request. Each is fingerprinted "
                        + "by InstanceFingerprintProbe (three SERVERPROPERTY reads and master's create_date; nothing written), "
                        + "only after a click and only behind MayRequest."),
                ["Components/Shared/LicenceRequestPanel.razor → IJSRuntime.InvokeVoidAsync"] =
                    new(null, "downloadFile with the request JSON the panel just built: a download in the operator's own browser. "
                        + "It touches no server; the handler checks MayRequest first."),
                ["Components/Shared/LicenceRequestPanel.razor → ToastService.ShowError"] =
                    new(null, "LicenceRequestCopy.Failed or the build's reason, for the gated paths above."),
                ["Components/Shared/LicenceRequestPanel.razor → ToastService.ShowSuccess"] =
                    new(null, "LicenceRequestCopy.Downloaded after the download was handed to the browser."),
                ["Components/Shared/LicenceRequestPanel.razor → ILogger<LicenceRequestPanel>.LogError"] =
                    new(null, "A local log line when a handler throws. No I/O beyond the log."),
                ["Components/Shared/FindingProvenance.razor → Uri.TryCreate"] =
                    new(null, "Pure: parses a check's source item to decide whether it renders as a link. No service, no I/O."),

                // ══ Components/DevTools/PerfLoadWaterfall.razor ═══════════════════════════════

                ["Components/DevTools/PerfLoadWaterfall.razor → PerformanceInspectorService.GetRecentTraces"] =
                    new(null, "Read: the in-memory panel-timing ring buffer, rendered as a waterfall."),
                ["Components/DevTools/PerfLoadWaterfall.razor → PerformanceInspectorService.GetLastLoadTraces"] =
                    new(null, "Read: the same buffer, filtered to the most recent dashboard load."),

                // ══ Components/ServerApp.razor — the browser-hosted root document ═════════════

                ["Components/ServerApp.razor → UserSettingsService.GetAppLogoId"] =
                    new(null,
                        "Read: picks the favicon for the chosen app logo (lane alt-logo-swap), once per "
                        + "page load. No control, no write."),

                // ══ Components/Shared/ActivateFullAuditCard.razor ═════════════════════════════
                //
                // ⚠ IT WAS ON THE INERT LIST as "upsell card; navigates" — a false claim the verb
                // lexicon could not contradict, because neither "Activate" nor "Deactivate" is one
                // of its 29 verbs. It activates and deactivates the LICENCE.

                ["Components/Shared/ActivateFullAuditCard.razor → LicenseService.TryActivateAsync"] =
                    new(null,
                        "The BOUNDED wrapper the card calls (2026-09-02, licence-card-hardening round 3); "
                        + "the synchronous TryActivate underneath is unchanged and is what it runs. The "
                        + "wrapper adds a wall-clock ceiling on the WAIT and no reach of its own: it takes "
                        + "the same two arguments, calls the same method, and returns the same result "
                        + "record with a TimedOut flag added. Nothing about who may activate changes. "
                        + "Activates a Full-tier licence from a customer name + 24-word key. UNGATED at "
                        + "the component, and reached from exactly one place: Pages/Settings.razor, "
                        + "which wraps its whole body in IsAuthorizedWithBreakGlass(\"settings\"). "
                        + "ActivateFullAuditCardIsReachedOnlyFromTheGatedSettingsPage pins both halves "
                        + "of that claim so it cannot rot into prose. ⚠ OPEN, NOT DECIDED HERE: "
                        + "break-glass means this control stays reachable when the RBAC store is "
                        + "unusable, which is right for Settings and is a distinct question for a "
                        + "LICENCE surface. That question belongs to the unmerged licence-binding "
                        + "wave, which owns Data/Services/Licensing/**, and is Adrian's to rule."),
                ["Components/Shared/ActivateFullAuditCard.razor → LicenseService.DeactivateAsync"] =
                    new(null,
                        "Reverts this install to the Free tier. Same surface, same host, same open question. "
                        + "The card calls the bounded wrapper (2026-09-02, round 3), which runs the "
                        + "unchanged synchronous Deactivate on a pool thread and returns whether it "
                        + "finished inside the budget. No change of reach."),
                ["Components/Shared/ActivateFullAuditCard.razor → LicenseService.InstallBundleFileAsync"] =
                    new("settings",
                        "Copies a .aesgcm the caller names into the install folder, after checking the "
                        + "bytes are a bundle. It WRITES, so it is on the record as a write: the caller "
                        + "chooses a source path on the server's filesystem and a file appears next to "
                        + "the executable. GATED at the component since SEC-3 (decisions 2026-08-26 "
                        + "00:20) behind MayInstallBundle, which reads UserState.IsAuthorized(\"settings\") "
                        + "&& UserState.IsAdmin — an AUTHENTICATED admin. The && IsAdmin is the whole SEC-3 "
                        + "change: plain IsAuthorized(\"settings\") still admits the unconfigured-install "
                        + "bootstrap caller (an anonymous loopback circuit, Role=Viewer, granted settings "
                        + "by the hatch), and IsAdmin is the one term that closes that cell without a "
                        + "second permission call. The click handler refuses on the same property before "
                        + "any path reaches the service, so the gate is the DECISION, not the render. The "
                        + "destination file name comes from the source path's own file name and the "
                        + "destination folder is AppContext.BaseDirectory, so no caller-supplied string "
                        + "chooses WHERE. An existing file is never replaced (overwrite: false, and a "
                        + "name already in the install folder is refused), so this cannot drop a working "
                        + "install back to Free — that arm was live until 2026-08-25. ⚠ THE READ IS A "
                        + "PROBE: three distinct replies (no file at that path / could not read it, "
                        + "carrying the OS message / refused on shape) answer 'does this file exist and "
                        + "can the service account read it' for any path on the box — which is why SEC-3 "
                        + "put it behind an authenticated admin rather than the break-glass hatch. The "
                        + "read is also bounded: capped at LicenseService.MaxBundleFileBytes, header only. "
                        + "⚠ SEC-2 (same review): a non-local path is refused before any File.* touches "
                        + "it, so a UNC source cannot make the service account authenticate outbound to a "
                        + "named SMB host. Accepted cost of the SEC-3 gate: an unconfigured install cannot "
                        + "load a licence from the UI until first-admin is created via the admin-access flow. "
                        + "⚠ 2026-09-02: the component now calls InstallBundleFileAsync, which races the same "
                        + "synchronous InstallBundleFile behind a 15-second ceiling and returns a message on "
                        + "timeout. Every gate above is unchanged: the SEC-3 refusal is still in the click "
                        + "handler, before any path reaches the service, and the SEC-2 locality guard is still "
                        + "the first thing the synchronous method does. The bounded wrapper adds a second "
                        + "refusal in front of the blocking calls — a source whose drive root is not "
                        + "DriveType.Fixed (a mapped or removable drive) is turned away before File.Exists, "
                        + "which is a NARROWING of reach, not a widening."),
                ["Components/Shared/ActivateFullAuditCard.razor → LicenseService.Initialize"] =
                    new(null,
                        "Re-runs the boot-time licence resolution after a bundle file has just been installed, "
                        + "so the per-file list beside the button includes the file that landed and carries the "
                        + "state a real unlock pass gave it. It reads user-settings.json and the install folder "
                        + "and swaps the in-memory bundle; it writes nothing. It cannot RAISE the tier beyond "
                        + "what the already-saved key opens — the same call TryActivate and Deactivate make."),
                ["Components/Shared/ActivateFullAuditCard.razor → LicenseService.LastBundleScan"] =
                    new(null,
                        "READ of the per-file outcome of the last unlock pass, to render each *.aesgcm with a "
                        + "plain state word. It replaced a Directory.GetFiles the component ran on every render. "
                        + "It carries file names and states only — never key material and never file content."),
                // ── Key-file pickup (board #19, 2026-09-02) ────────────────────────────────
                ["Components/Shared/ActivateFullAuditCard.razor → LicenseService.LastKeyFileScanSnapshot"] =
                    new(null,
                        "READ of the *.key.txt files the last pickup pass saw and the state word it gave each. "
                        + "It exists so the card does NOT enumerate the install folder on the render path — the "
                        + "same defect LastBundleScan replaced. It carries file names, the customer name parsed "
                        + "out of a key file, and a state enum; never the key, never the file's contents. The "
                        + "panel it feeds is deliberately visible to every caller who can see the card, because "
                        + "a plaintext licence key sitting in the install folder is not an admin-only fact — it "
                        + "is the one thing that makes an un-consumed drop visible at all. It carries the "
                        + "moment the list was measured in the SAME value, so the card can date the panel "
                        + "without a second read of a service another circuit may be re-scanning."),
                ["Components/Shared/ActivateFullAuditCard.razor → LicenseService.RunKeyFilePickupNow"] =
                    new("settings",
                        "The \"Check for a key file now\" button. It runs the pass regardless of the one-shot "
                        + "(the service SETS that flag; it does not clear it) over the SAME pickup pass that "
                        + "start-up runs, so nothing exists that only this button can "
                        + "do. It CAN change the running licence — a pair whose customer equals the saved "
                        + "customer activates — and it CONSUMES the key file on success, so it is a write and is "
                        + "on the record as one. GATED at the component behind MayInstallBundle "
                        + "(UserState.IsAuthorized(\"settings\") && UserState.IsAdmin), the same authenticated-admin "
                        + "predicate SEC-3 put on the bundle install, and the click handler refuses on that same "
                        + "property BEFORE any path reaches the service — the gate is the decision, not the "
                        + "render. The identity ratchet still applies underneath: a pair naming a different "
                        + "customer is held here exactly as it is at start-up."),
                // Lane licence-leases-and-revocation (INV-L7, C-13; decisions 2026-10-21-1931 (f)).
                ["Components/Shared/ActivateFullAuditCard.razor → LicenseService.RecheckLeaseNow"] =
                    new("settings",
                        "The same \"Check for a key file now\" click re-reads the *.lease files beside the exe. It "
                        + "CAN change the running licence (a new lease restores Full, a revoked one removes the saved "
                        + "key), so it is on the record as a write. It is reached ONLY from OnCheckForKeyFileClicked, "
                        + "after that handler's MayInstallBundle refusal, the authenticated-admin predicate."),
                ["Components/Shared/ActivateFullAuditCard.razor → LicenseService.AcknowledgeWipeHold"] =
                    new(null,
                        "The OK on the 24 h wipe-hold message. It sets the hold's Acknowledged flag, which ONLY hides "
                        + "the message on the card: the hold, its running-time meter, the lease decision and the saved "
                        + "key are untouched (LeaseWipeHoldTests.OK_hides_the_message_and_leaves_the_hold_running). "
                        + "Any caller who can see the card may hide a message shown to them."),
                ["Components/Shared/ActivateFullAuditCard.razor → LicenseService.AcceptKeyFilePair"] =
                    new("settings",
                        "The \"Accept licence for <name>\" button on a HELD pair — the ONE path past the identity "
                        + "ratchet, and therefore the widest reach this component gained in board #19. It "
                        + "activates a licence for a customer this install is NOT currently licensed to, which "
                        + "changes the name on every report and export and moves seat consumption onto another "
                        + "entitlement. That is why it is a deliberate click by an authenticated admin and never "
                        + "an automatic pickup: the owner ruled RATCHET WITH ADMIN CONFIRM on 2026-09-02 15:35. "
                        + "GATED at the component behind MayInstallBundle and refused again in the click handler "
                        + "on the same property. The caller does NOT choose an arbitrary path: the argument is a "
                        + "key-file path taken from LicenseService's own published scan of the install folder, "
                        + "and the service re-enumerates and matches it, so a path the pass did not find "
                        + "activates nothing."),
                ["Components/Shared/ActivateFullAuditCard.razor → LicenseService.LastUnlockedBundlePath"] =
                    new(null,
                        "READ of which bundle file the running licence was decrypted from, so the status line "
                        + "names it instead of naming the first file alphabetically. A file name the operator "
                        + "can already see in their own install folder; no secret is disclosed."),
                ["Components/Shared/ActivateFullAuditCard.razor → ILogger<ActivateFullAuditCard>.LogError"] =
                    new(null,
                        "Records an exception that escaped one of the three click handlers. Added 2026-09-02 "
                        + "with the try/catch/finally that stops a fault stranding the card on \"Working...\". "
                        + "Writes to the app log only, and logs the exception — never the customer name, the "
                        + "phrase, or any part of a bundle."),
                ["Components/Shared/ActivateFullAuditCard.razor → AppUserState.IsAuthorized"] =
                    new(null, "The gate itself (MayInstallBundle) — the SEC-3 authorization decision, "
                        + "not a surface behind one."),
                ["Components/Shared/ActivateFullAuditCard.razor → IBundleAccessor.BundleStateChanged"] =
                    new(null, "Event subscribe/unsubscribe so the card re-renders when the bundle unlocks."),
                ["Components/Shared/ActivateFullAuditCard.razor → ToastService.ShowSuccess"] =
                    new(null,
                        "\"Full Audit activated.\" Raised in THIS circuit only (ToastService is per circuit "
                        + "since 2026-10-27; it was a singleton). Cosmetic, and it carries no key material."),
                ["Components/Shared/ActivateFullAuditCard.razor → ToastService.ShowError"] =
                    new(null, "The activation-failure message, carrying LicenseService's own ErrorMessage."),
                ["Components/Shared/ActivateFullAuditCard.razor → ToastService.ShowInfo"] =
                    new(null, "\"Deactivated. This install is back on the Free tier.\" The em dash the old copy "
                        + "carried is what the voice lint refuses in a user-facing string."),
                ["Components/Shared/ActivateFullAuditCard.razor → ToastService.ShowWarning"] =
                    new(null,
                        "The two \"it worked, and something after it did not\" headlines. An install or an "
                        + "activation that SUCCEEDED and then faulted is announced as a warning, never as a "
                        + "refusal. Same circuit-only reach as the other three toasts, and it "
                        + "carries no key material."),

                // ══ Components/Shared/AdminGuard.razor ════════════════════════════════════════
                //
                // ⚠ ALSO ON THE INERT LIST, and its prose already described these two calls
                // correctly while the structural claim ("makes no acting call") was false. The
                // lexicon could not see SetInitialPassword or Unlock either.

                ["Components/Shared/AdminGuard.razor → AdminAuthService.Unlock"] =
                    new(null,
                        "This component IS the legacy admin-password gate; Unlock is the act of "
                        + "passing it. A gate cannot be a surface behind itself. AdminAuthService "
                        + "carries its own attempt counter and lockout."),
                ["Components/Shared/AdminGuard.razor → AdminAuthService.SetInitialPassword"] =
                    new(null,
                        "First-run enrolment on the same gate, reachable only while no password is set. "
                        + "Putting an RBAC permission in front of it would make the fallback gate depend "
                        + "on the store it exists to survive."),
                ["Components/Shared/AdminGuard.razor → AppUserState.AuditActor"] =
                    new(null,
                        "Read: who to name in the audit entry AdminAuthService.SetInitialPassword writes "
                        + "(lane signin-onboarding-followups). It changes nothing; the act is "
                        + "SetInitialPassword, registered above."),

                // ══ Components/Shared/BaselineSeedingProgress.razor ═══════════════════════════

                ["Components/Shared/BaselineSeedingProgress.razor → AlertBaselineService.OnProgressChanged"] =
                    new(null, "Event subscribe/unsubscribe to render seeding progress. No write."),

                // ══ Components/Shared/DbMissingBanner.razor ═══════════════════════════════════

                ["Components/Shared/DbMissingBanner.razor → DatabaseAvailabilityService.DatabaseExistsAsync"] =
                    new(null, "Read: does the named database exist on the current connection."),
                ["Components/Shared/DbMissingBanner.razor → DatabaseAvailabilityService.DatabaseExistsOnServerAsync"] =
                    new(null, "Read: the same question against an explicitly named server."),
                ["Components/Shared/DbMissingBanner.razor → UserSettingsService.GetFastAppLoad"] =
                    new(null, "Read: the fast-load preference, which only decides whether to yield before probing."),

                // ══ Chart components — one shared theme event, three subscribers ══════════════

                ["Components/Shared/DonutChart.razor → IChartThemeService.OnChartThemeChanged"] =
                    new(null, "Event subscribe/unsubscribe so the chart repaints on a theme change."),
                ["Components/Shared/HorizontalBarChart.razor → IChartThemeService.OnChartThemeChanged"] =
                    new(null, "Same subscription, same purpose."),
                ["Components/Shared/TimeSeriesChart.razor → IChartThemeService.OnChartThemeChanged"] =
                    new(null, "Same subscription, same purpose."),
                ["Components/Shared/HistoryLaneChart.razor → IChartThemeService.OnChartThemeChanged"] =
                    new(null, "Same subscription, same purpose (lane resource-history-capture)."),

                // ⚠ The three option-builder calls below were UNREGISTERED and INVISIBLE until
                // 2026-09-01. ShellSurfaceRegistry.EdgesIn required the '(' to follow the member
                // name immediately, so every GENERIC call on an injected service went unseen —
                // `ChartTheme.GetDonutOptions<StatValue>("")` among them. The census was green over
                // three unrecorded edges. Found while adding the DataGrid confirmation gate, whose
                // `JS.InvokeAsync<bool>("confirm", …)` has the same shape and was equally invisible.
                // The scanner now allows an optional type-argument list; these three are what that
                // change revealed, and they are read-only — each returns a fresh ApexChartOptions
                // built from the theme, touching nothing.
                ["Components/Shared/DonutChart.razor → IChartThemeService.GetDonutOptions"] =
                    new(null,
                        "Read: builds a fresh donut chart options object from the current theme. Returns "
                        + "a new object every call and mutates no shared state."),
                ["Components/Shared/HorizontalBarChart.razor → IChartThemeService.GetBarOptions"] =
                    new(null, "Read: the same options build for a horizontal bar chart."),
                ["Components/Shared/TimeSeriesChart.razor → IChartThemeService.GetLineOptions"] =
                    new(null, "Read: the same options build for a line chart."),
                ["Components/Shared/HistoryLaneChart.razor → IChartThemeService.GetLineOptions"] =
                    new(null, "Read: the same options build; the lane then changes only its own copy (lane resource-history-capture)."),

                // ══ Components/Shared/DynamicDashboard.razor ══════════════════════════════════
                //
                // The largest surface in this census and the one the upgrade was aimed at. Three
                // separate gaps here, all invisible to the verb lexicon.

                ["Components/Shared/DynamicDashboard.razor → cmd.ExecuteNonQueryAsync"] =
                    new("run_scripts",
                        "ExecuteActionSqlAsync — a panel action cell's DDL, with a \"query\" double-hop "
                        + "mode where the cell VALUE is a SELECT that returns the DDL to run. A local "
                        + "SqlCommand, so only the verb lexicon can see it; this is why the lexicon "
                        + "was kept rather than replaced."),
                ["Components/Shared/DynamicDashboard.razor → conn.CreateCommand"] =
                    new("run_scripts", "The command behind that same gated action path."),

                // ── Ruling R1/R2(d), 2026-09-01: the action path journals what it sends ──
                // Not gated on a permission of their own, deliberately. These three record what the
                // gated path above did; a journal call that could be refused would leave the act
                // unrecorded, which is the opposite of the point. They reach the audit chain and the
                // change ledger on THIS box, not a monitored server.
                ["Components/Shared/DynamicDashboard.razor → DdlJournal.RecordAttempt"] =
                    new(null,
                        "Records (and flushes) the statement about to be sent by the gated action path, "
                        + "before it is sent — so no statement executes unjournaled. Writes the local "
                        + "HMAC-chained audit log; touches no monitored server."),
                ["Components/Shared/DynamicDashboard.razor → DdlJournal.RecordOutcomeAsync"] =
                    new(null,
                        "Records the terminal state of that statement — succeeded, cancelled or failed — "
                        + "in the audit chain and the change ledger. Called on every path, including the "
                        + "catch blocks, so a failed DDL is journaled as failed rather than as absent."),
                ["Components/Shared/DynamicDashboard.razor → DdlJournal.RecordBlocked"] =
                    new(null,
                        "Records a DangerousExecGuard refusal of the resolved double-hop statement. A "
                        + "refusal is often the only trace that anything was tried, so it goes in the "
                        + "chain rather than only into a rolling Serilog file."),
                ["Components/Shared/DynamicDashboard.razor → queryCmd.ExecuteScalarAsync"] =
                    new("run_scripts", "The double-hop read that produces the DDL the line above then executes."),
                ["Components/Shared/DynamicDashboard.razor → SqlWatchInstanceDiscovery.DiscoverAsync"] =
                    new(null,
                        "Read: the instance dropdown's SQLWATCH probe over every enabled connection. "
                        + "It replaced an in-component loop whose per-connection SetCurrentServer "
                        + "write was the fifth ungated write of the connection edge; the class is "
                        + "handed a probe that takes the connection as an ARGUMENT and touches no "
                        + "process-wide state, and it lives outside the .razor file precisely so a "
                        + "test can RUN it against two connections and ask what it moved."),
                // MOVED 2026-10-15 (lane one-instance-selector-scales-to-many): the two entries that sat
                // here, DynamicDashboard → ServerConnectionManager.SetCurrentServer and
                // → GlobalInstanceSelector.SetSelectedInstance (both run_scripts), are gone with the
                // header instance <select> and SetServerContext. The application's selection now has ONE
                // writer, IServerContextService.SelectInstanceAsync, called from ServerSelector's Global
                // mode on execute_checks (ShellSurfaceRegistry, RbacRound6RegressionTests), and
                // InstanceSelectionCensusTests goes red from the IL if a page writes either edge again.
                ["Components/Shared/DynamicDashboard.razor → ServerConnectionManager.CurrentServer.Database="] =
                    new("run_scripts",
                        "GAP CLOSED 2026-08-06. The Query-Store database selector writes the database "
                        + "through the singleton's CurrentServer object. Invisible to a call-shaped scan "
                        + "AND to a single-hop property-write scan; the chained-write shape was added to "
                        + "ShellSurfaceRegistry.EdgesIn in this round because of this exact line. "
                        + "THREE sites, not one: the selector's handler, and two on the LOAD path "
                        + "(InitializeDashboard's DefaultDatabase write and LoadQueryStoreDatabases' "
                        + "first-database write) which merely opening the dashboard reached. All three "
                        + "are now behind MayExecuteActions."),
                ["Components/Shared/DynamicDashboard.razor → DashboardConfigService.UpdateConfig"] =
                    new("settings",
                        "GAP CLOSED 2026-08-06. Persists the dashboard layout to "
                        + "Config/dashboard-config.json through a singleton — an INSTALL-WIDE write "
                        + "reached from six edit handlers, previously interlocked only by _noPantsMode, "
                        + "which this file's own comment calls a safety interlock and not an "
                        + "authorization check. \"settings\" follows round 6's ruling on the shell's "
                        + "install-wide preference writes."),
                ["Components/Shared/DynamicDashboard.razor → DashboardConfigService.OnConfigChanged"] =
                    new(null, "Event subscribe/unsubscribe so the dashboard rebuilds when the config changes."),
                ["Components/Shared/DynamicDashboard.razor → ServerConnectionManager.CacheDiscoveryResults"] =
                    new(null,
                        "Stores the SQLWATCH instance-name → connection-id map this dashboard just "
                        + "discovered, on the singleton, so the next dashboard does not re-query for it. "
                        + "A cache of derived facts; it adds no connection and writes no file."),
                ["Components/Shared/DynamicDashboard.razor → ServerConnectionManager.GetDiscoveryCache"] =
                    new(null, "The read half of that cache."),
                ["Components/Shared/DynamicDashboard.razor → ServerConnectionManager.GetConnections"] =
                    new(null, "Read: the catalogue, to resolve an instance name to a connection."),
                ["Components/Shared/DynamicDashboard.razor → ServerConnectionManager.GetEnabledConnections"] =
                    new(null, "Read: the enabled subset, to build the instance list."),
                ["Components/Shared/DynamicDashboard.razor → AutoRefreshService.Start"] =
                    new(null,
                        "Starts this dashboard's auto-refresh timer. AutoRefreshService is a singleton "
                        + "and OnRefresh fires in every circuit, so the effect is that dashboards refresh "
                        + "— it issues the same reads the page already issues, on a clock."),
                ["Components/Shared/DynamicDashboard.razor → AutoRefreshService.OnRefresh"] =
                    new(null, "Event subscribe/unsubscribe for that timer."),
                ["Components/Shared/DynamicDashboard.razor → GlobalInstanceSelector.OnInstanceChanged"] =
                    new(null, "Event subscribe/unsubscribe: follow an instance change made elsewhere."),
                ["Components/Shared/DynamicDashboard.razor → CachingQueryExecutor.ExecuteQueryAsync"] =
                    new(null,
                        "Runs a PANEL's query — the SQL that ships in dashboard-config.json, never the "
                        + "caller's. Reading a dashboard is what this component is for; the acting paths "
                        + "are the three gated on run_scripts above."),
                ["Components/Shared/DynamicDashboard.razor → CachingQueryExecutor.PreloadFromCacheAsync"] =
                    new(null, "Fills the panel result dictionaries from cache before the first query goes out."),
                ["Components/Shared/DynamicDashboard.razor → CachingQueryExecutor.PrepareRefreshCycle"] =
                    new(null, "Marks the start of a refresh so the executor can tier its cache decisions."),
                ["Components/Shared/DynamicDashboard.razor → CachingQueryExecutor.ResetMetrics"] =
                    new(null, "Zeroes that executor's per-cycle hit/miss counters. Instrumentation, process-local."),
                ["Components/Shared/DynamicDashboard.razor → CachingQueryExecutor.GetLastTier"] =
                    new(null, "Read: which cache tier answered a panel, for the timing trace."),
                ["Components/Shared/DynamicDashboard.razor → CacheMetricsService.RecordSnapshotAsync"] =
                    new(null, "Records this load's cache hit/miss snapshot for the cache dashboard. Metrics only."),
                ["Components/Shared/DynamicDashboard.razor → IQueryOrchestrator.EnqueueAsync"] =
                    new(null, "Queues a panel query on the shared orchestrator — the throttle in front of the same reads."),
                ["Components/Shared/DynamicDashboard.razor → QueryExecutor.GetSqlWatchInstanceNamesAsync"] =
                    new(null, "Read: SQLWATCH instance names, for the instance dropdown."),
                ["Components/Shared/DynamicDashboard.razor → liveQueriesCacheStore.GetTimeSeriesAsync"] =
                    new(null, "Read: cached baseline series for a panel."),
                ["Components/Shared/DynamicDashboard.razor → WaitStatsHistoryService.GetWindowTotals"] =
                    new(null,
                        "Read: the recorded wait-stats deltas for the selected server over the toolbar window, "
                        + "for the WaitAnalysis panel (lane live-wait-stats). Local history, no SQL Server call."),
                ["Components/Shared/DynamicDashboard.razor → liveQueriesCacheStore.GetMetricHistoryAsync"] =
                    new(null,
                        "Read: the retained baseline series for a panel, from metric_history. Same read, "
                        + "same shape and same panel as the cached one directly above it — retention only "
                        + "changes which store answers, never who may ask."),
                ["Components/Shared/DynamicDashboard.razor → CachingQueryExecutor.RetainsHistory"] =
                    new(null,
                        "Read: whether this PANEL opted into retention in dashboard-config.json. A config "
                        + "property of the panel, not a property of the caller."),
                ["Components/Shared/DynamicDashboard.razor → CachingQueryExecutor.GetRetentionCoverageAsync"] =
                    new(null,
                        "Read: how much retained history backs the selected range, so the honesty notice can "
                        + "say a trend is short. Counts rows and reads the oldest bucket; writes nothing."),
                ["Components/Shared/DynamicDashboard.razor → DatabaseAvailabilityService.DatabaseExistsOnServerAsync"] =
                    new(null, "Read: whether the dashboard's RequiresDatabase is present, to render the missing-db banner."),
                ["Components/Shared/DynamicDashboard.razor → PerformanceInspectorService.AddTrace"] =
                    new(null, "Appends one panel-timing record to the in-memory ring buffer PerfLoadWaterfall reads."),
                ["Components/Shared/DynamicDashboard.razor → UserSettingsService.GetNoPantsMode"] =
                    new(null, "Read: the dev-mode preference. It is an interlock in front of gated paths, never a gate."),
                ["Components/Shared/DynamicDashboard.razor → UserSettingsService.OnNoPantsModeChanged"] =
                    new(null, "Event subscribe/unsubscribe for that preference."),
                ["Components/Shared/DynamicDashboard.razor → UserSettingsService.GetDataSource"] =
                    new(null, "Read: the configured data source (native vs SQLWATCH)."),
                ["Components/Shared/DynamicDashboard.razor → UserSettingsService.GetDefaultTimeRange"] =
                    new(null, "Read: the default time window for the panels."),
                ["Components/Shared/DynamicDashboard.razor → UserSettingsService.GetAutoRefresh"] =
                    new(null,
                        "Read: the remembered pause/play state, so the dashboard opens paused or ticking "
                        + "(ApplySavedAutoRefresh, lane bundle-dashboard-refresh-default). It writes nothing; "
                        + "the one write is the toolbar's, behind its settings gate."),
                ["Components/Shared/DynamicDashboard.razor → UserSettingsService.GetFastAppLoad"] =
                    new(null, "Read: the fast-load preference."),
                ["Components/Shared/DynamicDashboard.razor → AppUserState.IsAuthorized"] =
                    new(null, "The gates themselves (MayExecuteActions / MayEditDashboardLayout)."),
                ["Components/Shared/DynamicDashboard.razor → ILogger<DynamicDashboard>.LogInformation"] =
                    new(null, "Structured log lines, including the two refusal records added this round."),
                ["Components/Shared/DynamicDashboard.razor → ILogger<DynamicDashboard>.LogDebug"] =
                    new(null, "Load/refresh tracing."),
                ["Components/Shared/DynamicDashboard.razor → ILogger<DynamicDashboard>.LogWarning"] =
                    new(null, "Non-fatal panel problems."),
                ["Components/Shared/DynamicDashboard.razor → ILogger<DynamicDashboard>.LogError"] =
                    new(null, "Panel and instance-change failures."),
                ["Components/Shared/DynamicDashboard.razor → LocalLogService.LogInfo"] =
                    new(null, "The same events on the in-app log surface."),
                ["Components/Shared/DynamicDashboard.razor → LocalLogService.LogWarning"] =
                    new(null, "Same surface, warning level."),
                ["Components/Shared/DynamicDashboard.razor → LocalLogService.LogError"] =
                    new(null, "Same surface, error level."),
                ["Components/Shared/DynamicDashboard.razor → _cachedPanelIds.TryRemove"] =
                    new(null,
                        "A local ConcurrentDictionary of panel ids, not an injected service — the verb "
                        + "lexicon matches Remove and the edge scanner correctly does not see it."),

                // ══ Components/Shared/DynamicPanel.razor ══════════════════════════════════════

                ["Components/Shared/DynamicPanel.razor → ILogger<DynamicPanel>.LogDebug"] =
                    new(null, "Per-panel render tracing."),
                ["Components/Shared/DynamicPanel.razor → ILogger<DynamicPanel>.LogWarning"] =
                    new(null, "\"QueryPlanModal is null, cannot show plan\" and siblings."),
                ["Components/Shared/DynamicPanel.razor → ILogger<DynamicPanel>.LogError"] =
                    new(null, "Failure opening the plan modal."),
                ["Components/Shared/DynamicPanel.razor → LocalLogService.LogInfo"] =
                    new(null, "Panel-initialised line on the in-app log surface."),
                ["Components/Shared/DynamicPanel.razor → LocalLogService.LogError"] =
                    new(null, "Plan-modal failure on the same surface."),

                // ══ Components/Shared/EvalFailurePanel.razor ════════════════════
                //
                // Added 2026-09-08 by the orchestrator, NOT by the lane, after the merge-push run for
                // dbfa9a34 failed EveryComponentEdgeIsOnTheRecord. All three edges were READ before
                // writing these entries, per this census's own instruction not to guess from the
                // member name. What was read is stated in each reason.
                //
                // ⚠ OPEN, NOT DECIDED HERE — the same shape as ActivateFullAuditCard above. These
                // three are genuinely ungated READS, so null is the factual entry. But the panel
                // renders on Pages/Index.razor ("/") and Pages/Alerts.razor, and NEITHER carries a
                // page-level gate — Index.razor has @page "/" and no IsAuthorized wrapper at all.
                // RbacService's own words: a null bootstrap proof yields "the plain permission
                // matrix, which for an unauthenticated circuit is viewer. Every remote client
                // arrives this way." So an unauthenticated remote client is viewer, reaches "/",
                // and sees SERVER NAMES and raw error text for every alert that cannot be measured.
                // Whether that is a disclosure worth gating is Adrian's to rule, and there is a real
                // argument on the other side: the eval-failure-visible ruling (2026-09-06) exists
                // precisely so a monitoring gap is VISIBLE rather than silent, and gating it to
                // privileged roles would partly defeat the thing the lane was built to guarantee.
                // Registering it honestly is not the same as endorsing it.

                ["Components/Shared/EvalFailurePanel.razor → AlertEvaluationService.EvaluationFailures"] =
                    new(null,
                        "READ, and a pure one: the member is an expression-bodied property, "
                        + "`_evalFailures.Values.ToList()`, returning a fresh IReadOnlyCollection "
                        + "snapshot. It cannot mutate. The component binds it once per render "
                        + "(`var failures = Engine.EvaluationFailures`), hands the snapshot to the pure "
                        + "static EvalFailureGroups.Group (no I/O, no state) and renders the "
                        + "AlertEvalFailure records GROUPED by server and cause, collapsed by default "
                        + "(2026-11-16): one row per group with ServerName, the cause from "
                        + "ErrorSummary, the member count and the earliest FirstFailureUtc, and under "
                        + "it each member's alert name, FirstFailureUtc with FailureCount and, where "
                        + "it differs from the row, its own ErrorSummary. The same fields reach the "
                        + "same viewers as before the grouping. UNGATED at the component. ⚠ The "
                        + "disclosure question above is about THIS edge — ServerName and ErrorSummary "
                        + "are the fields a viewer would not otherwise be handed on the landing page."),
                ["Components/Shared/EvalFailurePanel.razor → AlertEvaluationService.OnAlertsChanged"] =
                    new(null,
                        "NOT a data edge at all: `public event Action? OnAlertsChanged`. The component "
                        + "subscribes in OnInitialized and unsubscribes in Dispose, and its handler is "
                        + "`InvokeAsync(StateHasChanged)` — a re-render and nothing else. It carries no "
                        + "payload, reads no state and writes none. The subscribe/unsubscribe pair is "
                        + "balanced, so it also cannot leak a handler across circuits."),
                ["Components/Shared/EvalFailurePanel.razor → AlertDefinitionService.GetAlert"] =
                    new(null,
                        "READ of one definition by id, used for display only: "
                        + "`Definitions.GetAlert(alertId)?.Name ?? alertId`. The component takes the "
                        + "Name and nothing else, and falls back to the raw id when the alert is gone, "
                        + "so a deleted definition degrades to an identifier rather than throwing. The "
                        + "ids it passes are those already present in EvaluationFailures, so this edge "
                        + "widens no reach beyond the edge above."),

                // ══ Components/Shared/HealthBadge.razor ═══════════════════════════════════════

                ["Components/Shared/HealthBadge.razor → ExecutiveHealthService.GetAllHealthScoresAsync"] =
                    new(null, "Read: the estate health scores the badge renders. It is in MainLayout's chrome by rendering, not by location."),
                ["Components/Shared/HealthBadge.razor → UserSettingsService.GetFastAppLoad"] =
                    new(null, "Read: the fast-load preference, which only decides whether to yield first."),

                // ══ Components/Shared/PanelEditorModal.razor ══════════════════════════════════

                ["Components/Shared/PanelEditorModal.razor → sw.Stop"] =
                    new(null, "A local Stopwatch. The verb lexicon matches Stop; there is no service here."),
                ["Components/Shared/PanelEditorModal.razor → trimmed.ImportRow"] =
                    new(null, "A local DataTable, trimming the preview grid to its top rows."),
                ["Components/Shared/PanelEditorModal.razor → AppUserState.IsAuthorized"] =
                    new(null, "The gate itself (MayRunQueries)."),
                ["Components/Shared/PanelEditorModal.razor → ToastService.ShowSuccess"] =
                    new(null, "\"Detected N columns\" after a gated column detection."),
                ["Components/Shared/PanelEditorModal.razor → ToastService.ShowWarning"] =
                    new(null, "\"No server selected\" and \"no columns detected\" for that same path."),

                // ══ Components/Shared/QueryPlanModal.razor ════════════════════════════════════

                ["Components/Shared/QueryPlanModal.razor → cmd.ExecuteNonQueryAsync"] =
                    new("run_scripts",
                        "ExecuteSingleIndex — CREATE NONCLUSTERED INDEX on the instance the plan came "
                        + "from. A local SqlCommand, so the verb lexicon is the instrument that sees it."),
                ["Components/Shared/QueryPlanModal.razor → Process.Start"] =
                    new(null,
                        "Writes the plan XML to %TEMP% and shell-executes the .sqlplan so the OS opens "
                        + "it in Plan Explorer / SSMS. Launches a program on the OPERATOR's own desktop "
                        + "with a file this app just wrote; it touches no SQL Server. ⚠ Not gated, and "
                        + "recorded here rather than assumed away: it is a local-desktop act, and the "
                        + "app is a desktop app whose server mode is a different admission boundary."),
                ["Components/Shared/QueryPlanModal.razor → AppUserState.IsAuthorized"] =
                    new(null, "The gate itself (the run_scripts property guarding ExecuteSingleIndex)."),
                ["Components/Shared/QueryPlanModal.razor → ServerConnectionManager.GetConnection"] =
                    new(null, "Read: the connection the plan came from, to run the gated index creation against it."),
                ["Components/Shared/QueryPlanModal.razor → ServerConnectionManager.GetEnabledConnections"] =
                    new(null, "Read: the enabled catalogue, to resolve that connection."),
                ["Components/Shared/QueryPlanModal.razor → ConnectionHealthService.GetCapabilities"] =
                    new(null, "Read: cached capability flags for the target instance."),
                ["Components/Shared/QueryPlanModal.razor → IJSRuntime.InvokeVoidAsync"] =
                    new(null,
                        "The plan renderer's JS interop (showPlan / setSearchTerm / setCompactView / "
                        + "setDotNetRef). Draws in THIS circuit's DOM; no server is touched."),
                // 2026-10-07 (lane index-ddl-guardrails, critic C4).
                ["Components/Shared/QueryPlanModal.razor → IJSRuntime.InvokeAsync"] =
                    new(null, "window.confirm before the gated CREATE INDEX (ruling 2026-10-07 answer 3). It asks this circuit's browser and touches no server; a throw or no answer declines."),
                ["Components/Shared/QueryPlanModal.razor → UserSettingsService.GetNoPantsMode"] =
                    new(null, "Read: the dev-mode preference, an interlock in front of the gated index path."),
                // 2026-11-14 (lane bundle-operator-error-text M1): the plan-parse and index-creation failure toasts.
                ["Components/Shared/QueryPlanModal.razor → ToastService.ShowLoggedError"] =
                    new(null, "A failure toast in THIS circuit, composed under the reference the catch already logged; touches no server."),

                ["Components/Shared/QueryPlanModal.razor → IndexOptionSubstitution.Apply"] =
                    new(null,
                        "Ruling F-B, 2026-09-01. Pure text substitution of the {OPTION} placeholders in a "
                        + "suggested-index template, on this box, in memory — no connection, no server, no "
                        + "file. Registered because the verb lexicon reads 'Apply' as an acting verb, which "
                        + "is the right default: 'Apply' usually does mean apply. It is the ONE substitution "
                        + "shared by the preview and the execution, so the string an operator reads is the "
                        + "string that runs. The act it feeds — cmd.ExecuteNonQueryAsync — is the gated "
                        + "edge above."),

                // ── Ruling R1, 2026-09-01: the index-create path journals what it sends ──
                ["Components/Shared/QueryPlanModal.razor → DdlJournal.RecordAttempt"] =
                    new(null,
                        "Records (and flushes) the CREATE NONCLUSTERED INDEX statement before it is sent, "
                        + "so no statement executes unjournaled. Local audit chain; no server touched."),
                ["Components/Shared/QueryPlanModal.razor → DdlJournal.RecordOutcomeAsync"] =
                    new(null,
                        "Records the terminal state — succeeded, cancelled or failed — in the audit chain "
                        + "and the change ledger. Cancellation is recorded as effect-unknown, because "
                        + "cancelling CREATE INDEX does not prove nothing happened on the server."),
                ["Components/Shared/QueryPlanModal.razor → DdlJournal.RecordBlocked"] =
                    new(null,
                        "Records the two statement-shape refusals in ExecuteIndexFromOperator (not a "
                        + "single CREATE NONCLUSTERED INDEX; a separator, comment marker or GO). Kept in "
                        + "the tamper-evident chain because a refusal is evidence in its own right."),

                // ══ Components/Shared/DataGrid.razor ══════════════════════════════════════════
                //
                // Moved off the INERT list on 2026-09-01 (ruling R2(a)). The delegates behind the
                // Execute and Run-Job buttons still belong to DynamicDashboard and are still gated
                // there; what lives here now is the per-action confirmation that had to gate them.

                ["Components/Shared/DataGrid.razor → IJSRuntime.InvokeAsync"] =
                    new(null,
                        "window.confirm for the per-action confirmation in front of the Execute button — "
                        + "the app's existing per-action pattern (Sessions.razor's KILL uses the same "
                        + "call). It asks a question in THIS circuit's browser and touches no server. "
                        + "Ungated on purpose: the permission check belongs to the delegate's owner "
                        + "(DynamicDashboard.MayExecuteActions), and a confirmation that could itself be "
                        + "refused would fail OPEN. When the answer cannot be obtained the handler "
                        + "declines, which is the safe direction for a write gate."),
                ["Components/Shared/QueryPlanModal.razor → UserSettingsService.GetUseV2PlanIcons"] =
                    new(null, "Read: which icon set the plan renderer should use."),
                ["Components/Shared/QueryPlanModal.razor → ToastService.ShowSuccess"] =
                    new(null, "\"Plan opened\" and the index-created message."),
                ["Components/Shared/QueryPlanModal.razor → ToastService.ShowError"] =
                    new(null, "The rejection messages for a statement that is not a CREATE NONCLUSTERED INDEX, and parse failures."),
                ["Components/Shared/QueryPlanModal.razor → ToastService.ShowWarning"] =
                    new(null, "\"No plan available\"."),
                ["Components/Shared/QueryPlanModal.razor → ToastService.ShowInfo"] =
                    new(null, "The optimisation-tips panel."),

                // ══ Components/Shared/RateLimitBadge.razor ════════════════════════════════════

                ["Components/Shared/RateLimitBadge.razor → RateLimiter.GetTimeToReset"] =
                    new(null, "Read: seconds until the query-rate window resets."),
                ["Components/Shared/RateLimitBadge.razor → RateLimiter.GetConnectionTimeToReset"] =
                    new(null, "Read: the same for the connection-attempt window."),

                // ══ Components/Shared/RbacGuard.razor ═════════════════════════════════════════

                ["Components/Shared/RbacGuard.razor → AppUserState.IsAuthorized"] =
                    new(null,
                        "The permission wrapper itself. It calls IsAuthorized to DECIDE, which is the "
                        + "gate rather than a surface behind one."),

                // ══ Components/Shared/ServerConfigReviewPanel.razor ═══════════════════════════
                //
                // "Review last apply" (lane server-config-undo-tool, 2026-09-29). It reads a client server
                // and writes nothing there: the script is read-only (ServerConfigReviewScriptCensusTests)
                // and the rebuilt undo is saved and shown, never run (ServerConfigReviewServiceTests). Gated
                // on run_scripts anyway, the page's own gate, because it reaches a client server.

                ["Components/Shared/ServerConfigReviewPanel.razor → ServerConfigReviewService.RunReviewForInstanceAsync"] =
                    new("run_scripts",
                        "Runs the read-only review script against the instance the operator picked and writes "
                        + "the rebuilt undo to the output folder. It never runs the undo. Gated behind MayReview, "
                        + "the page's own run_scripts gate, read in the markup and in the handler."),
                ["Components/Shared/ServerConfigReviewPanel.razor → AppUserState.IsAuthorized"] =
                    new(null, "The gate itself (MayReview, run_scripts)."),
                ["Components/Shared/ServerConfigReviewPanel.razor → IJSRuntime.InvokeVoidAsync"] =
                    new(null,
                        "blazorDownloadFile and navigator.clipboard.writeText with undo text the panel already "
                        + "holds: a download or a copy in the operator's own browser. It touches no server, and "
                        + "both handlers check MayReview first."),
                ["Components/Shared/ServerConfigReviewPanel.razor → ToastService.ShowError"] =
                    new(null, "\"Review failed\", \"Download failed\" and \"Copy failed\" for the gated paths above."),
                // Lane service-first-u8-stage3 (C13.4, gate G1-01): the panel was extracted unchanged from
                // ServiceManagement.razor and is mounted ONLY there (:273, through a RenderFragment), below the
                // page's `if (!UserState.IsAuthorized("settings")) { <AccessDenied/> return; }` at :14-20. It has
                // no route and is compiled only in private builds (SQLT_SCRIPT_UPDATE).
                ["Components/Shared/ScriptUpdatePanel.razor → ScriptUpdateService.CheckForScriptUpdatesAsync"] =
                    new(null, "Read: lists the published scripts; reachable only inside ServiceManagement's settings gate."),
                ["Components/Shared/ScriptUpdatePanel.razor → ScriptUpdateService.LastCheck"] =
                    new(null, "Read: the in-memory outcome of the panel's own last check (verified or refused, with why; framework-m5); no I/O, no action."),
                ["Components/Shared/ScriptUpdatePanel.razor → ScriptUpdateService.DownloadScriptUpdatesAsync"] =
                    new(null, "Writes the scripts folder (signed-manifest hashes only, INV-8k); reachable only inside ServiceManagement's settings gate (its one mount)."),
                ["Components/Shared/ScriptUpdatePanel.razor → ToastService.ShowSuccess"] =
                    new(null, "The success toast after the gated download."),
                ["Components/Shared/ServerConfigReviewPanel.razor → ToastService.ShowSuccess"] =
                    new(null, "\"Undo script copied\" after the gated copy."),
                ["Components/Shared/ServerConfigReviewPanel.razor → ToastService.ShowWarning"] =
                    new(null, "\"Review not run\" when the instance is no longer a configured server."),

                // ══ Components/Shared/SessionBubbleView.razor ═════════════════════════════════

                ["Components/Shared/SessionBubbleView.razor → IJSRuntime.InvokeVoidAsync"] =
                    new(null, "bubbleDragInterop init/redraw/dispose. Drag geometry in this circuit's DOM."),

                // ══ Components/Dashboards/PainNowPanel.razor (lane live-pain-now, 2026-09-27) ═══

                ["Components/Dashboards/PainNowPanel.razor → PainNowService.GetAsync"] =
                    new(null,
                        "Reads the selected server's live state in one read-only batch (DMVs, msdb job history) "
                        + "and returns the ranked judgement. It writes nothing and holds no lock; the batch runs "
                        + "under the session-safety preamble. Rendered only on the /live pages, which are already "
                        + "gated as live monitoring."),
                ["Components/Dashboards/PainNowPanel.razor → AutoRefreshService.OnRefresh"] =
                    new(null, "Event subscribe/unsubscribe: re-reads on the shared refresh tick, through PeriodicRefreshGate."),
                ["Components/Dashboards/PainNowPanel.razor → AutoRefreshService.IntervalSeconds"] =
                    new(null,
                        "Read: the refresh interval in force, so the rate window may span two scheduled ticks "
                        + "(INV-F1, ruling R-PN, lane bundle-dashboard-refresh-default). It writes nothing."),
                ["Components/Dashboards/PainNowPanel.razor → ILogger<PainNowPanel>.LogWarning"] =
                    new(null, "Logs a failed sample or tick with a reference the panel shows, instead of throwing."),
                ["Components/Dashboards/PainNowPanel.razor → RefreshGate.CreateTimerLoadSource"] =
                    new(null,
                        "Not a service call: RefreshGate is the component's OWN PeriodicRefreshGate (one per "
                        + "component instance, never in DI, never shared), as in DynamicDashboard. This creates the "
                        + "30 s cancellation token for the panel's own timer-driven sample. It reaches no other "
                        + "circuit and writes no install state."),
                ["Components/Dashboards/PainNowPanel.razor → GlobalInstanceSelector.OnInstanceChanged"] =
                    new(null,
                        "Event subscribe/unsubscribe (fix round 1, INV-F3): re-samples at once when the dashboard's "
                        + "Instance selector moves. It never sets the selection; the one write is "
                        + "IServerContextService.SelectInstanceAsync, made by ServerSelector (Global mode) on "
                        + "execute_checks and registered in ShellSurfaceRegistry (2026-10-15)."),
                ["Components/Dashboards/PainNowPanel.razor → GlobalInstanceSelector.SelectedInstance"] =
                    new(null,
                        "Read (fix round 1, INV-F3): the instance the selector names, only to say in the subtitle "
                        + "when the sampled server differs or ALL is selected. It chooses no server."),

                // ══ Components/Dashboards/HintOverrideScriptPanel.razor (lane hint-override, 2026-09-30) ═══

                ["Components/Dashboards/HintOverrideScriptPanel.razor → HintOverrideScriptService.GenerateAsync"] =
                    new("run_scripts",
                        "Runs read-only diagnose SELECTs against the chosen database (under the session-safety "
                        + "preamble) and returns a script for a DBA to review. It writes nothing; the script is text "
                        + "the user copies or downloads. Gated on run_scripts like /maintenance-recommendations, "
                        + "because the text it hands over is a write."),
                ["Components/Dashboards/HintOverrideScriptPanel.razor → AppUserState.IsAuthorized"] =
                    new(null, "The gate itself (the run_scripts property guarding Build)."),
                ["Components/Dashboards/HintOverrideScriptPanel.razor → ServerConnectionManager.GetEnabledConnections"] =
                    new(null, "Read: the enabled catalogue, to list one option per server."),
                ["Components/Dashboards/HintOverrideScriptPanel.razor → ServerConnectionManager.CurrentServer"] =
                    new(null,
                        "Read: the connection and database the Query Store page is on, as the form's defaults. "
                        + "It never sets them."),
                ["Components/Dashboards/HintOverrideScriptPanel.razor → IJSRuntime.InvokeVoidAsync"] =
                    new(null,
                        "Copy (navigator.clipboard.writeText) and Download (downloadFile) of the generated text, in "
                        + "THIS circuit's browser. No server is touched."),

                // ══ Newly VISIBLE 2026-08-06: the method-group / value-position shape ══════════
                //
                // ShellSurfaceRegistry.EdgesIn learned to see `alias.Member` handed somewhere as a
                // VALUE — with no parentheses of its own. Every shape before it needed a '(', an
                // '=' or a '+=' immediately after the member, so a service method handed to an
                // event, or read as a property, was invisible to the whole instrument. In THIS
                // file's components all of the newly-visible edges are reads; the method-group
                // case that proves the shape matters is in the shell
                // (WelcomeTourOverlay's @onclick="Tour.ToggleAutoAdvance").

                ["Components/Shared/ActivateFullAuditCard.razor → IBundleAccessor.IsUnlocked"] =
                    new(null,
                        "Read: whether the bundle is unlocked, which decides the card's label and "
                        + "whether the Deactivate button is offered. The acts are TryActivate / "
                        + "Deactivate, registered above with the open question about their host."),

                ["Components/Shared/AdminGuard.razor → AdminAuthService.RequiresSetup"] =
                    new(null, "Read: is there no admin password yet, which renders the enrolment form instead of the prompt."),
                ["Components/Shared/AdminGuard.razor → AdminAuthService.IsOpenUnprotected"] =
                    new(null, "Read: is this install running with the legacy gate switched off, which renders the warning."),

                ["Components/Shared/BaselineSeedingProgress.razor → AlertBaselineService.SeededCount"] =
                    new(null, "Read: how many baseline pairs are seeded, for the progress bar."),
                ["Components/Shared/BaselineSeedingProgress.razor → AlertBaselineService.TotalPairCount"] =
                    new(null, "Read: the denominator of that bar."),
                ["Components/Shared/BaselineSeedingProgress.razor → AlertBaselineService.SeedingComplete"] =
                    new(null, "Read: whether to render the bar at all."),
                ["Components/Shared/BaselineSeedingProgress.razor → AlertBaselineService.IsBaselineEnabled"] =
                    new(null, "Read: whether the learned-baseline feature is switched on at all "
                        + "(alerts-r1-11). With it off, seeding never starts and SeedingComplete never "
                        + "flips, so the banner is gated on this to stop rendering a forever '0 of 0' "
                        + "progress bar for a feature nobody turned on. No control, no gate."),

                ["Components/Shared/DynamicDashboard.razor → DashboardConfigService.Config"] =
                    new(null,
                        "Read: the in-memory config object this dashboard's definition comes from. "
                        + "⚠ It is the SAME object the edit handlers mutate — re-reading it is not "
                        + "a reload from disk, which is why the layout refusal no longer claims to "
                        + "be one."),
                ["Components/Shared/DynamicDashboard.razor → ServerConnectionManager.CurrentServer"] =
                    new(null,
                        "Read: the connection this dashboard is pointed at, for the header, the "
                        + "SQLWATCH check and the Query-Store database list. The WRITE through it "
                        + "is CurrentServer.Database=, registered above on run_scripts."),
                ["Components/Shared/DynamicDashboard.razor → ServerConnectionManager.DiscoveryCompleted"] =
                    new(null, "Read: has instance discovery already run, so a dashboard switch can reuse the cache."),
                ["Components/Shared/DynamicDashboard.razor → GlobalInstanceSelector.SelectedInstance"] =
                    new(null,
                        "Read: the instance selected process-wide, which this dashboard targets and labels "
                        + "(INV-3). Since 2026-10-15 this component makes NO write of it: the one write is "
                        + "IServerContextService.SelectInstanceAsync, made by ServerSelector (Global mode) on "
                        + "execute_checks, registered in ShellSurfaceRegistry; InstanceSelectionCensusTests."),
                ["Components/Shared/DynamicPanel.razor → GlobalInstanceSelector.SelectedInstance"] =
                    new(null,
                        "Read (lane query-centric-drilldown): the instance the selector names, passed to DeadlockViewer "
                        + "only so its deadlock resources link to Query drill-down for that server (no link for ALL). "
                        + "It chooses no server and runs nothing."),
                ["Components/Shared/DynamicDashboard.razor → CachingQueryExecutor.IsServingStaleData"] =
                    new(null, "Read: renders the \"serving cached data\" banner."),
                ["Components/Shared/DynamicDashboard.razor → CachingQueryExecutor.TotalQueries"] =
                    new(null, "Read: one of three cache counters written to the debug log line after a load."),
                ["Components/Shared/DynamicDashboard.razor → CachingQueryExecutor.FreshHits"] =
                    new(null, "Read: the second of those three counters."),
                ["Components/Shared/DynamicDashboard.razor → CachingQueryExecutor.CacheHits"] =
                    new(null, "Read: the third of those three counters, logged beside them."),
                ["Components/Shared/DynamicDashboard.razor → RefreshGate.CreateTimerLoadSource"] =
                    new(null,
                        "Not a service call: RefreshGate is the component's OWN PeriodicRefreshGate (one per "
                        + "component instance, never in DI, never shared). This creates the cancellation "
                        + "token for the component's own timer-driven reload, linked so a user reload cancels "
                        + "it (lane refresh-has-no-inflight-guard, 2026-09-22). It reaches no other circuit "
                        + "and writes no install state."),

                ["Components/Shared/PanelEditorModal.razor → ServerConnectionManager.CurrentServer"] =
                    new(null,
                        "Read: which instance the gated Test-query and Detect-columns paths will run "
                        + "against, and the source of the \"No server selected\" warning. The ACT "
                        + "those two paths perform is pinned on ComponentActPins, not here, because "
                        + "no instrument in this file can see it."),
                ["Components/Shared/PanelEditorModal.razor → GlobalInstanceSelector.SelectedInstance"] =
                    new(null,
                        "Read: the instance selected process-wide. SelectedServerResolver picks it when "
                        + "it is one of the current record's servers, so the gated Test-query and "
                        + "Detect-columns paths reach ONE server rather than the record's whole list "
                        + "(lane sweep2-wp2b, ServerListConnectionCensusTests). The one WRITE is "
                        + "IServerContextService.SelectInstanceAsync, made by ServerSelector (Global mode)."),

                ["Components/Shared/RateLimitBadge.razor → RateLimiter.IsRateLimited"] =
                    new(null, "Read: is the query-rate window exhausted, for the badge's colour."),
                ["Components/Shared/RateLimitBadge.razor → RateLimiter.IsConnectionRateLimited"] =
                    new(null, "Read: the same for the connection-attempt window."),

                // ══ lane gemini-tables-build batch 3 (2026-11-05, gate G3-3) ══
                ["Components/Shared/StepsCouldNotRunNote.razor → DiagnosticScriptRunner.CouldNotRunText"] =
                    new(null, "Pure text: formats the count the page passes in (N step(s) could not run, or null for null and 0). No I/O, no state."),
            };

        /// <summary>
        /// A component-level pin: an ACT this file's instruments cannot see, and the permission it
        /// must stay behind. <paramref name="Markers"/> is the exact code shape the act is made
        /// of, so a pin cannot outlive the call it was written for.
        /// </summary>
        internal sealed record PinnedComponentAct(string Permission, string[] Markers, string Reason);

        /// <summary>
        /// COMPONENT → PERMISSION PINS. A DETECTION THAT WAS LOST, restored 2026-08-06.
        ///
        /// <para>The register above is per EDGE, and an edge is what an instrument can see. Both
        /// instruments are blind to what PanelEditorModal does: <c>cmd</c> is a local
        /// <c>SqlCommand</c>, so the edge scanner cannot resolve the receiver, and the retained
        /// verb lexicon explicitly excuses <c>ExecuteReader*</c> as a READ — which it is, of
        /// somebody's production server, running the T-SQL the caller typed into the panel editor.
        /// So the whole act is invisible, and the per-edge register has nowhere to hang a
        /// permission for it.</para>
        ///
        /// <para>The census AT 3f0dcf6 asserted this, through a gated-components list keyed by
        /// FILE. That list was replaced by the per-edge register on 2026-08-06 and the assertion
        /// went with it: changing PanelEditorModal's gate to any other permission — or to none —
        /// passed the new census in silence. An upgrade that removes a detection is not an
        /// upgrade, and this is the second time this lane has proved that sentence.</para>
        ///
        /// <para>Deliberately SMALL and deliberately not a fallback for laziness: a call the
        /// scanner CAN see belongs on <see cref="Edges"/>, where the entry is checked against the
        /// live scan. An entry here has to name an act no instrument reports, and
        /// <see cref="EachPinnedActIsStillInTheFileItIsPinnedTo"/> fails if the act leaves.</para>
        /// </summary>
        private static readonly Dictionary<string, PinnedComponentAct> ComponentActPins =
            new(StringComparer.Ordinal)
            {
                ["Components/Shared/PanelEditorModal.razor"] = new(
                    "run_scripts",
                    new[] { "new SqlCommand(", "ExecuteReaderAsync" },
                    "TestQuery and DetectColumns run the T-SQL the caller has typed into the panel "
                    + "editor against a connected instance (SqlConnection.OpenAsync + "
                    + "SqlCommand.ExecuteReaderAsync, plus a SELECT TOP 1 * FROM (<caller sql>) "
                    + "fallback). That is arbitrary T-SQL execution, the same act as /query, from a "
                    + "component with no route. Invisible to BOTH instruments: a local SqlCommand "
                    + "receiver the edge scanner cannot resolve, and an ExecuteReader* name the verb "
                    + "lexicon excuses as a read."),
            };

        /// <summary>
        /// Components that render interactive controls and reach NO service edge at all. Being
        /// here is a statement that somebody looked, plus a machine-checked claim that there is
        /// nothing to find: <see cref="TheInertListIsActuallyInert"/> re-derives it on every run.
        ///
        /// <para>Since 2026-08-06 "inert" is a much stronger claim than it used to be. It no longer
        /// means "makes no call matching an acting verb" — it means the edge scanner finds no call,
        /// no property write and no event subscription on any injected service, plus no local
        /// SqlCommand-shaped call the lexicon can see. A component that so much as logs is not on
        /// this list; it is on the register.</para>
        ///
        /// <para>Several are MODALS AND EDITORS that look like they should write. They do not: they
        /// raise an <c>EventCallback</c> and the host page performs the write, and every host page
        /// is covered by the page census. That is the whole reason the claim is re-derived rather
        /// than asserted — "the host does the writing" stops being true the day somebody adds a
        /// service call here, and this test is what notices.</para>
        /// </summary>
        private static readonly Dictionary<string, string> InertInteractiveComponents =
            new(StringComparer.OrdinalIgnoreCase)
            {
                // ⚠ DashboardToolbar SAT HERE, described as "dashboard chrome — filters, time
                // range, refresh; raises EventCallbacks to the host dashboard". That was false for
                // six calls (SetDataSource, SetRefreshInterval, SetDefaultTimeRange,
                // AutoRefreshService.SetInterval, PrintToPdfAsync, PrintViaBrowserAsync), and the
                // SAME COMMIT recorded DashboardToolbar → ServerConnectionManager.SetCurrentServer
                // on a second register. Two lists, one file, contradicting each other. It is now
                // shell, owned by ShellSurfaceRegistry, and
                // RbacShellSurfaceCensusTests.NoShellComponentSitsOnTheComponentCensusLists makes
                // that contradiction impossible rather than merely corrected.
                // ⚠ ActivateFullAuditCard and AdminGuard SAT HERE until 2026-08-06, the first as
                // "upsell card; navigates" and the second claiming no acting call while its own
                // prose described two. Both are false and both survived because the verb lexicon
                // has no Activate, no Deactivate, no Unlock and no Set. They are on the edge
                // register above now, with what they really call.
                ["Components/Shared/AddSectionModal.razor"] = "names a new report section and raises OnAdd; the host page persists it",
                ["Components/Shared/BlockingTreeViewer.razor"] = "renders a blocking chain as a tree; expand/collapse only",
                ["Components/Shared/CertificateTrustOffer.razor"] = "U8 C11.3: renders the trust button only when CanTrust (manage_servers, decided by the host) and raises OnTrust; Servers.razor's handler calls ServerCertificateTrust.TrustAfterError, which re-checks manage_servers",
                ["Components/Shared/LegacyTrustNotice.razor"] = "U8 C10.3: lists legacy-trust records; Got it shows only when CanAck (manage_servers) and raises OnAck; ServerCertificateTrust.AcknowledgeLegacyNotice re-checks it and writes the acked Ids",
                ["Components/Shared/LiveChips.razor"] = "lane live-timeline-chips-4b (step 4b, 4.4): draws the chips of the sample and the time on show it is given; a click on an IDLE or MAINT chip only raises OnSelect with the session's key, and the page selects it from memory (C2)",
                ["Components/Shared/LiveBubbles.razor"] = "lane live-sessions-timeline-bubbles (step 3, 4.1): draws the bubbles of the sample it is given; a click on a bubble or a strip chip only raises OnSelect with the session's key, and the page selects it from memory (B1)",
                ["Components/Shared/LiveSessionCard.razor"] = "lane live-sessions-timeline-bubbles (step 3, 4.3): draws the card of the selected session from the parameters it is given; its Full query, Plan, View, Look up and Close buttons only raise EventCallbacks, and the page does every read (B1, B3)",
                ["Components/Shared/LiveTopQueries.razor"] = "lane live-sessions-timeline-bubbles (step 3, the busiest statements): draws the page's busiest-statements state from the parameters it is given; its window, Read, Cancel and Plan buttons only raise EventCallbacks, the page does every read, and its sort buttons only reorder its own rows (TQ1)",
                ["Components/Shared/LiveLanes.razor"] = "lane live-sessions-timeline-lanes (step 2b, 4.3): draws the live timeline's lanes from the parameters it is given; a click on a blocking mark only raises OnMarkClick with the mark's index, and the page shows that saved event from memory (U1)",
                ["Components/Shared/CheckValidatorTable.razor"] = "displays check-validation results; row selection only",
                ["Components/Shared/CollapsibleSection.razor"] = "expand/collapse wrapper",
                ["Components/Shared/DashboardPanelWrapper.razor"] = "drag/resize chrome around a panel; raises EventCallbacks to DynamicDashboard",
                // ⚠ DataGrid.razor SAT HERE until 2026-09-01, as "sort/filter/top-N grid. It
                // RENDERS the action and run-job buttons, but the delegates behind them belong to
                // DynamicDashboard and are gated there". The delegate claim is still true, and the
                // inert claim is not: ruling R2(a) put the per-action CONFIRMATION in this file,
                // because this component is the only place the Execute button exists and a future
                // consumer of ActionColumn must inherit the gate rather than remember it. It is on
                // the edge register now, with the interop call it makes.
                ["Components/Shared/DeadlockViewer.razor"] = "renders deadlock XML; selection only",
                ["Components/Shared/DeltaStatCard.razor"] = "a stat card with a delta arrow",
                ["Components/Shared/FullDiagnosticsConfirm.razor"] = "U8 stage 2b INV-8q: the Full Diagnostics confirm dialog; injects nothing, renders the computed disclosure, the clean-up tick box and Cancel / Install and run, and raises OnCancel / OnInstallAndRun to FullAudit.razor, which runs the scripts (FullAuditEntryPointCensusTests)",
                ["Components/Shared/EditPageToolbar.razor"] = "edit/save/cancel toolbar; raises EventCallbacks to the host page",
                ["Components/Shared/FileSelectModal.razor"] = "picks a file path and raises OnSelect; the host page opens it",
                ["Components/Shared/PremiumLockCard.razor"] = "premium-lock card; navigates",
                ["Components/Shared/ReportSectionWrapper.razor"] = "section chrome in report edit mode; raises EventCallbacks to the host page",
                ["Components/Shared/SectionEditorModal.razor"] = "edits a section's title/layout in memory and raises OnSave; the host page persists it",
                ["Components/Shared/ServerDocSection.razor"] = "renders one documentation section; expand/collapse",
                ["Components/Shared/SessionDetailPanel.razor"] = "read-only session detail slide-out",
                ["Components/Shared/SessionLegend.razor"] = "colour legend; toggles a filter",
                ["Components/Shared/SqldbaConsentModal.razor"] = "the SQLDBA.ORG upload consent window; Accept and Cancel raise OnAccept / OnCancel and the Settings page records the consent",
                ["Components/Shared/SqldbaDefaultPanel.razor"] = "shows the SQLDBA.ORG default upload target and its consent state; Review and Switch to my own storage raise OnReview / OnSwitchToOwnStorage and the Settings page acts",
                ["Components/Shared/StatCard.razor"] = "single-value card; optional click raises an EventCallback",
            };

        // ── The tests ────────────────────────────────────────────────────

        /// <summary>
        /// THE ONE THAT FAILS WHEN A COMPONENT REACHES SOMETHING NOBODY HAS LOOKED AT.
        ///
        /// <para>Every edge every non-shell component makes must be on <see cref="Edges"/> by name.
        /// This is the inversion the round is for: the question is no longer "does this call look
        /// like a mutation" — which a word list answers wrongly for every word nobody thought of —
        /// but "is this edge on the record". An unrecognised call fails.</para>
        /// </summary>
        [Fact]
        public void EveryComponentEdgeIsOnTheRecord()
        {
            var unregistered = new List<string>();

            foreach (var component in EnumerateComponents())
            {
                // The always-rendered shell is owned by ShellSurfaceRegistry, which asks this exact
                // question of it already. Excluded so there is one place that speaks about a shell
                // file — the two-registers-disagreeing defect that created that class.
                if (ShellSurfaceRegistry.IsShell(component.Path)) continue;

                foreach (var edge in component.ActingCalls)
                {
                    var key = component.Path + " → " + edge;
                    if (!Edges.ContainsKey(key)) unregistered.Add(key);
                }
            }

            Assert.True(unregistered.Count == 0,
                "These component edges are on no register. A component has no route, so the PAGE census "
                + "cannot see it however carefully it is written — that is how ServerModeToggle came to "
                + "render a Start/Stop control on every AccessDenied page. Read the call, then add an "
                + "entry to RbacComponentGateCensusTests.Edges: a permission if it must be gated, or null "
                + "with a reason that says what the call actually is. Do not guess from the member's "
                + "name; that is the instrument this census replaced:\n  "
                + string.Join("\n  ", unregistered));
        }

        /// <summary>
        /// The other half of the accounting: a component that renders a control and reaches NO
        /// edge is still something somebody has to have looked at, because "it reaches nothing"
        /// is a claim about today's code and a service call is one line away.
        /// </summary>
        [Fact]
        public void EveryInteractiveComponentIsAccountedFor()
        {
            var unaccounted = EnumerateComponents()
                .Where(c => c.IsInteractive)
                .Where(c => !ShellSurfaceRegistry.IsShell(c.Path))
                .Where(c => c.ActingCalls.Count == 0)
                .Where(c => !InertInteractiveComponents.ContainsKey(c.Path))
                .Select(c => c.Path)
                .ToList();

            Assert.True(unaccounted.Count == 0,
                "These components render an interactive control, reach no service edge, and are on no "
                + "list. Add them to InertInteractiveComponents with a justification saying what they "
                + "are — the entry is what records that somebody looked:\n  "
                + string.Join("\n  ", unaccounted));
        }

        /// <summary>
        /// A register entry that names a permission is a claim about the shipped markup, so the
        /// file has to carry the gate and READ it. A <c>May…</c> property nothing consults is not
        /// a gate.
        /// </summary>
        [Theory]
        [MemberData(nameof(PermissionedComponentCases))]
        public void EachPermissionedEdgeIsGatedInTheComponentThatMakesIt(string path, string permission)
        {
            var text = ReadComponent(path);
            Assert.NotNull(text);

            var declaration = Regex.Match(text!,
                @"private bool (May[A-Za-z]+)\s*=>\s*UserState\.IsAuthorized\(""" + permission + @"""\)");
            Assert.True(declaration.Success,
                path + " is recorded as requiring \"" + permission + "\" — on Edges, or on "
                + "ComponentActPins for an act no instrument can see — but does not declare "
                + "`private bool MayXxx => UserState.IsAuthorized(\"" + permission + "\")`.");

            var gateName = declaration.Groups[1].Value;
            var uses = Regex.Matches(text!, @"\b" + gateName + @"\b").Count;
            Assert.True(uses >= 2,
                path + " declares " + gateName + " but nothing reads it (" + uses + " occurrence). "
                + "A gate that is declared and never consulted is not a gate.");

            Assert.False(text!.Contains("IsAuthorizedWithBreakGlass", StringComparison.Ordinal),
                path + " must not use IsAuthorizedWithBreakGlass — round 1 scoped break-glass to "
                + "Settings and Onboarding, the two surfaces that can undo a bad RBAC configuration. "
                + "None of these components can.");
        }

        /// <summary>
        /// One case per (component, permission) named anywhere on the register OR on
        /// <see cref="ComponentActPins"/>. The two sources feed ONE test on purpose: a pin has to
        /// be checked exactly as hard as an edge, or it becomes a comment with a dictionary around
        /// it.
        /// </summary>
        public static IEnumerable<object[]> PermissionedComponentCases =>
            Edges.Where(kv => kv.Value.Permission is not null)
                 .Select(kv => new
                 {
                     Path = kv.Key[..kv.Key.IndexOf(" → ", StringComparison.Ordinal)],
                     Permission = kv.Value.Permission!,
                 })
                 .Concat(ComponentActPins.Select(kv => new
                 {
                     Path = kv.Key,
                     Permission = kv.Value.Permission,
                 }))
                 .Distinct()
                 .Select(x => new object[] { x.Path, x.Permission });

        /// <summary>
        /// A pin names an ACT. If the act leaves the file, the pin is a reader believing somebody
        /// checked something that is not there — the same rot <see cref="TheListsHaveNoStaleEntries"/>
        /// catches for the register, which cannot see these acts at all.
        /// </summary>
        [Fact]
        public void EachPinnedActIsStillInTheFileItIsPinnedTo()
        {
            var stale = new List<string>();

            foreach (var (path, pin) in ComponentActPins)
            {
                var text = ReadComponent(path);
                if (text is null)
                {
                    stale.Add(path + " — no such component any more; remove or move the pin.");
                    continue;
                }

                foreach (var marker in pin.Markers)
                    if (!text.Contains(marker, StringComparison.Ordinal))
                        stale.Add(path + " — no longer contains \"" + marker
                                  + "\", which the pin describes as the act being gated.");
            }

            Assert.True(stale.Count == 0,
                "These component pins describe an act the file no longer performs:\n  "
                + string.Join("\n  ", stale));
        }

        /// <summary>
        /// The two selectors item 3b named, pinned at the handler. Since 2026-10-15 the INSTANCE half
        /// lives in ServerSelector's Global-mode pick (the dashboard's own instance &lt;select&gt; was
        /// deleted, lane one-instance-selector-scales-to-many); the Query-Store half is unchanged.
        ///
        /// <para>Gating the MARKUP would not hold: the change event is bound directly to the
        /// handler, and hiding the control leaves the handler reachable. The refusal is also
        /// asserted to be RENDERED — a refusal a caller cannot see is indistinguishable from a
        /// change that silently did not take, and the dropdown is rebuilt from the selection that
        /// actually holds so the control does not assert something false either.</para>
        /// </summary>
        [Fact]
        public void BothDynamicDashboardSelectorsRefuseAnUnauthorisedRetarget()
        {
            var text = ReadComponent("Components/Shared/DynamicDashboard.razor");
            Assert.NotNull(text);

            // The instance half, MOVED: the one selector refuses a denied caller as its first statement,
            // before the one write of the selection. RbacRound6RegressionTests also DRIVES this handler.
            var selector = ReadComponent("Components/Shared/ServerSelector.razor");
            Assert.NotNull(selector);
            var pick = MemberBody(selector!, "private async Task PickGlobalAsync(ServerSelectorItem item)");
            var pickGuard = pick.IndexOf("if (!MaySelectInstance) return;", StringComparison.Ordinal);
            var pickWrite = pick.IndexOf("ServerContext.SelectInstanceAsync(", StringComparison.Ordinal);
            Assert.True(pickGuard >= 0, "ServerSelector.PickGlobalAsync does not refuse a denied caller first.");
            Assert.True(pickWrite > pickGuard,
                "ServerSelector.PickGlobalAsync writes the selection before or without its refusal.");
            Assert.Contains("ConnectionRetargetGrant.ForCaller(UserState, \"execute_checks\")", pick, StringComparison.Ordinal);

            foreach (var (handler, mutation) in new[]
                     {
                         ("OnQueryStoreDatabaseChanged(ChangeEventArgs e)", "ConnectionManager.CurrentServer.Database ="),
                     })
            {
                var body = MemberBody(text!, handler);

                var guard = body.IndexOf("if (!MayExecuteActions)", StringComparison.Ordinal);
                var refuse = body.IndexOf("RefuseRetarget(", StringComparison.Ordinal);
                var early = body.IndexOf("return;", StringComparison.Ordinal);
                var write = body.IndexOf(mutation, StringComparison.Ordinal);

                Assert.True(guard >= 0, handler + " does not consult MayExecuteActions.");
                Assert.True(refuse > guard, handler + " must announce the refusal, not swallow it.");
                Assert.True(early > refuse, handler + " must leave without performing the retarget.");
                Assert.True(write > early,
                    handler + " performs " + mutation + " before or without the refusal path. A guard "
                    + "that runs after the write is not a guard.");
            }

            // The refusal reaches the screen, and the control is rebuilt from the truth.
            Assert.Contains("@_retargetRefusal", text!, StringComparison.Ordinal);
            Assert.Contains("_selectorGeneration++", text!, StringComparison.Ordinal);
            Assert.Contains("@key=\"@(\"qs-db-select-\" + _selectorGeneration)\"", text!, StringComparison.Ordinal);
        }

        /// <summary>
        /// The dashboard's half of the process-wide connection edge.
        ///
        /// <para><b>This test used to be the defect.</b> It read the body of
        /// <c>SetServerContext</c> and nothing else, and it certified a claim — "the single point
        /// all five call sites pass through" — that a SIXTH call site sixty lines further down the
        /// same file defeated. Two rounds of gating shipped with this test green. An instrument
        /// that inspects the method it has been told is the chokepoint cannot find the write that
        /// is not in it.</para>
        ///
        /// <para>So it now reads the WHOLE FILE for the edge, and the file-independent half of the
        /// question — can a call site anywhere reach the write without deciding? — moved to
        /// <see cref="ConnectionRetargetChokepointTests"/>, which runs the manager rather than
        /// reading it.</para>
        /// </summary>
        [Fact]
        public void TheServerContextChokepointRefusesAnUnauthorisedCaller()
        {
            var text = ReadComponent("Components/Shared/DynamicDashboard.razor");
            Assert.NotNull(text);

            // ── THE WHOLE FILE: no write of either edge at all (2026-10-15) ───────────────────
            //
            // SetServerContext and the header instance <select> are gone: the dashboard READS the
            // shared selection (INV-3). This is a character TRIPWIRE, not the guarantee; the
            // guarantee is InstanceSelectionCensusTests, which reads every caller of both edges from
            // the compiled IL. It is kept because it is where the next reader of this file looks.
            var code = CodeOnly(text!);
            Assert.DoesNotContain("SetCurrentServer(", code, StringComparison.Ordinal);
            Assert.DoesNotContain("SetSelectedInstance(", code, StringComparison.Ordinal);
            Assert.DoesNotContain("SelectInstanceAsync(", code, StringComparison.Ordinal);
            Assert.DoesNotContain("SetServerAsync(", code, StringComparison.Ordinal);

            // A caller who may not change the selection is told the view follows it, from the
            // load path rather than from a retarget that no longer exists here.
            var initBody = MemberBody(text!, "private async Task InitializeDashboard()");
            Assert.Contains("if (!MaySelectInstance) NoteContextFollowsTheProcess();", initBody, StringComparison.Ordinal);

            // The fifth write, by name. It was inside the discovery loop, ungated, on the path
            // every dashboard load takes — and it is now not a write at all: discovery is handed
            // the connection it is to probe.
            var discovery = MemberBody(text!, "private async Task DiscoverAndUpdateInstancesAsync()");
            Assert.DoesNotContain("SetCurrentServer", discovery, StringComparison.Ordinal);
            Assert.Contains("Discovery.DiscoverAsync(", discovery, StringComparison.Ordinal);

            // ── The notice, and the thing it must not go back to saying ───────────────────────
            //
            // It reaches the screen, in a header that renders even when there is no current server
            // to describe; and it is a PROPERTY composed at render, not a string frozen at the
            // moment of refusal. The frozen one said "so nothing was changed" for the rest of the
            // load however the connection moved afterwards.
            Assert.Contains("@ContextFollowNotice", text!, StringComparison.Ordinal);
            Assert.Contains("|| ContextFollowNotice is not null", text!, StringComparison.Ordinal);
            Assert.Contains("private string? ContextFollowNotice", text!, StringComparison.Ordinal);
            Assert.DoesNotContain("so nothing was changed", CodeOnly(text!), StringComparison.Ordinal);

            // …and it is conditioned on a measurement rather than on an assumption: the current
            // server observed before this load could have written anything, compared with the one
            // in force at render.
            var notice = MemberBody(text!, "private string? ContextFollowNotice");
            Assert.Contains("_contextAtInitObserved", notice, StringComparison.Ordinal);
            Assert.Contains("_contextAtInit,", notice, StringComparison.Ordinal);
            Assert.Contains("ConnectionManager.CurrentServer", notice, StringComparison.Ordinal);

            var init = MemberBody(text!, "private async Task InitializeDashboard()");
            Assert.Contains("_contextAtInit = ConnectionManager.CurrentServer?.Id;", init,
                StringComparison.Ordinal);

            // …and it is taken ONCE PER LOAD, which is the half this pin used to leave out.
            //
            // Asserting only that the measurement EXISTS certifies its presence and never that it
            // measures what the sentence beside it claims — the instrument mistake this file's own
            // header is about. InitializeDashboard runs TWICE on one page load (OnInitializedAsync,
            // then OnParametersSetAsync's first pass), and the second capture overwrote the
            // observation with the state the load had already produced. A build carrying the
            // discovery loop's fifth write then rendered "which is the server this page began
            // loading with" underneath GATEPROBE-NOSUCHHOST, on the load that moved it there.
            var onceGuard = init.IndexOf("if (!_contextAtInitObserved", StringComparison.Ordinal);
            var capture = init.IndexOf("_contextAtInit = ConnectionManager.CurrentServer?.Id;",
                StringComparison.Ordinal);
            Assert.True(onceGuard > 0 && onceGuard < capture,
                "The context measurement is taken unconditionally, before the assignment is "
                + "guarded. InitializeDashboard runs twice per page load and the second pass then "
                + "erases the load's own movement from the evidence the notice is composed from.");
            Assert.Contains("_contextAtInitFor = DashboardId;", init, StringComparison.Ordinal);

            // The two writes that do NOT pass through the chokepoint, both on the load path.
            // Matched on one line each so the assertion does not depend on this file's line endings.
            foreach (var conditioned in new[]
                     {
                         "if (MayExecuteActions && !string.IsNullOrEmpty(Dashboard.DefaultDatabase)",
                         "if (MayExecuteActions && _queryStoreDatabases.Any()",
                     })
                Assert.Contains(conditioned, text!, StringComparison.Ordinal);
        }

        /// <summary>
        /// The install-wide layout write, pinned at its single chokepoint, plus the render
        /// condition so a denied caller is not offered the mode.
        /// </summary>
        [Fact]
        public void TheDashboardLayoutSaveIsGatedAtItsChokepoint()
        {
            var text = ReadComponent("Components/Shared/DynamicDashboard.razor");
            Assert.NotNull(text);

            var at = text!.IndexOf("private void DashSaveAndRebuild()", StringComparison.Ordinal);
            Assert.True(at > 0, "DashSaveAndRebuild no longer exists — re-point this pin.");

            var body = text[at..Math.Min(text.Length, at + 1400)];
            Assert.Contains("if (LayoutEditRefused()) return;", body, StringComparison.Ordinal);

            // The guard sits BEFORE the write, not beside it.
            Assert.True(
                body.IndexOf("if (LayoutEditRefused()) return;", StringComparison.Ordinal)
                    < body.IndexOf("ConfigService.UpdateConfig", StringComparison.Ordinal),
                "The permission check must precede the write it is guarding.");

            Assert.Contains("_noPantsMode && MayEditDashboardLayout", text, StringComparison.Ordinal);
            Assert.Contains("@LayoutRefusalNotice", text, StringComparison.Ordinal);
        }

        /// <summary>
        /// THE REFUSAL HAS TO BE TRUE, and it was not.
        ///
        /// <para>The guard used to sit only at the save, so all six handlers mutated
        /// <c>Dashboard.Panels</c> first and the refusal then "re-read from the service so the
        /// panels on screen are the ones on disk". <c>ConfigService.Config</c> returns the SAME
        /// in-memory object those handlers had just edited, so nothing was undone and the sentence
        /// under the edited layout said the layout was the saved one.</para>
        ///
        /// <para>Two assertions, because either one alone can be satisfied while the defect
        /// stands: every handler refuses BEFORE its first mutation, and no refusal path claims a
        /// reload it does not perform.</para>
        /// </summary>
        [Fact]
        public void EveryLayoutEditHandlerRefusesBeforeItMutates()
        {
            var text = ReadComponent("Components/Shared/DynamicDashboard.razor");
            Assert.NotNull(text);

            foreach (var (signature, mutation) in new[]
                     {
                         ("private void DashMoveUp(PanelDefinition panel)", "panels.RemoveAt(idx)"),
                         ("private void DashMoveDown(PanelDefinition panel)", "panels.RemoveAt(idx)"),
                         ("private void DashDeletePanel(PanelDefinition panel)", "Dashboard.Panels.Remove(panel)"),
                         ("private void DashTogglePanel(PanelDefinition panel)", "panel.Enabled = !panel.Enabled"),
                         ("private async Task DashSavePanel(PanelDefinition updated)", "Dashboard.Panels[idx] = updated"),
                         ("private async Task DashHandlePanelAdded(ReportSection section)", "Dashboard.Panels.Add("),
                     })
            {
                var body = MemberBody(text!, signature);

                var guard = body.IndexOf("LayoutEditRefused()", StringComparison.Ordinal);
                var write = body.IndexOf(mutation, StringComparison.Ordinal);

                Assert.True(guard >= 0, signature + " does not consult LayoutEditRefused().");
                Assert.True(write > guard,
                    signature + " performs " + mutation + " before it is refused. A guard that runs "
                    + "after the mutation has to undo it, and the undo this file used to attempt "
                    + "re-read the very object the handler had just changed.");
            }

            // The claim that was false, checked STRUCTURALLY rather than by banning a phrase: the
            // refusal path must not re-read ConfigService.Config at all. That re-read was the
            // "undo", it returns the object the handler just mutated, and its presence is what the
            // false sentence was describing. (The prose ABOVE the method quotes the old claim on
            // purpose; MemberBody starts at the signature, so the history is kept and the code is
            // what is measured.)
            var refusal = MemberBody(text!, "private bool LayoutEditRefused()");
            Assert.DoesNotContain("ConfigService.Config", refusal, StringComparison.Ordinal);
            Assert.DoesNotContain("panels on screen are the ones on disk", refusal, StringComparison.Ordinal);

            // And the refusal says what is true — of the cause it is describing.
            //
            // The sentence used to live in LayoutEditRefused and to end "nothing on this page was
            // altered". Two things were wrong with it once the notice became reachable a second
            // way. It is not true of the OTHER cause: when authorisation drops while edit mode is
            // open, no change was submitted, so "the change was refused" describes nothing. And it
            // was not quite true of its own cause either, because the refusal closes edit mode,
            // which is a change to this page. Two causes, two sentences, and both say what did NOT
            // happen in terms of the thing at stake — the panels.
            var notice = MemberBody(text!, "private string? LayoutRefusalNotice =>");
            Assert.Contains("so the change was refused: no panel was", notice, StringComparison.Ordinal);
            Assert.Contains("no longer authorised for settings, so editing has been closed", notice,
                StringComparison.Ordinal);
            Assert.DoesNotContain("nothing on this page was altered", CodeOnly(text!), StringComparison.Ordinal);

            // The second cause has to be REACHED by something, or it is a sentence with no state.
            // OnAfterRender closes an armed edit toolbar the moment the permission behind it goes
            // away. In the shipped UI a caller who may not edit is never offered edit mode — the
            // Edit Page button carries the same permission as the guard — so every route to EITHER
            // notice runs through a mid-session authorisation drop, and this is the one that does
            // not also require the caller to click a control they can no longer be shown.
            // OBSERVED 2026-08-07 on :5199: RBAC off ⇒ loopback bootstrap admin ⇒ Edit Page clicked;
            // RBAC then enabled from a second tab (in-process, "switched on and ENFORCED"); the next
            // render printed the AuthorisationDropped sentence and withdrew the button, and a click
            // on Move up in the same state printed the ChangeRefused one with dashboard-config.json
            // untouched on disk.
            var after = MemberBody(text!, "protected override void OnAfterRender(bool firstRender)");
            Assert.Contains("if (!_dashEditMode || MayEditDashboardLayout) return;", after,
                StringComparison.Ordinal);
            Assert.Contains("LayoutRefusalCause.AuthorisationDropped", after, StringComparison.Ordinal);
            Assert.Contains("_dashEditMode = false;", after, StringComparison.Ordinal);
            Assert.DoesNotContain("LayoutEditRefused", after, StringComparison.Ordinal);

            // The inherited comment at DashResetPanels, which claimed the same reload.
            Assert.DoesNotContain("Reload config from disk", text!, StringComparison.Ordinal);
        }

        /// <summary>
        /// ActivateFullAuditCard is hosted only by the Settings page, which gates on break-glass.
        /// Since SEC-3 (2026-08-26) its licence-install action carries a stricter authenticated-admin
        /// gate of its own (MayInstallBundle), pinned as a permissioned edge above; this test pins
        /// the weaker outer relationship — WHERE the card renders and that its host is gated — which
        /// is prose until something checks it, and prose is what this lane has died of.
        /// </summary>
        [Fact]
        public void ActivateFullAuditCardIsReachedOnlyFromTheGatedSettingsPage()
        {
            var root = RawPassedScan.RepoRoot();
            var hosts = new List<string>();

            foreach (var scanRoot in new[] { "Pages", "Components" })
            {
                var dir = new DirectoryInfo(Path.Combine(root.FullName, scanRoot));
                if (!dir.Exists) continue;
                foreach (var file in dir.EnumerateFiles("*.razor", SearchOption.AllDirectories))
                {
                    // A component is not its own host. The card injects
                    // ILogger<ActivateFullAuditCard>, and that generic argument carries the same
                    // "<ActivateFullAuditCard" token this scan looks for — so without this line the
                    // card reports itself as a hosting page. Skipping the file BY PATH (not by
                    // filtering the token) keeps the scan's reach over every OTHER component
                    // unchanged: a real second host still fails this test.
                    if (string.Equals(Path.GetRelativePath(root.FullName, file.FullName).Replace('\\', '/'),
                            "Components/Shared/ActivateFullAuditCard.razor", StringComparison.Ordinal))
                        continue;
                    if (!File.ReadAllText(file.FullName).Contains("<ActivateFullAuditCard", StringComparison.Ordinal)) continue;
                    hosts.Add(Path.GetRelativePath(root.FullName, file.FullName).Replace('\\', '/'));
                }
            }

            Assert.Equal(new[] { "Pages/Settings.razor" }, hosts.OrderBy(h => h, StringComparer.Ordinal).ToArray());

            var settings = ReadComponent("Pages/Settings.razor");
            Assert.NotNull(settings);
            Assert.Contains("UserState.IsAuthorizedWithBreakGlass(\"settings\")", settings!, StringComparison.Ordinal);
        }

        /// <summary>
        /// The inert list, re-derived. If somebody adds a service call to one of these, the list
        /// stops being true OUT LOUD instead of quietly — which is the failure mode round 2's page
        /// census had and round 3 paid for.
        /// </summary>
        [Fact]
        public void TheInertListIsActuallyInert()
        {
            var byPath = EnumerateComponents().ToDictionary(c => c.Path, c => c, StringComparer.OrdinalIgnoreCase);

            var offenders = new List<string>();
            foreach (var entry in InertInteractiveComponents)
            {
                if (!byPath.TryGetValue(entry.Key, out var component)) continue; // TheListsHaveNoStaleEntries
                if (component.ActingCalls.Count > 0)
                    offenders.Add(entry.Key + " → " + string.Join(", ", component.ActingCalls)
                                  + "\n      justification on file: \"" + entry.Value + "\"");
            }

            Assert.True(offenders.Count == 0,
                "These components are on the INERT list but call something that changes state outside "
                + "this process. Gate them and move them to GatedComponents, or register the call in "
                + "ReviewedActingComponents with the reason:\n  " + string.Join("\n  ", offenders));
        }

        /// <summary>
        /// Every justification says something. An empty or placeholder entry is how a list becomes
        /// decoration.
        /// </summary>
        [Fact]
        public void EveryReviewedEntryCarriesAJustification()
        {
            static bool Thin(string reason) =>
                reason.Trim().Length < 20
                || reason.Contains("TODO", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("n/a", StringComparison.OrdinalIgnoreCase);

            var thin = InertInteractiveComponents.Where(kv => Thin(kv.Value)).Select(kv => kv.Key)
                .Concat(Edges.Where(kv => Thin(kv.Value.Reason)).Select(kv => kv.Key))
                .ToList();

            Assert.True(thin.Count == 0,
                "These entries carry no real justification:\n  " + string.Join("\n  ", thin));
        }

        /// <summary>
        /// An allow-list nobody prunes is an allow-list that becomes the whole app. A register
        /// entry for an edge the component no longer makes is worse than useless: it is a reader
        /// believing somebody checked something that is not there.
        /// </summary>
        [Fact]
        public void TheListsHaveNoStaleEntries()
        {
            var byPath = EnumerateComponents().ToDictionary(c => c.Path, c => c, StringComparer.OrdinalIgnoreCase);
            var stale = new List<string>();

            foreach (var path in InertInteractiveComponents.Keys)
                if (!byPath.ContainsKey(path))
                    stale.Add(path + " — no such non-routable component any more; remove or move the entry.");

            foreach (var key in Edges.Keys)
            {
                var split = key.IndexOf(" → ", StringComparison.Ordinal);
                var path = key[..split];
                var edge = key[(split + 3)..];

                if (!byPath.TryGetValue(path, out var component))
                {
                    stale.Add(key + " — no such non-routable component any more.");
                    continue;
                }
                if (!component.ActingCalls.Contains(edge, StringComparer.Ordinal))
                    stale.Add(key + " — registered but the component no longer makes this call; prune it.");
            }

            // A component on the inert list must not also be on the register — "reviewed" would
            // then mean whichever list the reader happened to open. That contradiction, held in one
            // commit, is what created ShellSurfaceRegistry.
            foreach (var key in Edges.Keys)
            {
                var path = key[..key.IndexOf(" → ", StringComparison.Ordinal)];
                if (InertInteractiveComponents.ContainsKey(path))
                    stale.Add(path + " — is on the INERT list AND has register edges. Only one can be true.");
            }

            Assert.True(stale.Count == 0, "Stale entries:\n  " + string.Join("\n  ", stale.Distinct()));
        }

        /// <summary>
        /// ServerModeToggle specifically, pinned. It is the reason this file exists, and the shape
        /// that made it dangerous — rendered by StatusBar, which MainLayout renders on every route,
        /// including the AccessDenied pages — is a shape a refactor could restore without touching
        /// the toggle itself.
        /// </summary>
        [Fact]
        public void ServerModeToggleIsGatedAndStillRenderedByTheLayout()
        {
            var toggle = ReadComponent("Components/Shared/ServerModeToggle.razor");
            Assert.NotNull(toggle);

            Assert.Contains("UserState.IsAuthorized(\"settings\")", toggle!, StringComparison.Ordinal);

            // Denied renders NOTHING — the boundary must WRAP the whole component's markup, not
            // one branch of it, or the Start button (the `else` arm, shown when the server is NOT
            // running) stays live for a denied caller.
            //
            // ROUND 7: this was an early `return` in the render body until 2026-08-02. Identical
            // effect, but a bare `return` is invisible to a census that asks "is this control
            // inside a boundary?", and that question is now the decider because the question it
            // replaced — "what does this handler call?" — was answered green for a live exploit by
            // one line of C#.
            var markupAt = toggle.IndexOf("<div class=\"server-mode-toggle", StringComparison.Ordinal);
            Assert.True(markupAt > 0, "ServerModeToggle no longer renders its own root div.");

            var enclosing = ShellBoundaryScan
                .BoundaryRegions(ShellBoundaryScan.Blank(toggle))
                .Where(r => markupAt >= r.Start && markupAt < r.End)
                .ToList();

            Assert.True(enclosing.Any(r => r.Permission == "settings"),
                "The boundary must wrap the whole component's markup: gating only the running "
                + "branch would leave the Start button live for a denied caller.");

            Assert.DoesNotContain(enclosing, r => r.BreakGlass);

            // Both handlers, not just the render.
            Assert.Contains("private async Task StartServer()", toggle, StringComparison.Ordinal);
            var startBody = toggle[toggle.IndexOf("private async Task StartServer()", StringComparison.Ordinal)..];
            Assert.Contains("if (!MayControlServerMode) return;", startBody[..200], StringComparison.Ordinal);

            var stopBody = toggle[toggle.IndexOf("private async Task StopServer()", StringComparison.Ordinal)..];
            Assert.Contains("if (!MayControlServerMode) return;", stopBody[..200], StringComparison.Ordinal);

            // The rendering relationship that made it reach every page. If this ever stops being
            // true the component is no longer app-wide, and the note above should be corrected
            // rather than left to mislead.
            var statusBar = ReadComponent("Components/Layout/StatusBar.razor");
            Assert.NotNull(statusBar);
            Assert.Contains("<ServerModeToggle", statusBar!, StringComparison.Ordinal);
        }

        // ── Scanner ──────────────────────────────────────────────────────

        /// <summary>
        /// Every path named on any of the three lists in this file. Read by
        /// <c>RbacShellSurfaceCensusTests.NoShellComponentSitsOnTheComponentCensusLists</c>, which
        /// is what stops the shell from being described in two places that can disagree.
        /// </summary>
        /// <summary>
        /// Is this <c>"path → edge"</c> key on the register. Exposed so
        /// <see cref="RbacComponentCensusInstrumentTests"/> can drive the census's own predicate
        /// rather than restate it — a negative control that reimplements the thing it is testing
        /// proves only that the reimplementation agrees with itself.
        /// </summary>
        internal static bool IsRegistered(string key) => Edges.ContainsKey(key);

        internal static IEnumerable<string> AllListedComponentPaths() =>
            Edges.Keys
                .Select(k => k[..k.IndexOf(" → ", StringComparison.Ordinal)])
                .Concat(InertInteractiveComponents.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase);

        internal sealed record ComponentFile(string Path, bool IsInteractive, IReadOnlyList<string> ActingCalls);

        /// <summary>
        /// Every <c>.razor</c> under <c>Pages/</c> or <c>Components/</c> that carries NO
        /// <c>@page</c> directive — i.e. everything the page census cannot see — with whether it
        /// binds a DOM event and what acting calls it makes.
        /// </summary>
        internal static List<ComponentFile> EnumerateComponents()
        {
            var root = RawPassedScan.RepoRoot();
            var pageDirective = new Regex(@"^\s*@page\s+""", RegexOptions.Multiline);

            // @on* covers click/change/input/submit/keydown/…; @bind covers two-way inputs, which
            // are how a modal's fields are edited. Either makes a component something a caller can
            // OPERATE, which is the property that matters.
            var interactive = new Regex(@"@on[a-z]+\s*=|@bind\b", RegexOptions.Compiled);

            var components = new List<ComponentFile>();
            foreach (var scanRoot in new[] { "Pages", "Components" })
            {
                var dir = new DirectoryInfo(Path.Combine(root.FullName, scanRoot));
                if (!dir.Exists) continue;

                foreach (var file in dir.EnumerateFiles("*.razor", SearchOption.AllDirectories))
                {
                    var text = File.ReadAllText(file.FullName);
                    if (pageDirective.IsMatch(text)) continue;   // routable — the page census owns it

                    var codeBehind = file.FullName + ".cs";
                    if (File.Exists(codeBehind)) text += File.ReadAllText(codeBehind);

                    components.Add(new ComponentFile(
                        Path.GetRelativePath(root.FullName, file.FullName).Replace('\\', '/'),
                        interactive.IsMatch(text),
                        ActingCallsIn(text)));
                }
            }
            return components;
        }

        /// <summary>
        /// What this census now asks of a component, and the reason it asks it this way.
        ///
        /// <para><b>The edge scanner is the primary instrument.</b>
        /// <see cref="ShellSurfaceRegistry.EdgesIn"/> enumerates EVERY call and EVERY property
        /// assignment on an injected service, asking nothing at all about the member's name. An
        /// edge that is not on the register FAILS. That inversion is the whole upgrade: the verb
        /// lexicon this census used to run on is a match-known instrument, blind by construction to
        /// every verb nobody thought of, and it was defeated five times in five rounds — most
        /// plainly by a bare <c>Set</c> (<c>UserSettings.SetAnonymiseServerNames</c>, live from a
        /// LAN denial page, census green) and by a property write, which a call-shaped regex cannot
        /// match at all.</para>
        ///
        /// <para><b>The verb lexicon is kept, narrowed to where the edge scanner is blind.</b>
        /// <see cref="RbacPageGateCensusTests.MutatingCalls"/> is retained for calls on receivers
        /// that are NOT injected services — a local <c>SqlCommand</c>, <c>SqlConnection</c>,
        /// <c>Process</c>. Those are precisely the calls the edge scanner cannot see, and they are
        /// the ones that gated DynamicDashboard, QueryPlanModal and PanelEditorModal in the first
        /// place. Dropping the lexicon here would have LOST <c>cmd.ExecuteNonQueryAsync</c> —
        /// an upgrade that removes a detection is not an upgrade.</para>
        ///
        /// <para>Splitting the two instruments by RECEIVER, rather than unioning them raw, also
        /// stops one call arriving on the register twice under two names: the edge scanner records
        /// <c>ServerConnectionManager.AddConnection</c> (the declared TYPE) where the lexicon
        /// records <c>ConnectionManager.AddConnection</c> (the alias). Two keys for one call is how
        /// a register starts to disagree with itself.</para>
        ///
        /// <para>This reads <see cref="ShellSurfaceRegistry.EdgesIn"/> and <see cref="ShellSurfaceRegistry.InjectedAliases"/>
        /// over TEXT, never <see cref="ShellSurfaceRegistry.EdgesOf"/>, so the IL helper-edge arm lane
        /// bundle-census-blind-spots added to the shell census (M3, 2026-11-13) does NOT widen this census: a call a
        /// non-shell component makes inside a helper it hands a service to is not seen here (stated limit, critic C21).</para>
        /// </summary>
        internal static List<string> ActingCallsIn(string text)
        {
            var edges = ShellSurfaceRegistry.EdgesIn(text);
            var injected = ShellSurfaceRegistry.InjectedAliases(text);

            var localCalls = RbacPageGateCensusTests.MutatingCalls(text)
                .Where(c =>
                {
                    var dot = c.IndexOf('.');
                    return dot > 0 && !injected.ContainsKey(c[..dot]);
                });

            return edges.Concat(localCalls)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(c => c, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// The file with its comment lines removed.
        ///
        /// <para>Needed by the two "this sentence must never be printed again" assertions below. A
        /// struck claim is QUOTED in this tree on purpose — the comment above a fix says what the
        /// fix is a fix for, and deleting that history is how the same sentence comes back in a new
        /// costume three months later. So the ban has to be on what can REACH A SCREEN, which is
        /// the string literals, not on the file's memory of its own mistakes. Same line filter the
        /// edge scanner uses.</para>
        /// </summary>
        private static string CodeOnly(string text) =>
            string.Join("\n", text.Split('\n')
                .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal))
                .Where(l => !l.TrimStart().StartsWith("///", StringComparison.Ordinal))
                .Where(l => !l.TrimStart().StartsWith("*", StringComparison.Ordinal))
                .Where(l => !l.TrimStart().StartsWith("@*", StringComparison.Ordinal)));

        /// <summary>
        /// The text of one member, from its signature to the start of the next member at the same
        /// indent. A fixed character window was tried first and was wrong: a doc comment in front
        /// of the guard pushed the guard out of it, and the pin failed on correct code. A window
        /// that can silently exclude the thing it is looking for is the same instrument mistake
        /// this whole census is about.
        /// </summary>
        private static string MemberBody(string text, string signature)
        {
            var at = text.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(at > 0, signature + " no longer exists — re-point this pin at whatever replaced it.");

            var next = text.IndexOf("\n    private ", at + signature.Length, StringComparison.Ordinal);
            return next > 0 ? text[at..next] : text[at..];
        }

        private static string? ReadComponent(string relativePath)
        {
            var full = Path.Combine(RawPassedScan.RepoRoot().FullName,
                                    relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) return null;
            var text = File.ReadAllText(full);
            if (File.Exists(full + ".cs")) text += File.ReadAllText(full + ".cs");
            return text;
        }
    }
}
