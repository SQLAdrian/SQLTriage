/* In the name of God, the Merciful, the Compassionate */
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Serilog;

namespace SQLTriage.Data.Services
{
    /// <summary>Why a gated tick may not run (lane desktop-defers-to-service, F6). <see cref="AlertEngineGate.MayRun{TEngine}(TEngine?, bool, AlertDefinitionService?)"/>
    /// is exactly <c>Gate(...) == Run</c>; every log line and banner that says "off" branches on the reason, so a deferred
    /// full build never tells its user to "turn on Watch my servers".</summary>
    internal enum EngineGate
    {
        Run,
        CommunitySwitchOff,
        DeferredToHost,
    }

    /// <summary>
    /// A twin-set engine (one the headless host also starts) that keeps per-run memory which goes stale while it stands
    /// down. <see cref="AlertEngineGate"/> calls <see cref="OnDeferred"/> when its decision flips from run to deferred and
    /// <see cref="OnResumed"/> when it flips back, from inside the gate call the engine's own tick makes (lane
    /// desktop-defers-to-service, F5). An implementation does only what is safe from any thread: it takes the engine's own
    /// lock, or it sets a flag the tick applies under that lock. Guard: DesktopDefersCensusTests
    /// (EveryTwinType_implementsIDeferrableEngine) requires every twin type to implement it.
    /// <para>S2-1: <see cref="LiveTickInterval"/> is the engine's OWN base tick. Each tick that passes its gate (and its own
    /// on/off switch) calls <see cref="HostRole.StampLiveTick"/>, and the headless host publishes those stamps in its lease.
    /// Guard: DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate.</para>
    /// </summary>
    internal interface IDeferrableEngine
    {
        void OnDeferred();
        void OnResumed();
        /// <summary>The engine's own base tick: a stamp older than three of these (and never less than three heartbeats)
        /// means the engine is not live.</summary>
        TimeSpan LiveTickInterval { get; }
    }

    /// <summary>What the desktop concluded about this install's headless host lease.</summary>
    internal enum LeaseVerdict
    {
        /// <summary>This process IS the headless host (service or --server). It never defers.</summary>
        Headless,
        /// <summary>The support-only environment override is set: run beside the service.</summary>
        Override,
        NoLease,
        Corrupt,
        BadHostKind,
        OwnPid,
        ForeignInstall,
        NotHeld,
        Unverifiable,
        EngineStopped,
        TickStale,
        TickInFuture,
        BuildMismatch,
        /// <summary>The ONLY verdict that defers (INV-DS3).</summary>
        Verified,
    }

    /// <summary>
    /// Lane desktop-borrows-service-licence-tier (H1, INV-B1): what a Free window may SAY about a verified host's licence.
    /// A type of its own on purpose: no gate, row listing, entitlement, seat or cap accepts it, so a borrow cannot be
    /// passed to anything that decides. <see cref="HostRole.DecideBorrow"/> is the only producer; it never yields a
    /// <see cref="Licensing.FullTierState"/>. Guard: BorrowedLicenceReaderCensusTests (no product method outside its
    /// allow-list references this type) and BorrowedLicenceTests (every shape row).
    /// </summary>
    internal enum ServiceTier
    {
        /// <summary>The host runs a Full customer licence (its FullTierGate state is Available).</summary>
        FullService,
        /// <summary>The host runs a Full DEMO mint (DemoLicence): never labelled as a customer licence (INV-B3).</summary>
        FullDemoService,
    }

    /// <summary>How the lock file answered the desktop's probe.</summary>
    internal enum LockProbe
    {
        /// <summary>A sharing violation: a live process holds the lock open for writing.</summary>
        Held,
        /// <summary>Opened: nobody holds it.</summary>
        Free,
        Missing,
        /// <summary>Access denied or any other failure: we cannot tell, so we run.</summary>
        Unverifiable,
    }

    /// <summary>The result of one probe. <see cref="Lease"/> is set whenever the lease parsed, so a banner can name the
    /// service's build even when the verdict is not <see cref="LeaseVerdict.Verified"/>. <see cref="AtUtc"/> is the clock
    /// the probe read; per-twin freshness (S2-1) is judged at that instant, so one status gives one answer per twin.
    /// Verified means the lease is TRUSTED (a live holder of this install and build); whether a twin defers also needs that
    /// twin's own live tick (<see cref="TwinLive"/>).</summary>
    internal sealed record HostLeaseStatus(LeaseVerdict Verdict, HostEngineLease? Lease, string Reason, DateTime? AtUtc = null)
    {
        internal bool Defers => Verdict == LeaseVerdict.Verified;

        /// <summary>S2-1: is this twin's own tick in the host fresh at <see cref="AtUtc"/>?</summary>
        internal bool TwinLive(string twin) => HostRole.TwinTick(Lease, twin, AtUtc ?? DateTime.UtcNow) == LeaseVerdict.Verified;
    }

    /// <summary>Everything <see cref="HostRole.Evaluate"/> reads, so T1 (HostRoleTests) drives every row without a host.</summary>
    internal sealed record LeaseProbeInputs(
        string ConfigDir,
        string? OwnExePath,
        int OwnPid,
        int OwnBuild,
        DateTime NowUtc,
        Func<string, LockProbe> ProbeLock,
        Func<string?> ScmImagePath);

    /// <summary>
    /// THE ONE DECISION (lane desktop-defers-to-service, INV-DS4): may this process run a background engine that reaches a
    /// server, or does this install's headless host already run it?
    ///
    /// <para><b>The invariants, stated here because this is where the next narrow change lands.</b>
    /// INV-DS1: at most one process runs the TWIN SET (<see cref="TwinSet"/>: the gated types the headless host also starts)
    /// while a verified headless host of THIS install is alive. The Sessions pre-warm is not in it and keeps running in the
    /// desktop; the CodeHotspots cache joined it in lane bundle-hotspots-collector (2026-10-26), when the headless host began
    /// to start it. INV-DS2: while the host holds a verified lease, a desktop tick of twin T returns before it
    /// reaches a server ONLY while T's OWN live tick in the host is fresh (S2-1: now - stamp(T) is at most 3 x T's base
    /// tick, never less than three heartbeats); it resumes at its next tick when the lease lapses or T's stamp goes stale
    /// (the alert engine rehydrating from the shared store first). A twin the host stopped, faulted or never switched on
    /// stops stamping, so the desktop runs THAT twin and keeps deferring the others. INV-DS3, fail toward watching: defer ONLY on a positively verified
    /// lease; missing, corrupt, stale, foreign-install, own-pid, unverifiable or build-mismatched means RUN. A
    /// severity-lowering state is a privilege. INV-DS4: this is the one function; <see cref="AlertEngineGate"/> folds it into
    /// every gate call, and the headless host never defers. INV-DS5: a page whose data comes from a deferred engine reads
    /// the shared store or shows the one notice (Components/Shared/LiveDataOffNotice.razor).</para>
    ///
    /// <para><b>Liveness never uses a process handle</b> (F4: OpenProcess on the service is denied to a non-elevated
    /// desktop). The host holds <c>Config\host-engine.lock</c> open for writing, sharing read, for its whole life; the
    /// desktop opens it for reading, sharing read, and a sharing violation means a live holder. The lease pid is
    /// diagnostic only. Same install = the lease's exe path equals this process's exe path, and for a Windows service the
    /// SCM ImagePath must agree where it can be read.</para>
    ///
    /// <para>Guards, by real name: HostRoleTests (T1, the decision table, one row per twin stale), HostEngineLeaseTests (T3,
    /// the host side), DesktopDefersCensusTests (the twin set from IL, the hook on every twin type, the gate overloads
    /// reach this function, every twin tick names its own type, every twin type stamps its live tick after its gate
    /// (EveryTwinType_stampsItsLiveTickAfterItsGate), every engine-start site depends on the decision, the lease order in
    /// the host), DesktopDefersHandBackTests (T4/T4b and the A1 toasts), DesktopDefersRenderTests (T5, and T5b: the notice
    /// follows <see cref="StateChanged"/>),
    /// CommunityBackgroundQueryCensusTests and NotifyPolicyCensusTests (item 7: the gate precedes the first reaching call).</para>
    /// </summary>
    internal static class HostRole
    {
        internal const string LeaseFileName = "host-engine-lease.json";
        internal const string LockFileName = "host-engine.lock";
        internal const string ServiceName = "SQLTriage";

        /// <summary>R5: support only, never a setting. When set to 1 the desktop runs its engines beside the service and
        /// says so loudly in its log.</summary>
        internal const string OverrideVariable = "SQLTRIAGE_DESKTOP_RUNS_ENGINES_BESIDE_SERVICE";

        /// <summary>Round A3-5 (row A3-5-L1): while a live host holds the lock and its lease name is missing,
        /// <see cref="Evaluate"/> opens the lease again this many more times, <see cref="LeaseMissingRetryDelayMs"/> apart:
        /// 25 x 50 ms = 1,250 ms, twice the longest gap measured beside a rename writer (598 ms).</summary>
        internal const int LeaseMissingRetries = 25;
        internal const int LeaseMissingRetryDelayMs = 50;

        /// <summary>The lease may claim a tick up to this far in the future (clock read jitter between processes).</summary>
        internal static readonly TimeSpan FutureTolerance = TimeSpan.FromSeconds(60);

        /// <summary>Engines-live (F1, per twin since S2-1): a twin's last live tick is at most this many of ITS base ticks old.</summary>
        internal const int StaleAfterTicks = 3;

        /// <summary>S2-1: the stale window is never shorter than three heartbeats, so a lease rewritten every
        /// <see cref="HostEngineLeaseWriter.HeartbeatEvery"/> cannot read as stale between two writes for a fast twin.</summary>
        internal static readonly TimeSpan MinStaleWindow = TimeSpan.FromTicks(HostEngineLeaseWriter.HeartbeatEvery.Ticks * StaleAfterTicks);

        /// <summary>
        /// THE TWIN SET (F2): the gated types the headless host ALSO starts (twin-table rows 1-9, and row 10, the
        /// CodeHotspots cache, since lane bundle-hotspots-collector). The host publishes it in the lease as hostRuns, and
        /// the desktop defers a type only when the lease names it. NOT hand-trusted:
        /// DesktopDefersCensusTests.TwinSet_isGatedIntersectHostStarted computes Gated ∩ (types reached from
        /// WindowsServiceHost.InitializeBackgroundServices) from the IL and requires this set to equal it.
        /// </summary>
        internal static readonly IReadOnlyCollection<string> TwinSet = new HashSet<string>(StringComparer.Ordinal)
        {
            "SQLTriage.Data.Services.AlertEvaluationService",
            "SQLTriage.Data.Services.AlertBaselineService",
            "SQLTriage.Data.Services.HealthMetricsCollectorService",
            "SQLTriage.Data.Services.ResourceHistoryCollectorService",
            "SQLTriage.Data.Services.OwnImpactCollectorService",
            "SQLTriage.Data.Services.BlockingForensicsService",
            "SQLTriage.Data.Services.ConnectionHealthService",
            "SQLTriage.Data.Services.WaitStatsService",
            "SQLTriage.Data.Services.MetricHistoryCollectorService",
            "SQLTriage.Data.Services.CodeHotspotsCacheService",
            "SQLTriage.Data.Services.ScheduledTaskEngine",
            "SQLTriage.Data.Services.Capacity.ConsolidationCollector",
            "SQLTriage.Data.Services.MissingIndexSnapshotCollector",
        };

        // S2-3: name the host truthfully. Every line a desktop shows about the host reads its kind from the lease.

        /// <summary>"the SQLTriage service" for kind=service (and when unknown), "a SQLTriage server console (--server)" for
        /// kind=server.</summary>
        internal static string HostName(string? hostKind)
            => hostKind == HostEngineLease.KindServer ? "a SQLTriage server console (--server)" : "the SQLTriage service";

        /// <summary>The short second mention: "the service" or "the server console".</summary>
        internal static string HostShortName(string? hostKind)
            => hostKind == HostEngineLease.KindServer ? "the server console" : "the service";

        internal static string Capitalised(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

        /// <summary>The refusal a desktop control shows when the host owns the engine it would start or run.</summary>
        internal static string HostOwnsMonitoring(HostEngineLease? lease)
            => Capitalised(HostName(lease?.HostKind)) + " on this computer runs monitoring for this install, so this window does not start or run it. "
               + "It takes over by itself if " + HostShortName(lease?.HostKind) + " stops.";

        /// <summary><see cref="HostOwnsMonitoring(HostEngineLease?)"/> for the host this window sees now.</summary>
        internal static string HostOwnsMonitoring() => HostOwnsMonitoring(Status().Lease);

        /// <summary>F7: acknowledgement is the host's while it runs monitoring (its engine keeps suppression in memory).</summary>
        internal static string HostOwnsAcknowledgement(HostEngineLease? lease)
            => Capitalised(HostName(lease?.HostKind)) + " owns acknowledgement while it runs monitoring.";

        /// <summary><see cref="HostOwnsAcknowledgement(HostEngineLease?)"/> for the host this window sees now.</summary>
        internal static string HostOwnsAcknowledgement() => HostOwnsAcknowledgement(Status().Lease);

        private static volatile bool _headless;
        private static string? _headlessKind;

        /// <summary>Called first by the headless host (WindowsServiceHost.RunServer). From then on this process never defers.</summary>
        internal static void MarkHeadlessHost(string hostKind)
        {
            _headlessKind = hostKind;
            _headless = true;
        }

        internal static bool IsHeadlessHost => _headless;
        internal static string? HeadlessKind => _headlessKind;

        /// <summary>Test seam: a status for THIS async flow only (AsyncLocal), so a test that defers its own engine never
        /// defers another test's engine running in parallel. Production never sets it.</summary>
        internal static readonly AsyncLocal<HostLeaseStatus?> StatusForTests = new();

        /// <summary>Test seam: the build switch <see cref="DecideBorrow"/> reads, for THIS async flow only (AsyncLocal, like
        /// <see cref="StatusForTests"/>). Null in every shipped composition, so <see cref="BuildModules.Community"/> decides.
        /// A test of the Full-build borrow sets it to false so it holds on the community test axis too.</summary>
        internal static readonly AsyncLocal<bool?> CommunityBuildForTests = new();

        /// <summary>
        /// THE DECISION. True = run. The headless host always runs. A caller outside the twin set always runs (F2). A twin
        /// type defers only when the probe verified the lease AND that twin's own live tick in the host is fresh (S2-1) AND
        /// the lease's hostRuns names that type.
        /// </summary>
        internal static bool ShouldRunBackgroundEngines(Type caller) => Decide(caller, _headless, Status);

        /// <summary>The decision with its inputs passed in (T1 drives the headless row through it without marking the
        /// test process headless).</summary>
        internal static bool Decide(Type caller, bool headless, Func<HostLeaseStatus> status)
        {
            if (headless) return true;   // INV-DS4: the service never defers, not even to itself
            var name = caller.FullName;
            if (name == null || !TwinSet.Contains(name)) return true;   // F2: a type outside the twin set (the Sessions pre-warm) keeps running in the desktop
            return DecideTwin(name, status());
        }

        /// <summary>The per-twin half of <see cref="Decide"/>, for a twin-set name. True = run.</summary>
        internal static bool DecideTwin(string name, HostLeaseStatus s)
        {
            if (!s.Defers) return true;   // INV-DS3: only a verified lease defers
            if (!s.TwinLive(name)) return true;   // S2-1: membership alone never defers; THIS twin's own tick must be fresh
            var runs = s.Lease?.HostRuns;
            return runs == null || !runs.Contains(name, StringComparer.Ordinal);
        }

        // S2-1: every twin's own live tick.

        private static readonly ConcurrentDictionary<string, TwinLiveTick> LiveTicks = new(StringComparer.Ordinal);

        /// <summary>
        /// S2-1, THE ONE STAMP: a twin engine calls this from its tick right after its gate passed and its own on/off
        /// switch allowed the tick (the AES pattern). It records the engine's type, the time and its own base tick. In the
        /// headless host the lease heartbeat publishes these (<see cref="LiveTicksSnapshot"/>); in a desktop nobody reads
        /// them. Census: DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate (every twin type calls this
        /// after its gate, and no other type calls it).
        /// </summary>
        internal static void StampLiveTick(IDeferrableEngine engine)
        {
            var name = engine.GetType().FullName;
            if (name == null) return;
            var seconds = (int)Math.Ceiling(engine.LiveTickInterval.TotalSeconds);
            LiveTicks[name] = new TwinLiveTick { LastLiveTickUtc = DateTime.UtcNow, TickSeconds = seconds };
        }

        /// <summary>A copy of this process's stamps (the host's heartbeat reads it).</summary>
        internal static IReadOnlyDictionary<string, TwinLiveTick> LiveTicksSnapshot()
            => LiveTicks.ToDictionary(kv => kv.Key, kv => new TwinLiveTick { LastLiveTickUtc = kv.Value.LastLiveTickUtc, TickSeconds = kv.Value.TickSeconds },
                                      StringComparer.Ordinal);

        /// <summary>
        /// S2-1, per twin: <see cref="LeaseVerdict.Verified"/> when the lease carries a stamp for <paramref name="twin"/> no
        /// older than 3 x its own base tick (never less than <see cref="MinStaleWindow"/>) and not in the future;
        /// <see cref="LeaseVerdict.EngineStopped"/> when there is no stamp; <see cref="LeaseVerdict.TickStale"/> or
        /// <see cref="LeaseVerdict.TickInFuture"/> otherwise.
        /// </summary>
        internal static LeaseVerdict TwinTick(HostEngineLease? lease, string twin, DateTime nowUtc)
        {
            if (lease?.LiveTicks == null || !lease.LiveTicks.TryGetValue(twin, out var t) || t == null) return LeaseVerdict.EngineStopped;
            var tick = DateTime.SpecifyKind(t.LastLiveTickUtc, DateTimeKind.Utc);
            if (tick - nowUtc > FutureTolerance) return LeaseVerdict.TickInFuture;
            var window = TimeSpan.FromSeconds((double)Math.Clamp(t.TickSeconds, 5, 86_400) * StaleAfterTicks);
            if (window < MinStaleWindow) window = MinStaleWindow;
            return nowUtc - tick > window ? LeaseVerdict.TickStale : LeaseVerdict.Verified;
        }

        // S2-2: ONE change source for everything a page shows about the host.

        /// <summary>
        /// S2-2: raised when what this window should show about the host changes (the verdict, the host, or the set of twins
        /// deferred to it). Raised by <see cref="Status"/> when a fresh probe differs from the last one, never on the first
        /// probe of the process. A handler runs on the probing thread: a component re-renders through
        /// InvokeAsync(StateHasChanged) and unsubscribes when disposed. Subscriber: Components/Shared/LiveDataOffNotice.razor
        /// (the deferred line and the F12 mismatch line). Guard: DesktopDefersRenderTests (T5b).
        /// </summary>
        internal static event Action? StateChanged;

        /// <summary>Calls every <see cref="StateChanged"/> handler; one that throws does not stop the others.</summary>
        internal static void RaiseStateChanged()
        {
            var handlers = StateChanged;
            if (handlers == null) return;
            foreach (var h in handlers.GetInvocationList())
            {
                try { ((Action)h)(); }
                catch (Exception ex) { Log.Debug(ex, "[HOST-ROLE] A host-state subscriber failed"); }
            }
        }

        /// <summary>The twins this status defers, in name order.</summary>
        internal static IReadOnlyList<string> DeferredTwins(HostLeaseStatus s)
            => TwinSet.Where(n => !DecideTwin(n, s)).OrderBy(n => n, StringComparer.Ordinal).ToList();

        /// <summary>What a page shows depends on exactly this: the verdict, the host's identity, the deferred set and (lane
        /// desktop-borrows-service-licence-tier, H2, fix round 1 W4-W6) the label a Free window would borrow from a verified
        /// host, i.e. <see cref="DecideBorrow"/> itself, so EVERY input of that label (the lease's tier, its state, and whether
        /// its heartbeat is fresh) changes the signature, <see cref="StateChanged"/> fires and the borrowed labels follow it,
        /// a hung host included. Rows W4-W6: BorrowedLicenceTests.</summary>
        internal static string Signature(HostLeaseStatus s)
            => s.Verdict + "|" + s.Lease?.HostKind + "|" + s.Lease?.Pid + "|" + s.Lease?.Build + "|" + string.Join(",", DeferredTwins(s))
               + (s.Verdict == LeaseVerdict.Verified ? "|" + DecideBorrow(s, Licensing.FullTierState.FreeTier) : "");

        // Lane desktop-borrows-service-licence-tier (Adrian 2026-10-09, option 3): beside a VERIFIED host the window SHOWS
        // the host's tier; its own audits, gates, seats and exports stay on its own licence.
        //
        // INV-B1 (boundary): the host's licence state reaches DISPLAY ONLY. The three members below, and Signature above (which reads
        // them only through DecideBorrow and hands its result to no one but Status), are the only readers of
        // HostEngineLease.LicenceState, and they yield a ServiceTier, a type nothing that decides accepts.
        // BorrowedLicenceReaderCensusTests enumerates every caller of these members and every reader of the lease's
        // LicenceState/LicenceTier from the IL and requires the set to sit inside its allow-list of display members.
        // INV-B4 (trust): a borrow exists only on a Verified status with a fresh heartbeat. INV-B5: no own-licence answer
        // changes. Shape rows S1-S13: BorrowedLicenceTests.

        /// <summary>The host's licence as a label, from the lease alone: <see cref="ServiceTier.FullService"/> for state
        /// "Available", <see cref="ServiceTier.FullDemoService"/> for "DemoLicence", and only when the lease's tier is
        /// "Full" too (S12). The state parses by EXACT ordinal match against the <see cref="Licensing.FullTierState"/>
        /// names, never Enum.TryParse, which accepts "3" and case variants (S6). Null for everything else.</summary>
        internal static ServiceTier? ServiceTierOf(HostEngineLease? lease)
        {
            if (lease == null) return null;
            if (!string.Equals(lease.LicenceTier, nameof(Licensing.Tier.Full), StringComparison.Ordinal)) return null;
            var state = lease.LicenceState;
            if (state == null || !Enum.GetNames<Licensing.FullTierState>().Contains(state, StringComparer.Ordinal)) return null;
            return Enum.Parse<Licensing.FullTierState>(state) switch
            {
                Licensing.FullTierState.Available => ServiceTier.FullService,
                Licensing.FullTierState.DemoLicence => ServiceTier.FullDemoService,
                _ => null,
            };
        }

        /// <summary>
        /// THE BORROW, pure (shape table S1-S12). A Free window (<paramref name="own"/> exactly FreeTier: a window with no
        /// bundle keeps its own error labels, H3, and a window with its own Full or demo licence keeps its own) beside a
        /// <see cref="LeaseVerdict.Verified"/> host whose heartbeat is fresh (no older than <see cref="MinStaleWindow"/>,
        /// no further ahead than <see cref="FutureTolerance"/>, M2) gets the host's <see cref="ServiceTierOf"/>. Every other
        /// input: null, the window's own labels.
        /// </summary>
        /// <remarks>The Community build borrows NOTHING (lane bundle-community-public-download A3, orchestrator ruling): it
        /// ignores every Full licence, the host service's included, so it shows no borrowed label (display only).
        /// The build decides through <see cref="BuildModules.Community"/>; <see cref="CommunityBuildForTests"/> is the test
        /// seam. Held by BorrowedLicenceTests.S0_TheCommunityBuild_borrowsNothing.</remarks>
        internal static ServiceTier? DecideBorrow(HostLeaseStatus status, Licensing.FullTierState own)
        {
            if (CommunityBuildForTests.Value ?? BuildModules.Community) return null;
            if (own != Licensing.FullTierState.FreeTier) return null;
            if (status.Verdict != LeaseVerdict.Verified) return null;
            var lease = status.Lease;
            if (lease == null) return null;
            if (!BeatFresh(status)) return null;
            return ServiceTierOf(lease);
        }

        /// <summary>M2/S11: the lease's heartbeat is no older than <see cref="MinStaleWindow"/> and no further ahead than
        /// <see cref="FutureTolerance"/> at the status's own time. The ONE freshness test of the borrow; <see cref="Signature"/>
        /// sees it through <see cref="DecideBorrow"/> (W4).</summary>
        internal static bool BeatFresh(HostLeaseStatus status)
        {
            if (status.Lease == null) return false;
            var now = status.AtUtc ?? DateTime.UtcNow;
            var beat = DateTime.SpecifyKind(status.Lease.HeartbeatUtc, DateTimeKind.Utc);
            return now - beat <= MinStaleWindow && beat - now <= FutureTolerance;
        }

        /// <summary>The borrow for the host this window sees now (<see cref="Status"/>), with that same status's host kind,
        /// so the label names the host the tier came from. Display members only (BorrowedLicenceReaderCensusTests).</summary>
        internal static ServiceTier? BorrowedServiceTier(Licensing.FullTierState own, out string? hostKind)
        {
            var s = Status();
            hostKind = s.Lease?.HostKind;
            return DecideBorrow(s, own);
        }

        /// <summary>For a page control that would start or run an engine: true when the service owns it now.</summary>
        internal static bool DefersToHost<TEngine>() where TEngine : class
            => !ShouldRunBackgroundEngines(typeof(TEngine));

        private static readonly object CacheLock = new();
        private static HostLeaseStatus? _cached;
        private static DateTime _cachedAtUtc;
        private static string? _lastSignature;
        private static int _overrideLogged;
        internal static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);

        /// <summary>The probe, cached for <see cref="CacheFor"/> (every gated tick calls it). Logs each change of verdict once.</summary>
        internal static HostLeaseStatus Status()
        {
            var seam = StatusForTests.Value;
            if (seam != null) return seam;
            if (_headless) return new HostLeaseStatus(LeaseVerdict.Headless, null, "this process is the headless host");
            if (Environment.GetEnvironmentVariable(OverrideVariable) == "1")
            {
                if (Interlocked.Exchange(ref _overrideLogged, 1) == 0)
                    Log.Warning("[HOST-ROLE] SUPPORT OVERRIDE {Variable}=1 is set: this window runs every monitoring engine even when "
                        + "the SQLTriage service of this install is running them. Servers are queried twice and alerts can be sent twice. "
                        + "Remove the variable when support is done.", OverrideVariable);
                return new HostLeaseStatus(LeaseVerdict.Override, null, "support override set");
            }

            HostLeaseStatus s;
            var changed = false;
            lock (CacheLock)
            {
                var now = DateTime.UtcNow;
                if (_cached != null && now - _cachedAtUtc < CacheFor) return _cached;
                try { s = Evaluate(RealInputs(now)); }
                catch (Exception ex) { s = new HostLeaseStatus(LeaseVerdict.Unverifiable, null, "probe failed: " + ex.GetType().Name, now); }
                _cached = s;
                _cachedAtUtc = now;
                var sig = Signature(s);
                if (_lastSignature != sig)
                {
                    var first = _lastSignature == null;
                    _lastSignature = sig;
                    changed = !first;   // S2-2: the first probe sets the baseline; a page rendered then already read it
                    var deferred = DeferredTwins(s);
                    if (deferred.Count > 0)
                        Log.Information("[HOST-ROLE] {Host} of this install (pid {Pid}, build {Build}) runs {Deferred}: this window stands "
                            + "those engines down and runs each one again when its live tick in the host stops. This window runs {Running}",
                            Capitalised(HostName(s.Lease?.HostKind)), s.Lease?.Pid, s.Lease?.Build, ShortNames(deferred),
                            ShortNames(TwinSet.Except(deferred).OrderBy(n => n, StringComparer.Ordinal)));
                    else if (s.Verdict == LeaseVerdict.BuildMismatch)
                        Log.Warning("[HOST-ROLE] {Reason}: both are watching", s.Reason);
                    else if (s.Verdict == LeaseVerdict.Verified)
                        Log.Information("[HOST-ROLE] {Host} of this install holds a trusted lease but none of its engines is live; this window runs its engines",
                            Capitalised(HostName(s.Lease?.HostKind)));
                    else if (!first || s.Verdict != LeaseVerdict.NoLease)
                        Log.Information("[HOST-ROLE] This window runs its background engines ({Verdict}: {Reason})", s.Verdict, s.Reason);
                }
            }
            if (changed) RaiseStateChanged();
            return s;
        }

        private static string ShortNames(IEnumerable<string> names)
        {
            var list = names.Select(n => n.Substring(n.LastIndexOf('.') + 1)).ToList();
            return list.Count == 0 ? "nothing" : string.Join(", ", list);
        }

        /// <summary>
        /// The verification, pure (T1 drives every row). Order matters only for the reason it reports: every failing check
        /// returns a non-Verified verdict, and Verified is reached only past all of them.
        ///
        /// <para><b>INVARIANT (L), round A3-5, row A3-5-L1: while a live host holds its lease, this read never returns NoLease,
        /// and never returns Unverifiable because of the host's own write.</b> Both verdicts run this window's engines beside
        /// the host. THE READ: the lease is opened sharing read, write and delete (<see cref="ReadLeaseText"/>), so the
        /// host's rename over it never meets a sharing violation from this side, and there is NO File.Exists test (it answers
        /// false for any error, which would turn "cannot tell" into NoLease). THE WAIT: a name that is missing is NoLease at
        /// once unless a live host holds the lock (<see cref="LockProbe.Held"/>). No live host is the usual case of a
        /// window with no service, and <see cref="Status"/> calls this inside its cache lock, so a wait there would hold
        /// every gated tick and every page. With the lock Held the lease is opened again every
        /// <see cref="LeaseMissingRetryDelayMs"/> ms, at most <see cref="LeaseMissingRetries"/> more times (1,250 ms): the
        /// host writes by rename, which leaves the name absent rarely and briefly (measured: longest 598 ms). RESIDUAL: a gap
        /// longer than 1,250 ms, never measured, still reads NoLease. Any other failure of the open stays Unverifiable.
        /// Guards: HostRoleTests (ALiveHostsLease_missingForTheWholeWait_isNoLease_afterTheWait,
        /// ALiveHostsLease_missingAtTheFirstOpen_isReadOnceItIsThere, NoLiveHost_andNoLease_isNoLeaseAtOnce),
        /// A3FixLeaseRaceTests; the sleep under the cache lock has its row in
        /// TransientHandleReplaceMoveCensusTests.BoundedLockHolds.</para>
        /// </summary>
        internal static HostLeaseStatus Evaluate(LeaseProbeInputs p)
        {
            var leasePath = Path.Combine(p.ConfigDir, LeaseFileName);
            string json;
            try
            {
                var text = ReadLeaseText(leasePath);
                if (text == null && p.ProbeLock(Path.Combine(p.ConfigDir, LockFileName)) == LockProbe.Held)   // Evaluate: wait only for a LIVE host's lease
                {
                    for (var again = 0; text == null && again < LeaseMissingRetries; again++)   // Evaluate: the wait for a live host's missing lease
                    {
                        Thread.Sleep(LeaseMissingRetryDelayMs);
                        text = ReadLeaseText(leasePath);
                    }
                }
                if (text == null) return new HostLeaseStatus(LeaseVerdict.NoLease, null, "no lease");
                json = text;
            }
            catch (Exception ex) { return new HostLeaseStatus(LeaseVerdict.Unverifiable, null, "lease unreadable: " + ex.GetType().Name); }

            HostEngineLease? lease;
            try { lease = JsonSerializer.Deserialize<HostEngineLease>(json); }
            catch (Exception) { return new HostLeaseStatus(LeaseVerdict.Corrupt, null, "lease is not valid JSON"); }
            if (lease == null || lease.SchemaVersion != HostEngineLease.CurrentSchema || string.IsNullOrWhiteSpace(lease.ExePath))
                return new HostLeaseStatus(LeaseVerdict.Corrupt, lease, "lease is incomplete");

            if (lease.HostKind is not (HostEngineLease.KindService or HostEngineLease.KindServer))
                return new HostLeaseStatus(LeaseVerdict.BadHostKind, lease, "lease host kind is '" + lease.HostKind + "'");
            if (lease.Pid == p.OwnPid)
                return new HostLeaseStatus(LeaseVerdict.OwnPid, lease, "lease names this process");
            if (!SamePath(lease.ExePath, p.OwnExePath))
                return new HostLeaseStatus(LeaseVerdict.ForeignInstall, lease, "lease is for another install (" + lease.ExePath + ")");
            if (lease.HostKind == HostEngineLease.KindService)
            {
                var scmExe = ExeFromImagePath(p.ScmImagePath());
                if (scmExe != null && !SamePath(scmExe, p.OwnExePath))
                    return new HostLeaseStatus(LeaseVerdict.ForeignInstall, lease, "the SQLTriage service is registered for another install (" + scmExe + ")");
            }

            switch (p.ProbeLock(Path.Combine(p.ConfigDir, LockFileName)))
            {
                case LockProbe.Held: break;
                case LockProbe.Unverifiable:
                    return new HostLeaseStatus(LeaseVerdict.Unverifiable, lease, "the host lock could not be probed");
                default:
                    return new HostLeaseStatus(LeaseVerdict.NotHeld, lease, "no live process holds the host lock");
            }

            // S2-1: engine liveness is not judged here for the alert engine alone any more. It is judged PER TWIN at p.NowUtc
            // by TwinTick (through HostLeaseStatus.TwinLive in DecideTwin), so a twin the host stopped runs here while its
            // live siblings stay deferred.

            // F12 (ruled): a build mismatch does NOT defer. Fail toward watching; the banner names both builds.
            if (lease.Build != p.OwnBuild || p.OwnBuild <= 0)
                return new HostLeaseStatus(LeaseVerdict.BuildMismatch, lease,
                    $"{HostShortName(lease.HostKind)} is build {lease.Build}, this window is build {p.OwnBuild}", p.NowUtc);

            return new HostLeaseStatus(LeaseVerdict.Verified, lease, "verified", p.NowUtc);
        }

        /// <summary>
        /// Rows S8/S9 (lane bundle-history-stores-honest, fix round 1, F4): is a host of THIS install live now? True when
        /// <see cref="Evaluate"/> got past the lock probe, so a live process holds the host lock and the lease names this
        /// install: <see cref="LeaseVerdict.Verified"/>, or <see cref="LeaseVerdict.BuildMismatch"/> (a host of another
        /// build still writes this install's stores). Row S8b (fix round 2, GR2, ruled fail-safe): <see cref="LeaseVerdict.Unverifiable"/>
        /// counts as live too. A lease of this install whose host lock cannot be probed (access denied across accounts) may
        /// still have a live service writing these stores; a missed rewrite costs disk until the next start, while a rewrite
        /// under a live service risks its writes failing. (A lease file that exists but cannot be read is Unverifiable as
        /// well, and reads live by the same rule.) No lease, a lease nobody holds (the lease's own staleness rule:
        /// <see cref="LeaseVerdict.NotHeld"/>), another install and every other verdict: false. A READ only: the desktop's
        /// defer DECISION (<see cref="Status"/>, <see cref="Decide"/>) is unchanged and still taken after the container is
        /// built. Pinned by StoreIncrementalFormatTests.S8_a_live_service_of_this_install_leaves_every_store_to_its_own_start
        /// (its Unverifiable row is S8b) and S9_no_live_service_lets_the_desktop_start_rewrite.
        /// </summary>
        internal static bool HostOfThisInstallIsLive(LeaseProbeInputs p)
            => Evaluate(p).Verdict is LeaseVerdict.Verified or LeaseVerdict.BuildMismatch or LeaseVerdict.Unverifiable;

        /// <summary><see cref="HostOfThisInstallIsLive(LeaseProbeInputs)"/> on this process's own lease folder
        /// (<see cref="ConfigDir"/>), read once by the desktop's store-format start step before it rewrites anything
        /// (order pinned by StoreFormatStartOrderCensusTests, row S1; that it reads <see cref="RealInputs"/>, whose folder is
        /// <see cref="ConfigDir"/>, is pinned by StoreFormatStartOrderCensusTests, row GR1). A failed read is false: the step
        /// runs as before.</summary>
        internal static bool HostOfThisInstallIsLiveAtStart()
        {
            try { return HostOfThisInstallIsLive(RealInputs(DateTime.UtcNow)); }
            catch (Exception) { return false; }
        }

        /// <summary>The lease's text, or null when its NAME is missing (the file or its folder is not there). Opened
        /// sharing read, write and delete, so the host's rename over the lease is never refused because this window is
        /// reading it, and this read is never refused because the host is renaming (round A3-5, row A3-5-L1; measured: 0
        /// reader errors in 64,018 reads beside a rename writer, against 1,680 to 2,217 sharing violations per 8 s for a
        /// File.ReadAllText reader). Every other failure is thrown: <see cref="Evaluate"/> answers Unverifiable.</summary>
        private static string? ReadLeaseText(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);   // ReadLeaseText: share everything
                using var reader = new StreamReader(fs);
                return reader.ReadToEnd();
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        /// <summary>F4: open for READ sharing READ. The host holds it for WRITE sharing READ, so a live host makes this a
        /// sharing violation. Never a process handle.</summary>
        internal static LockProbe ProbeLockFile(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return LockProbe.Free;
            }
            catch (FileNotFoundException) { return LockProbe.Missing; }
            catch (DirectoryNotFoundException) { return LockProbe.Missing; }
            catch (UnauthorizedAccessException) { return LockProbe.Unverifiable; }
            catch (IOException ex) when (IsSharingViolation(ex)) { return LockProbe.Held; }
            catch (Exception) { return LockProbe.Unverifiable; }
        }

        internal static bool IsSharingViolation(IOException ex)
        {
            var code = ex.HResult & 0xFFFF;
            return code == 32 || code == 33;   // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        }

        internal static bool SamePath(string? a, string? b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return false; }
        }

        /// <summary>The exe out of an SCM ImagePath ("\"C:\x\SQLTriage.exe\" --service" or unquoted).</summary>
        internal static string? ExeFromImagePath(string? imagePath)
        {
            if (string.IsNullOrWhiteSpace(imagePath)) return null;
            var s = Environment.ExpandEnvironmentVariables(imagePath.Trim());
            if (s.StartsWith('"'))
            {
                var end = s.IndexOf('"', 1);
                return end > 1 ? s.Substring(1, end - 1) : null;
            }
            var exe = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            return exe > 0 ? s.Substring(0, exe + 4) : s;
        }

        internal static string ConfigDir => Path.Combine(AppContext.BaseDirectory, "Config");

        private static readonly Lazy<int> OwnBuildLazy = new(ReadOwnBuild);
        /// <summary>This process's build, read once from Config/version.json at first use (0 when unknown).</summary>
        internal static int OwnBuild => OwnBuildLazy.Value;

        private static int ReadOwnBuild()
        {
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, "Config", "version.json");
                if (!File.Exists(path)) path = Path.Combine(AppContext.BaseDirectory, "config", "version.json");
                if (!File.Exists(path)) return 0;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                return doc.RootElement.TryGetProperty("buildNumber", out var prop) && prop.TryGetInt32(out var n) ? n : 0;
            }
            catch (Exception) { return 0; }
        }

        /// <summary>Readable unelevated (BELIEVE: F4 measured sc qc unelevated on this PC). Null when absent or unreadable.</summary>
        internal static string? ReadScmImagePath()
        {
            try
            {
                if (!OperatingSystem.IsWindows()) return null;
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName);
                return key?.GetValue("ImagePath") as string;
            }
            catch (Exception) { return null; }
        }

        private static LeaseProbeInputs RealInputs(DateTime nowUtc) => new(
            ConfigDir, Environment.ProcessPath, Environment.ProcessId, OwnBuild, nowUtc, ProbeLockFile, ReadScmImagePath);
    }
}
