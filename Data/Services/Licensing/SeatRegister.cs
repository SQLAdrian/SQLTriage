/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;

namespace SQLTriage.Data.Services.Licensing
{
    /// <summary>Current state of a fingerprint in the register.</summary>
    public enum SeatState
    {
        /// <summary>Holds a seat and may contribute to audits and reports.</summary>
        Seated,
        /// <summary>Was seated, then released. Re-claiming it later is free (it costs no swap).</summary>
        Released,
        /// <summary>Claimed, but outside the licence's seat count — recorded, honest, NOT reported.</summary>
        OverAllocated,
    }

    /// <summary>One instance known to the register.</summary>
    public sealed record SeatRow(
        string Fingerprint,
        string DisplayName,
        string Alias,
        DateTime ClaimedUtc,
        DateTime? ReleasedUtc,
        SeatState State);

    /// <summary>The register's headline figures — what the UI banner reads. Local surfaces only:
    /// no portal or off-box consumer (ruled 2026-07-17, see <see cref="SeatRegister"/>).</summary>
    public sealed record SeatSummary(
        bool Unlimited,
        int Seats,              // 0 when unlimited
        int SeatsUsed,
        int SwapsAllowed,
        int SwapsUsed,
        bool Locked,
        string? LockReason,
        IReadOnlyList<SeatRow> Rows,
        string ChainHead);

    /// <summary>Outcome of asking the register to claim/permit something.</summary>
    public sealed record SeatDecision(bool Allowed, string? Reason)
    {
        /// <summary>The names that took a seat because of this release, read from the post-release state
        /// inside the release's own transaction (AC-03). Empty for every other decision.</summary>
        public IReadOnlyList<string> Promoted { get; init; } = Array.Empty<string>();

        /// <summary>The first still-configured name whose fingerprints kept a SEATED fingerprint of the
        /// released name out of the release (FC-03), or null.</summary>
        public string? KeptBy { get; init; }
    }

    /// <summary>Why a free-edition run was refused after the identity probe (INV-U5a-9). None = admitted.</summary>
    public enum SeatRefusal { None, OtherInstance, NameNowAnotherInstance, ReadOnly }

    /// <summary>The run decision (<see cref="ISeatRegister.AdmitProbed"/>).</summary>
    /// <param name="NextHolder">The name of the instance that takes the seat when the refusal's remedy frees it
    /// (an instance this install audited earlier), or null when the next audit takes it (AC-03).</param>
    public sealed record SeatAdmissionResult(bool Admitted, SeatRefusal Refusal, string? SeatedName, string? NextHolder);

    /// <summary>
    /// The result of filtering a server set down to seated instances. Carries the EXCLUDED set so
    /// every surface can render an honest banner instead of silently dropping servers.
    /// </summary>
    public sealed record SeatFilter(IReadOnlyList<string> Seated, IReadOnlyList<string> Excluded, string? NoticeOverride = null)
    {
        /// <summary>True when nothing was dropped — the common (licensed / unlimited) path.</summary>
        public bool IsComplete => Excluded.Count == 0;

        /// <summary>
        /// The honest banner text, or null when nothing was excluded. Non-blaming, states the number
        /// and the reason. Callers render this verbatim; never a silent drop.
        /// </summary>
        public string? ExclusionNotice => Excluded.Count == 0
            ? null
            : NoticeOverride ?? (Excluded.Count == 1
                ? $"1 instance excluded: not covered by your licence ({Excluded[0]})."
                : $"{Excluded.Count} instances excluded: not covered by your licence " +
                  $"({string.Join(", ", Excluded.Take(5))}{(Excluded.Count > 5 ? ", …" : "")}).");

        /// <summary>
        /// Stage 2 (lane bundle-licence-seats): the reported instances a deciding v2 lease does NOT list
        /// (ISeatRegister.Coverage == NotCovered). A FLAG only: they are in <see cref="Seated"/> and stay in the report.
        /// </summary>
        public IReadOnlyList<string> NotCovered { get; init; } = Array.Empty<string>();

        public string? CoverageFlagNotice => NotCovered.Count == 0
            ? null
            : $"{string.Join(", ", NotCovered)}: {SQLTriage.Data.Services.Editions.EditionCopy.NotCoveredByLicence}";
    }

    /// <summary>
    /// list says about one instance. A FLAG, never a refusal (D1 / INV-U5a-10 kept).
    /// </summary>
    public enum SeatCoverage
    {
        /// <summary>The probed fingerprint is on the deciding v2 lease's list.</summary>
        Covered,
        /// <summary>The probed fingerprint is NOT on the list: shown with EditionCopy.NotCoveredByLicence; still monitored and audited.</summary>
        NotCovered,
        /// <summary>No list binds this install: a v1 lease, a bundle with no lease requirement, or the free edition. Never flagged.</summary>
        NotBound,
        /// <summary>The name has no probed fingerprint yet: never flagged on a name alone (INV-U5a-9).</summary>
        Unknown,
    }

    public interface ISeatRegister
    {
        /// <summary>Synchronous read: may this instance contribute to reports? Unlimited (the free edition since lane
        /// bundle-community-public-download A7, or a paid licence with no seat number) answers true at once. Otherwise it
        /// checks the store's version first (one SQLite SELECT on a fresh connection, INV-U5a-13).</summary>
        bool IsSeated(string instanceName);

        /// <summary>
        /// Display only. False only for a name
        /// identified as an instance outside the allocation; an unidentified name is not known to be outside it, and the run
        /// gate identifies it. Never an admission input (INV-U5a-9).
        /// </summary>
        bool MayCollect(string instanceName);

        /// <summary>
        /// M2 (lane bundle-licence-seats; Adrian 2026-10-16 (a): enforce): THE MONITORING GATE, the one seat rule every
        /// surface that WORKS on registered servers (alert evaluation, live dashboards, the selector, page queries,
        /// background collectors and scheduled engines) asks, through ServerConnectionManager.GetWorkableServers and the
        /// filtered GetConnections / GetEnabledConnections / GetEnabledServerNames / GetConnection. It is NOT a run decision:
        /// audits, Full Diagnostics and Assessment still decide from a probed fingerprint in SeatRunGate (INV-U5a-9),
        /// unchanged. No probe, no claim, and it starts nothing by name; but it re-reads the store's version, and a reload after
        /// another process wrote can start the read-only window for an over-allocated seat and raise SeatsChanged (PROVED
        /// 2026-11-10, lane desktop-borrows-service-licence-tier gate-r2 G2-2; this line said "no read-only-window start").
        /// <para>Every edition: every name (lane bundle-community-public-download A7: the free edition works on every
        /// registered server, no longer only the first; a paid licence always did). Guards: FreeEditionUnlimitedTests,
        /// ServerEnumerationCensusTests.</para>
        /// </summary>
        IReadOnlySet<string> WorkableOf(IReadOnlyList<string> enabledServersInOrder) =>
            new HashSet<string>((enabledServersInOrder ?? Array.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)),
                StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Stage 2 (lane bundle-licence-seats): THE coverage rule. Every surface that shows the "not covered" flag asks it
        /// (the Servers page, the report note through <see cref="Filter"/>). It starts nothing by name and is never a refusal, but it
        /// re-reads the store's version like <see cref="WorkableOf"/>, and a reload after another process wrote the store can
        /// clear or start the read-only window and raise SeatsChanged (lane desktop-borrows-service-licence-tier gate-r3). A paid install
        /// keeps monitoring and auditing a NotCovered instance (D1 / INV-U5a-10; Adrian Q2: copying an install still works).
        /// Default NotBound for test doubles. Guard: LicenceCoverageTests.
        /// </summary>
        SeatCoverage Coverage(string serverName) => SeatCoverage.NotBound;

        /// <summary>One name through <see cref="WorkableOf"/> (the same rule; never a second copy of it).</summary>
        bool MayMonitor(string serverName, IReadOnlyList<string> enabledServersInOrder) =>
            !string.IsNullOrWhiteSpace(serverName) && WorkableOf(enabledServersInOrder).Contains(serverName);

        /// The run decision, made from a PROBED fingerprint, never from the name (INV-U5a-9). The edition is read HERE,
        /// under the register lock and after the probe (AC-14). Paid: the 6c827575 capture, always admitted (INV-U5a-10).
        /// Free: admitted only for the seated instance or into a free seat. The decision runs in one BEGIN IMMEDIATE
        /// transaction on the shared store that re-reads the store's version first (INV-U5a-13), so it holds ACROSS
        /// processes: two processes cannot both take the last seat, and a release another process made is seen. Throws on
        /// a busy or faulted store; the caller decides by edition. Guards:
        /// SeatRegisterCrossProcessTests.Two_registers_admit_concurrently_and_take_the_last_seat_once,
        /// SeatRegisterCrossProcessTests.Release_in_one_register_is_seen_by_the_others_next_decision,
        /// SeatRegisterCommunityCapTests.Alias_of_the_seated_instance_is_admitted.
        SeatAdmissionResult AdmitProbed(InstanceFingerprint fingerprint, string instanceName);

        /// <summary>Filters a server set to seated instances, reporting what was excluded.</summary>
        SeatFilter Filter(IEnumerable<string> instanceNames);

        /// <summary>Headline figures for the local UI. Not published off the box.</summary>
        SeatSummary Status();

        /// <summary>
        /// Records a successful fingerprint probe and claims a seat if this is the first sighting.
        /// Idempotent: re-probing a seated instance spends nothing and normally writes nothing (the
        /// one exception is an alias change, which appends a rename record so the name→fingerprint
        /// join survives a restart — it moves no seat and costs no swap).
        /// </summary>
        SeatDecision ClaimOnProbe(InstanceFingerprint fingerprint, string instanceName);

        /// <summary>Releases a seated fingerprint (frees the seat; the swap is charged on the NEXT new claim).</summary>
        SeatDecision Release(string fingerprint);

        /// <summary>
        /// Releases the seat held by an instance NAME (a split server string, the key
        /// <see cref="ClaimOnProbe"/> maps). This is the release the APP can actually call: callers
        /// hold configured server strings, never fingerprints — the fingerprint is an internal
        /// detail known only to the register and the probe.
        ///
        /// Returns Allowed for a name that holds no seat (never probed, already released): "there is
        /// no seat to free" is a satisfied post-condition, not a failure, and a caller removing a
        /// server must not have to care which of its instances were ever reachable. Its Reason is then
        /// <see cref="SeatRegister.NothingHeld"/>.
        ///
        /// Releases BY FINGERPRINT every row the name reaches (its current map entry and every row whose
        /// recorded alias is that name), except a fingerprint a name in <paramref name="stillConfigured"/>
        /// also reaches (INV-U5a-11). With <paramref name="honourLock"/>, a locked register refuses a
        /// release that would free a seat, decided inside the release's own transaction (AC-04). When a still-configured
        /// name keeps a Seated fingerprint of this name (KeptBy) and no target is Seated, a release with honourLock releases nothing (V-01).
        /// </summary>
        SeatDecision ReleaseInstance(string instanceName, IReadOnlyCollection<string>? stillConfigured = null, bool honourLock = false);

        /// <summary>
        /// Would an estate of <paramref name="resultingInstanceCount"/> instances exceed the licence?
        /// The caller passes the count the estate WOULD have after its change, counted per split
        /// server string. Used by the add-time guard, BEFORE any probe — so an operator is told at
        /// the point of action rather than silently discovering it at report time.
        /// </summary>
        SeatDecision CanAdmit(int resultingInstanceCount);

        /// <summary>True when seats are full AND swaps are exhausted: the server list is locked.</summary>
        bool IsLocked { get; }

        /// <summary>Walks the HMAC chain. Returns null when intact, else an honest description of the break.</summary>
        string? VerifyChain();

        /// <summary>Fired when the register changes so cached surfaces can refresh.</summary>
        event Action? SeatsChanged;
    }

    /// <summary>
    /// INSTANCE-SEAT REGISTER — the persisted, tamper-evident record of which real SQL instances
    /// this licence covers.
    ///
    /// TRUST MODEL (mirrors DemoRunLedger + AuditLogService):
    ///   • The ALLOCATION lives in the GCM-authenticated bundle, never in this store and never in
    ///     GitHub source — recompiling the public build cannot lift it.
    ///   • This store is the LEDGER. It is SQLCipher-encrypted (SqliteCipherHelper, DPAPI-LocalMachine
    ///     key) and every claim/release is HMAC hash-CHAINED (AuditLogService idiom:
    ///     sig = HMACSHA256(key, prevSig + "|" + canonicalJson(entry))), so deleting or editing rows
    ///     is EVIDENT — VerifyChain() catches it locally.
    ///
    /// WHAT THE CHAIN DOES AND DOES NOT BUY (be honest — this is client-side DRM):
    ///   Chaining makes tampering DETECTABLE, not IMPOSSIBLE. A determined operator with admin on
    ///   the box can delete the whole store and start clean; the DPAPI key is theirs. Enforcement
    ///   is LOCAL and tamper-EVIDENT: the break is detectable ON THIS BOX, and that is the whole of
    ///   what ships today. Nothing reports it off the box.
    ///   NOTE (ruled 2026-07-17): a seats block DID briefly ride the daily portal summary, and an
    ///   earlier version of this comment called that "the actual enforcement". It was reverted and
    ///   the claim was false twice over: §4.5 bars licence fields from that payload as a named
    ///   category, and the intake SAS is CLIENT-BOX-WRITABLE (§4.5 item 7) — anti-rotation evidence
    ///   authored by the policed party proves nothing, and shipping it back to them leaks the
    ///   enforcement model. A client-opaque detection channel is future portal work; until it
    ///   exists, do not claim detection happens anywhere but locally.
    ///   Do not oversell this as tamper-PROOF anywhere in code or copy.
    ///
    /// SEAT / SWAP ACCOUNTING (the whole model in four lines):
    ///   • D = distinct fingerprints ever claimed.  N = licensed seats.
    ///   • seatsUsed = fingerprints currently in the claimed state, capped at N by claimedUtc order.
    ///   • swapsUsed = max(0, D - N). Releasing to make room then claiming a DIFFERENT instance
    ///     pushes D past N and costs exactly one swap; re-claiming a previously-released
    ///     fingerprint does NOT grow D and so is free (a server that comes back is not churn).
    ///   • LOCKED when seatsUsed >= N AND swapsUsed >= swapsAllowed.
    ///
    /// COMMUNITY (Free or no licence): UNLIMITED (lane bundle-community-public-download A7, CommunityInstanceCap.EffectiveSeats
    ///   is null), whatever the bundle says: every instance is admitted, shown and worked on, and the register only records
    ///   fingerprints, as for a seat-less paid bundle. The paid allocation above lives only in the bundle and is unchanged.
    ///   Guard: FreeEditionUnlimitedTests.
    ///
    /// SHARED STORE (INV-U5a-13, AC-02): the service, the desktop and each --audit share this file. The
    ///   in-memory snapshot is a READ cache only. Every seat DECISION runs in ONE BEGIN IMMEDIATE
    ///   transaction (InDecision) that re-reads the store's version (the tail row of seat_events) and
    ///   reloads when another process wrote. Guards: SeatRegisterCrossProcessTests,
    ///   SeatRegisterLockCensusTests.Every_decision_runs_in_one_locked_store_transaction.
    ///
    /// LEGACY / ADOPTION: seats absent => UNLIMITED => the register still records every fingerprint
    /// but never blocks, so the data already exists when a real licence lands. When a seats licence
    /// FIRST appears against an estate already larger than N, nothing bricks: the first N claims by
    /// claimedUtc stay seated, the remainder become OverAllocated (recorded, excluded, and named in
    /// the honest banner).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class SeatRegister : ISeatRegister
    {
        private readonly IBundleAccessor _bundle;
        private readonly ILogger<SeatRegister> _logger;
        private readonly string _connectionString;
        private readonly string _keyPath;
        private readonly object _lock = new();

        // The store's version: the tail row of the append-only seat_events log (INV-U5a-13). Compared for INEQUALITY.
        private sealed record StoreVersion(long Seq, string Sig);
        private volatile StoreVersion? _cacheVersion;            // set by ReloadCache from the last row it read; null = reload next time
        private readonly string _decisionConnectionString;       // the same file with Cache=Private (F2)
        private readonly int _decisionBusySeconds;               // constructor parameter `int decisionBusySeconds = 5`
        private bool _seatsChangedPending;                       // guarded by _lock
        private readonly Dictionary<string, string> _unpersistedNames = new(StringComparer.OrdinalIgnoreCase);   // guarded by _lock; a PAID fault's names (FC-01)
        internal Action? DecisionHookForTests;                   // runs inside a decision after the version read; tests only

        // DPAPI entropy tag — distinguishes seat-register key blobs from other ProtectedData blobs
        // (AuditLogService.HmacKeyEntropy idiom).
        private static readonly byte[] HmacKeyEntropy =
            Encoding.UTF8.GetBytes("SQLTriage.SeatRegister.HmacKey.v1");

        private byte[]? _hmacKey;

        // Reads check the store's version row first (INV-U5a-13, AC-02): one indexed SELECT, and a reload only when another
        // process wrote. The snapshot is still swapped whole and read lock-free. Decisions never read it stale: they
        // re-read the store inside their own transaction (InDecision).
        private volatile Dictionary<string, SeatRow> _cache = new(StringComparer.OrdinalIgnoreCase);

        // Maps an instance NAME (as results are keyed) to its fingerprint. A name is only ever
        // mapped after a successful probe, so an unfingerprintable server simply is not in here.
        private volatile Dictionary<string, string> _nameToFingerprint = new(StringComparer.OrdinalIgnoreCase);

        private volatile string _chainHead = string.Empty;

        public event Action? SeatsChanged;

        private static readonly JsonSerializerOptions CanonicalJson = new()
        {
            WriteIndented = false,
        };

        public SeatRegister(
            IBundleAccessor bundle,
            ILogger<SeatRegister> logger,
            string? dbPath = null,
            string? keyPath = null,
            int decisionBusySeconds = 5)
        {
            _bundle = bundle ?? throw new ArgumentNullException(nameof(bundle));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _decisionBusySeconds = decisionBusySeconds;

            var path = dbPath ?? Path.Combine(AppContext.BaseDirectory, "Data", "seat-register.db");
            var dir = Path.GetDirectoryName(path);
            if (dir != null && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            // ⚠ REVIEWED 2026-08-20 for the C1 DPAPI-scope ruling: _keyPath is AppContext.BaseDirectory
            // -relative (the shared install folder), same as CredentialProtector's .credential-key (see
            // that class's 2026-08-20 note). Seat consumption happens from whichever host runs a scan —
            // interactive desktop or the installed service — against the same seat-register.db, so the
            // HMAC key that signs those events must stay readable by both. Genuinely shared; stays
            // LocalMachine.
            _keyPath = keyPath ?? Path.Combine(AppContext.BaseDirectory, "Config", ".seat-register-key");
            _connectionString = $"Data Source={path};Mode=ReadWriteCreate;Cache=Shared";
            // F2: decisions open a PRIVATE cache, so a decision's BEGIN IMMEDIATE takes the FILE lock two processes
            // contend on (a shared cache uses table locks inside one process instead).
            _decisionConnectionString = $"Data Source={path};Mode=ReadWriteCreate;Cache=Private";

            InitializeSchema();
            ReloadCache();

            // The allocation follows the licence state at all times (INV-U5a-4). A lapse or activation in a
            // running process re-derives every seat state at once. Twin: CheckRepositoryService subscribes for the fix-text strip. Guard:
            // SeatRegisterCommunityCapTests.Licence_change_rebuilds_without_a_restart.
            _bundle.BundleStateChanged += (_, _) => { lock (_lock) ReloadCache(); };
        }

        // ── Licence view (read LIVE from the bundle, like DemoRunLedger) ──────────────

        /// <summary>null => UNLIMITED (fail-OPEN by ruling — see BundleManifest.InstanceSeats; the free edition is
        /// unlimited too, A7 INVARIANT at CommunityInstanceCap).</summary>
        private int? Seats => CommunityInstanceCap.EffectiveSeats(_bundle);
        private bool IsUnlimited => Seats is null;
        private int SwapsAllowed => Math.Max(0, _bundle.Features.InstanceSwapsAllowed);

        // ── Schema ────────────────────────────────────────────────────────────────────

        private void InitializeSchema()
        {
            try
            {
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                // APPEND-ONLY by design: a claim and a release are both new rows, never an in-place
                // UPDATE. That is what makes the HMAC chain meaningful — the table IS the chain, and
                // current state is derived as the latest event per fingerprint (by seq).
                // alias/display_name are '' NOT NULL (never NULL) — the AcceptedFindingsService
                // lesson: SQLite treats NULLs as DISTINCT, which quietly breaks keyed reasoning.
                cmd.CommandText = @"
                    PRAGMA journal_mode=WAL;
                    PRAGMA synchronous=NORMAL;

                    CREATE TABLE IF NOT EXISTS seat_events (
                        seq          INTEGER PRIMARY KEY AUTOINCREMENT,
                        fingerprint  TEXT NOT NULL,
                        display_name TEXT NOT NULL DEFAULT '',
                        alias        TEXT NOT NULL DEFAULT '',
                        event        TEXT NOT NULL,
                        event_utc    TEXT NOT NULL,
                        prev_sig     TEXT NOT NULL DEFAULT '',
                        sig          TEXT NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS idx_seat_events_fingerprint
                        ON seat_events(fingerprint, seq DESC);
                ";
                cmd.ExecuteNonQuery();
                _logger.LogInformation("[SEATS] Seat register schema initialised");
            }
            catch (Exception ex)
            {
                // Fail-OPEN on an unusable store: an install whose register cannot initialise must
                // not have its estate go dark. Reads then see an empty cache; because seats are
                // unlimited by default, the estate keeps reporting. A LICENSED install with a broken
                // store degrades to "nothing seated" — which is loud and honest (the banner names
                // every instance), never a silent grant.
                _logger.LogError(ex, "[SEATS] Seat register schema initialisation failed");
            }
        }

        // ── HMAC key (DPAPI-LocalMachine, AuditLogService idiom) ─────────────────────

        [SQLTriage.Data.I1ReadFailureMayWrite(
            "Regenerates seat HMAC key material when the stored key will not unwrap. Not operator "
            + "configuration and never a built-in default: the key is machine-generated, and BOTH "
            + "failure arms take the shared key-aside route under RefuseUnlessPreserved first, so the "
            + "unreadable original is provably kept aside before anything is written and the write is "
            + "refused outright if that aside cannot be taken. ruled 2026-08-10.")]
        private byte[] GetOrCreateHmacKey()
        {
            if (_hmacKey != null) return _hmacKey;
            var regenerating = false;

            if (File.Exists(_keyPath))
            {
                try
                {
                    var wrapped = File.ReadAllBytes(_keyPath);
                    var raw = ProtectedData.Unprotect(wrapped, HmacKeyEntropy, DataProtectionScope.LocalMachine);
                    if (raw.Length == 32) return _hmacKey = raw;

                    // so it cannot be used, but it is READABLE key material and it is the only thing
                    // that could ever re-verify the seat events signed under it. Until this ruling the
                    // branch regenerated straight over it with no aside at all. It now takes the same
                    // aside as material that will not unwrap, and the same refusal if that aside
                    // cannot be taken.
                    _logger.LogError(
                        "[SEATS] The seat HMAC key at {Path} unwrapped to {Len} bytes rather than 32, so it "
                        + "cannot be used to sign; preserving it aside and regenerating", _keyPath, raw.Length);
                    RefuseUnlessPreserved(KeyAsideLifecycle.SetAside(_keyPath, AsideLog));
                    regenerating = true;
                }
                catch (CryptographicException ex)
                {
                    // The key exists but will not unwrap (backup restore, SID change). Overwriting it
                    // in place would orphan the chain irrecoverably AND destroy the evidence, so
                    // preserve it aside first (KeyAsideLifecycle, the shared house rule). The chain
                    // will then fail verification honestly rather than silently re-baselining.
                    _logger.LogError(ex, "[SEATS] Could not unwrap seat HMAC key at {Path}; preserving aside and regenerating (chain history will no longer verify)", _keyPath);
                    RefuseUnlessPreserved(KeyAsideLifecycle.SetAside(_keyPath, AsideLog));
                    regenerating = true;
                }
            }

            var key = new byte[32];
            RandomNumberGenerator.Fill(key);
            var protectedBytes = ProtectedData.Protect(key, HmacKeyEntropy, DataProtectionScope.LocalMachine);

            var dir = Path.GetDirectoryName(_keyPath);
            if (dir != null && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(_keyPath, protectedBytes);
            try { new FileInfo(_keyPath).Attributes |= FileAttributes.Hidden; }
            catch (Exception ex) { _logger.LogDebug(ex, "[SEATS] Could not hide seat key file"); }

            _logger.LogInformation("[SEATS] Generated new seat-register HMAC key at {Path}", _keyPath);

            // The discriminate-and-prove lifecycle (HOUSE RULE 2026-08-09). The seat register is a
            // REFUSE-class store in the export fallback registry, and its aside posture matches:
            // KeyAsideLifecycle deletes only what a measurement proves worthless (zero bytes, or a
            // byte-identical duplicate of the key now in use) and keeps everything else, named.
            // Only on the replacement path, and the cleanup is authorised by the proof alone.
            if (regenerating)
            {
                var proof = KeyAsideLifecycle.ProveReplacement(
                    _keyPath, key, HmacKeyEntropy, DataProtectionScope.LocalMachine);

                // Reconcile BEFORE the refusal: it deletes nothing on an unproven proof (it is handed
                // the same one) and it names every preserved file in the log, which is what the
                // refusal tells the operator to go and look for.
                KeyAsideLifecycle.ReconcileAsides(
                    _keyPath, key, HmacKeyEntropy, DataProtectionScope.LocalMachine, proof, AsideLog);

                // this ruling it was logged at Error and signed with anyway, which produces a chain
                // that verifies for the rest of this process and fails from the next start on.
                if (!proof.Proven)
                {
                    const string atStake = "seat events signed under a key the next start cannot read would every one "
                        + "of them fail verification, and the chain would report itself broken";
                    var message = KeyAsideLifecycle.RefusalNotProven(_keyPath, atStake, proof.Detail);
                    _logger.LogError("[SEATS] {Message}", message);   // the full text (the path, the proof's reason): the log only
                    throw new KeyAsideRefusedException(atStake);        // INV-AUTH: the path-free sentence, for every caller
                }
            }

            return _hmacKey = key;
        }

        /// <summary>
        /// it could not preserve.
        ///
        /// <para>What the caller sees follows this service's OWN fault contract rather than a new
        /// one. Both callers of <see cref="GetOrCreateHmacKey"/> degrade honestly: a decision that
        /// appends (<c>AppendEvent</c>, inside <c>InDecision</c>) rolls back and throws, so the seat is
        /// not recorded and the caller decides by edition (fix round 1, F8: the free edition refuses
        /// with the register-fault sentence, a paid run goes ahead), and <see cref="VerifyChain"/>
        /// returns "could not be verified" carrying this message verbatim. Nothing is cached, so a
        /// file that was briefly locked is retried on the next claim.</para>
        ///
        /// <para>⚠ That VerifyChain return is NOT what shapes the message, and this paragraph said
        /// it was until 2026-08-10. MEASURED that day: <see cref="ISeatRegister.VerifyChain"/> has
        /// no production caller at all, in this file or any other, so the only surface the refusal
        /// reaches here is the Error line below. The message is written for whoever reads that log
        /// (see <see cref="KeyAsideRefusedException"/>), and the day a screen calls VerifyChain the
        /// census in <c>AsideProducerCensusTests</c> fails so this copy gets read again.</para>
        /// </summary>
        private void RefuseUnlessPreserved(KeyAsideResult aside)
        {
            if (aside.SafeToOverwrite) return;

            const string atStake = "the seat history already signed under it could never be verified again";
            var message = KeyAsideLifecycle.RefusalNotPreserved(_keyPath, atStake, aside);
            _logger.LogError("[SEATS] {Message}", message);   // the full text (the path, the move's reason): the log only
            throw new KeyAsideRefusedException(atStake, aside.Obstruction);   // INV-AUTH: the path-free sentence
        }

        /// <summary>Routes <see cref="KeyAsideLifecycle"/>'s sentences into this service's log prefix.</summary>
        private void AsideLog(bool isError, Exception? error, string message)
        {
            if (isError) _logger.LogError(error, "[SEATS] {Message}", message);
            else _logger.LogWarning(error, "[SEATS] {Message}", message);
        }

        /// <summary>
        /// sig = HMACSHA256(key, prevSig + "|" + canonicalJson(entry)) — AuditLogService.ComputeSignature
        /// idiom, byte-for-byte. The signature excludes itself; prev_sig chains the row to its parent.
        /// </summary>
        private static string ComputeSignature(SeatEventRow e, string previousSig, byte[] key)
        {
            var canonical = new
            {
                e.Fingerprint,
                e.DisplayName,
                e.Alias,
                e.Event,
                e.EventUtc,
            };
            var payload = JsonSerializer.Serialize(canonical, CanonicalJson);
            var input = Encoding.UTF8.GetBytes(previousSig + "|" + payload);
            return Convert.ToBase64String(HMACSHA256.HashData(key, input));
        }

        // ── Read path (lock-free snapshot; a version check first) ──────────────────────

        /// <inheritdoc/>
        public bool IsSeated(string instanceName)
        {
            // Unlimited (legacy grandfather) => everything reports. This is the fail-OPEN ruling and
            // it must short-circuit BEFORE any lookup: a legacy install has no fingerprints yet, so
            // a lookup-first order would black out the estate on the very first run after upgrade.
            if (IsUnlimited) return true;
            RefreshIfStale();

            if (string.IsNullOrWhiteSpace(instanceName)) return false;

            var names = _nameToFingerprint;
            // A paid licence with seats: a name never identified (results older than seat capture, or a run whose probe
            // failed) is not known to be covered, so it is not reported.
            if (!names.TryGetValue(instanceName, out var fp)) return false;
            var cache = _cache;
            // IsSeated is the READ gate; SeatRunGate.AdmitAsync, through AdmitProbed, records the fingerprint.
            return cache.TryGetValue(fp, out var row) && row.State == SeatState.Seated;
        }

        /// <inheritdoc/>
        public SeatCoverage Coverage(string serverName)
        {
            try
            {
                var list = _bundle.LeaseCoveredInstances;
                if (list is null || CommunityInstanceCap.IsCodeOwned(_bundle)) return SeatCoverage.NotBound;
                if (string.IsNullOrWhiteSpace(serverName)) return SeatCoverage.Unknown;
                RefreshIfStale();
                var map = _nameToFingerprint;
                if (!map.TryGetValue(serverName, out var fp)) return SeatCoverage.Unknown;
                return list.Any(c => string.Equals(c.Fingerprint, fp, StringComparison.OrdinalIgnoreCase)) ? SeatCoverage.Covered : SeatCoverage.NotCovered;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[SEATS] Coverage could not be read for {Server}; not flagged.", LogAnon.S(serverName));
                return SeatCoverage.Unknown;
            }
        }

        /// <inheritdoc/>
        public IReadOnlySet<string> WorkableOf(IReadOnlyList<string> enabledServersInOrder)
        {
            // Every edition works on every registered server (A7 INVARIANT at CommunityInstanceCap: the free edition is no
            // longer degraded to its first server; a paid licence always worked on all of them).
            return new HashSet<string>((enabledServersInOrder ?? Array.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)),
                StringComparer.OrdinalIgnoreCase);
        }

        /// <inheritdoc/>
        public bool MayCollect(string instanceName)
        {
            if (IsUnlimited) return true;
            RefreshIfStale();
            if (string.IsNullOrWhiteSpace(instanceName)) return false;
            return !(_nameToFingerprint.TryGetValue(instanceName, out var fp) && _cache.TryGetValue(fp, out var row) && row.State == SeatState.OverAllocated);
        }

        /// <inheritdoc/>
        public SeatFilter Filter(IEnumerable<string> instanceNames)
        {
            var all = instanceNames?.Where(n => !string.IsNullOrWhiteSpace(n))
                                    .Distinct(StringComparer.OrdinalIgnoreCase)
                                    .ToList() ?? new List<string>();

            if (IsUnlimited)
                return new SeatFilter(all, Array.Empty<string>()) { NotCovered = all.Where(n => Coverage(n) == SeatCoverage.NotCovered).ToList() };
            RefreshIfStale();

            var seated = new List<string>(all.Count);
            var excluded = new List<string>();
            foreach (var n in all)
            {
                if (IsSeated(n)) seated.Add(n);
                else excluded.Add(n);
            }
            return new SeatFilter(seated, excluded)
            {
                NotCovered = seated.Where(n => Coverage(n) == SeatCoverage.NotCovered).ToList(),
            };
        }

        /// <inheritdoc/>
        public bool IsLocked => Status().Locked;   // Status() checks the store's version first

        /// <inheritdoc/>
        public SeatSummary Status()
        {
            RefreshIfStale();
            return StatusCore();
        }

        /// <summary>The headline figures from the current snapshot, with no version check. Decisions call
        /// this (they already re-read the store inside their transaction).</summary>
        private SeatSummary StatusCore()
        {
            var cache = _cache;
            // Fingerprint tiebreaker: claims made in the same run share a claimedUtc (~15ms clock
            // resolution), and _cache is a Dictionary, so a bare claimedUtc sort would leave the
            // display/publish order at the mercy of dictionary iteration.
            var rows = cache.Values
                .OrderBy(r => r.ClaimedUtc)
                .ThenBy(r => r.Fingerprint, StringComparer.Ordinal)
                .ToList();

            if (IsUnlimited)
                return new SeatSummary(
                    Unlimited: true, Seats: 0, SeatsUsed: rows.Count(r => r.State == SeatState.Seated),
                    SwapsAllowed: SwapsAllowed, SwapsUsed: 0, Locked: false, LockReason: null,
                    Rows: rows, ChainHead: _chainHead);

            int n = Seats!.Value;
            int distinctEverClaimed = rows.Count;
            int swapsUsed = Math.Max(0, distinctEverClaimed - n);
            int seatsUsed = rows.Count(r => r.State == SeatState.Seated);
            bool locked = seatsUsed >= n && swapsUsed >= SwapsAllowed;

            return new SeatSummary(
                Unlimited: false, Seats: n, SeatsUsed: seatsUsed,
                SwapsAllowed: SwapsAllowed, SwapsUsed: swapsUsed,
                Locked: locked,
                LockReason: locked ? BuildLockReason(seatsUsed, n, swapsUsed) : null,
                Rows: rows, ChainHead: _chainHead);
        }

        /// <summary>
        /// The exact ruled copy. Honest, non-blaming, states the numbers and the one way forward.
        /// Adrian-approved wording — do not soften, dramatise, or add an upsell.
        /// </summary>
        private string BuildLockReason(int seatsUsed, int seats, int swapsUsed)
        {
            int swapsLeft = Math.Max(0, SwapsAllowed - swapsUsed);
            return $"{seatsUsed} of {seats} instance seats in use, {swapsLeft} swaps remaining — " +
                   "a new licence from sqldba is required to change instances.";
        }

        // ── Write path ───────────────────────────────────────────────────────────────

        /// <inheritdoc/>
        public SeatAdmissionResult AdmitProbed(InstanceFingerprint fingerprint, string instanceName)
        {
            if (fingerprint is null) throw new ArgumentNullException(nameof(fingerprint));
            return InDecision((conn, tx) =>
            {
                // Every edition (A7: the free edition is unlimited and is never refused either): the claim records the
                // fingerprint, and the run goes ahead.
                {
                    var paid = ClaimOnProbeCore(conn, tx, fingerprint, instanceName);
                    if (!paid.Allowed)
                        _logger.LogWarning("[SEATS] {Server} is not covered by your licence: {Reason}", LogAnon.S(instanceName), paid.Reason);
                    // Stage 2: a deciding v2 lease that does not list the probed fingerprint FLAGS it; the run still goes ahead.
                    var listed = _bundle.LeaseCoveredInstances;
                    if (listed is not null && !listed.Any(c => string.Equals(c.Fingerprint, fingerprint.Hash, StringComparison.OrdinalIgnoreCase)))
                        _logger.LogWarning("[SEATS] {Server} is not covered by your licence (not on the licence's instance list); it runs anyway.", LogAnon.S(instanceName));
                    return new SeatAdmissionResult(true, SeatRefusal.None, null, null);   // INV-U5a-10: never refused
                }
            });
        }

        /// <summary>
        /// The fingerprints a name reaches: its map entry plus every row whose Alias equals the name, or whose Alias is
        /// empty and whose DisplayName equals it (OrdinalIgnoreCase; FC-07: a blank-alias seat is reachable by the name its
        /// refusal prints). V3-01: a rebuilt or failed-over instance leaves its old seated row under the same alias;
        /// releasing only the name's current target freed the wrong row. A release on an estate with held extras passes the
        /// seat to the oldest held extra (ReloadCache deals seats in claimed order); Promoted names it (AC-03).
        /// </summary>
        private HashSet<string> FingerprintsUnder(string name)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(name)) return set;
            if (_nameToFingerprint.TryGetValue(name, out var mapped)) set.Add(mapped);
            foreach (var r in _cache.Values)
                if (string.Equals(r.Alias, name, StringComparison.OrdinalIgnoreCase)
                    || (string.IsNullOrWhiteSpace(r.Alias) && string.Equals(r.DisplayName, name, StringComparison.OrdinalIgnoreCase)))
                    set.Add(r.Fingerprint);
            return set;
        }

        /// <inheritdoc/>
        public SeatDecision ClaimOnProbe(InstanceFingerprint fingerprint, string instanceName)
        {
            if (fingerprint is null) throw new ArgumentNullException(nameof(fingerprint));
            return InDecision((conn, tx) => ClaimOnProbeCore(conn, tx, fingerprint, instanceName));
        }

        private SeatDecision ClaimOnProbeCore(SqliteConnection conn, SqliteTransaction tx, InstanceFingerprint fingerprint, string instanceName)
        {
            var fp = fingerprint.Hash;

            {
                // The name's current target, read BEFORE MapName re-points it (V3-04 b).
                _nameToFingerprint.TryGetValue(instanceName ?? string.Empty, out var priorFp);

                // Map the results-key name to the fingerprint regardless of seat outcome, so the
                // report filter can resolve this instance. Rebuilt maps are swapped whole.
                MapName(instanceName!, fp);

                var cache = _cache;
                if (cache.TryGetValue(fp, out var existing) && existing.State != SeatState.Released)
                {
                    // Already known and holding (or over-allocated). Idempotent — re-probing costs
                    // nothing, spends no swap, and normally appends nothing.
                    //
                    // EXCEPT on an alias change. The name->fingerprint join is rebuilt from the
                    // persisted alias column, so if this seated instance is now reached under a NEW
                    // name (operator retitled the connection, or switched to an FQDN), the new name
                    // would live only in memory and stop resolving after a restart — the seat would
                    // still exist but its results would drop. Append a claim event to persist the
                    // new alias. This keeps the ORIGINAL claimedUtc (see ReloadCache), so it neither
                    // grows D nor jumps the adoption queue: it records a rename, it does not re-seat.
                    //
                    // A name re-mapped back to this instance (an AG failback) is recorded too, or the next restart replays the
                    // failover's claim and re-points the name at the secondary (ReloadCache: the newest claim under a name owns it). Guard:
                    // SeatRegisterCommunityCapTests.Paid_failover_then_failback_survives_a_restart.
                    if (!string.IsNullOrWhiteSpace(instanceName) &&
                        (!string.Equals(existing.Alias, instanceName, StringComparison.OrdinalIgnoreCase) || (priorFp is not null && !string.Equals(priorFp, fp, StringComparison.OrdinalIgnoreCase))))
                    {
                        AppendEvent(conn, tx, fp, fingerprint.DisplayName, instanceName, "claim");
                        _logger.LogInformation(
                            "[SEATS] Instance {Fp} is now reached as {Instance} (was {Old}) — seat unchanged.",
                            fingerprint.ShortHash, LogAnon.S(instanceName), LogAnon.S(existing.Alias));
                    }

                    return new SeatDecision(existing.State == SeatState.Seated, existing.State == SeatState.Seated
                        ? null
                        : "Recorded but not covered by your licence.");
                }

                if (IsUnlimited)
                {
                    // Unlimited: record the fingerprint (so the data exists when a real licence lands)
                    // and never block.
                    AppendEvent(conn, tx, fp, fingerprint.DisplayName, instanceName, "claim");
                    return new SeatDecision(true, null);
                }

                int n = Seats!.Value;
                var status = StatusCore();
                bool isNewFingerprint = !cache.ContainsKey(fp);
                int distinctAfter = status.Rows.Count + (isNewFingerprint ? 1 : 0);
                int swapsAfter = Math.Max(0, distinctAfter - n);

                if (status.SeatsUsed >= n)
                {
                    // No free seat. Record the sighting honestly as over-allocated (the operator can
                    // see exactly which instance is uncovered) but do not report it.
                    AppendEvent(conn, tx, fp, fingerprint.DisplayName, instanceName, "claim");
                    return new SeatDecision(false, BuildLockReason(status.SeatsUsed, n, status.SwapsUsed));
                }

                if (swapsAfter > SwapsAllowed)
                {
                    // A seat IS free, but this is an instance the register has never seen, and
                    // covering a NEW instance spends a swap the licence no longer has. Say exactly
                    // that: reusing the seats-full copy here would claim "0 of 1 seats in use — a new
                    // licence is required to change instances", which is confusing at best (a seat is
                    // plainly free) and misleading at worst.
                    AppendEvent(conn, tx, fp, fingerprint.DisplayName, instanceName, "claim");
                    return new SeatDecision(false,
                        $"This is a new instance and all {SwapsAllowed} instance swaps on this licence " +
                        "have been used — a new licence from sqldba is required to change instances.");
                }

                AppendEvent(conn, tx, fp, fingerprint.DisplayName, instanceName, "claim");
                _logger.LogInformation(
                    "[SEATS] Claimed seat for {Instance} (fp {Fp}) — {Used}/{Seats} seats, {Swaps}/{Allowed} swaps.",
                    LogAnon.S(instanceName), fingerprint.ShortHash, StatusCore().SeatsUsed, n, swapsAfter, SwapsAllowed);
                return new SeatDecision(true, null);
            }
        }

        /// <inheritdoc/>
        public SeatDecision Release(string fingerprint)
        {
            if (string.IsNullOrWhiteSpace(fingerprint))
                return new SeatDecision(false, "No instance fingerprint supplied.");

            return InDecision((conn, tx) => ReleaseCore(conn, tx, fingerprint));
        }

        private SeatDecision ReleaseCore(SqliteConnection conn, SqliteTransaction tx, string fingerprint)
        {
            var cache = _cache;
            if (!cache.TryGetValue(fingerprint, out var row))
                return new SeatDecision(false, "That instance is not in the seat register.");
            if (row.State == SeatState.Released)
                return new SeatDecision(true, null);   // idempotent

            AppendEvent(conn, tx, fingerprint, row.DisplayName, row.Alias, "release");
            _logger.LogInformation("[SEATS] Released seat {Fp} ({Display}).",
                fingerprint.Length >= 12 ? fingerprint[..12] : fingerprint, LogAnon.S(row.DisplayName));
            return new SeatDecision(true, null);
        }

        /// <summary>The Reason of a release that freed no seat (the name reached no Seated row).</summary>
        public const string NothingHeld = "No seat is held under that name.";

        /// <inheritdoc/>
        public SeatDecision ReleaseInstance(string instanceName, IReadOnlyCollection<string>? stillConfigured = null, bool honourLock = false)
        {
            if (string.IsNullOrWhiteSpace(instanceName))
                return new SeatDecision(false, "No instance name supplied.");

            // Never probed => no fingerprint => it holds no seat. Nothing to free, and that is a
            // SUCCESS: an unreachable server that was configured and then removed cost the licence
            // nothing on the way in and must cost it nothing on the way out (Reason = NothingHeld).
            return InDecision((conn, tx) =>
            {
                var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var under = FingerprintsUnder(instanceName);
                string? keptBy = null;   // FC-03: the first still-configured name that keeps a SEATED fingerprint of this name
                foreach (var n in stillConfigured ?? Array.Empty<string>())
                {
                    if (string.Equals(n, instanceName, StringComparison.OrdinalIgnoreCase)) continue;
                    var reached = FingerprintsUnder(n);
                    if (keptBy is null && reached.Any(f => under.Contains(f) && _cache.TryGetValue(f, out var s) && s.State == SeatState.Seated))
                        keptBy = n;
                    keep.UnionWith(reached);
                }
                var targets = under
                    .Where(f => !keep.Contains(f) && _cache.TryGetValue(f, out var r) && r.State != SeatState.Released).ToList();
                var seatedBefore = _cache.Values.Where(r => r.State == SeatState.Seated).Select(r => r.Fingerprint)
                                                .ToHashSet(StringComparer.OrdinalIgnoreCase);
                // AC-04: the rule RemoveConnection applies (ConnectionManager.RemoveConnection), decided in this transaction. Writes nothing.
                if (honourLock && StatusCore().Locked && targets.Any(seatedBefore.Contains))
                    return new SeatDecision(false, StatusCore().LockReason ?? "Your licence does not permit changing instances.");
                // V-01 (INV-U5a-14): the CLI verb (the only honourLock caller) refuses when a still-listed name keeps this
                // name's seat (KeptBy). When no target is Seated it must not release extras first. Release nothing; the
                // caller's KeptBy refusal is then true. The Manage Servers remove/edit (honourLock false) is unchanged: it
                // releases the extras of a name configured nowhere (INV-U5a-10, INV-U5a-11).
                // Guards: CliReleaseSeatTests.Kept_name_reaching_an_extra_releases_nothing; the honourLock key:
                // ConnectionManagerCapTests.Removing_a_kept_alias_still_releases_its_extra.
                if (honourLock && keptBy is not null && !targets.Any(seatedBefore.Contains))
                    return new SeatDecision(true, NothingHeld) { KeptBy = keptBy };
                int freedSeats = targets.Count(seatedBefore.Contains);
                foreach (var f in targets) ReleaseCore(conn, tx, f);
                var promoted = _cache.Values.Where(r => r.State == SeatState.Seated && !seatedBefore.Contains(r.Fingerprint))
                                            .Select(r => string.IsNullOrWhiteSpace(r.Alias) ? r.DisplayName : r.Alias).ToList();
                return new SeatDecision(true, freedSeats == 0 ? NothingHeld : null) { Promoted = promoted, KeptBy = keptBy };
            });
        }

        /// <inheritdoc/>
        public SeatDecision CanAdmit(int resultingInstanceCount)
        {
            if (IsUnlimited) return new SeatDecision(true, null);
            RefreshIfStale();

            int n = Seats!.Value;
            if (resultingInstanceCount <= n) return new SeatDecision(true, null);

            return new SeatDecision(false,
                $"That would configure {resultingInstanceCount} instances against a {n}-instance licence. " +
                "Remove an instance first, or contact sqldba for a larger licence.");
        }

        /// <summary>
        /// Appends one chained event on the GIVEN decision connection and transaction (InDecision), then
        /// rebuilds the cache from that transaction so the decision sees its own uncommitted rows. The
        /// decision's BEGIN IMMEDIATE lock covers the tail read and the INSERT, so neither two threads nor
        /// two PROCESSES can read the same prev_sig and fork the chain. It opens no connection, begins no
        /// transaction and does not catch: a failed append rolls the decision back and the caller decides by
        /// edition (fix round 1, F8). Guard: SeatRegisterLockCensusTests.Every_decision_runs_in_one_locked_store_transaction.
        /// </summary>
        private void AppendEvent(SqliteConnection conn, SqliteTransaction tx, string fingerprint, string displayName, string alias, string evt)
        {
            {
                var key = GetOrCreateHmacKey();

                string prevSig;
                using (var tail = conn.CreateCommand())
                {
                    tail.Transaction = tx;
                    tail.CommandText = "SELECT sig FROM seat_events ORDER BY seq DESC LIMIT 1;";
                    prevSig = tail.ExecuteScalar() as string ?? string.Empty;
                }

                // M1 (lane bundle-licence-seats): the stamp ORDERS seats (ReloadCache deals them by claimed time), so it is
                // floored: max(licence now, licence high-water, latest stamp already in the log). A PC clock set back cannot
                // make a new claim sort ahead of a seat already held. Guard:
                // SeatLicenceClockTests.A_claim_made_with_the_clock_set_back_does_not_sort_ahead_of_the_held_seat.
                var stampUtc = FlooredStamp(conn, tx);

                var row = new SeatEventRow
                {
                    Fingerprint = fingerprint,
                    DisplayName = displayName ?? string.Empty,
                    Alias = alias ?? string.Empty,
                    Event = evt,
                    EventUtc = stampUtc.ToString("O"),
                };
                var sig = ComputeSignature(row, prevSig, key);

                using (var ins = conn.CreateCommand())
                {
                    ins.Transaction = tx;
                    ins.CommandText = @"
                        INSERT INTO seat_events (fingerprint, display_name, alias, event, event_utc, prev_sig, sig)
                        VALUES ($fp, $display, $alias, $evt, $utc, $prev, $sig);";
                    ins.Parameters.AddWithValue("$fp", row.Fingerprint);
                    ins.Parameters.AddWithValue("$display", row.DisplayName);
                    ins.Parameters.AddWithValue("$alias", row.Alias);
                    ins.Parameters.AddWithValue("$evt", row.Event);
                    ins.Parameters.AddWithValue("$utc", row.EventUtc);
                    ins.Parameters.AddWithValue("$prev", prevSig);
                    ins.Parameters.AddWithValue("$sig", sig);
                    ins.ExecuteNonQuery();
                }
            }

            // The decision sees its own uncommitted rows; a reload that cannot read the store throws, so a
            // decision never decides on an empty cache it could not read.
            ReloadCache(conn, tx, throwOnFault: true);
        }

        // ── The decision transaction (INV-U5a-13, AC-02) ─────────────────────────────

        /// Every seat DECISION runs here (INV-U5a-13): one connection, one BEGIN IMMEDIATE transaction on the shared
        /// store, the store's version re-read inside it and the cache reloaded when another process wrote, then the
        /// decision, its appends in the SAME transaction, and the commit. Throws on a busy or faulted store: the caller
        /// decides by edition (SeatRunGate.DecideGuarded, ConnectionManager.ReleaseSeatsNoLongerConfigured, the CLI verb).
        /// Guards: SeatRegisterCrossProcessTests (seven facts), SeatRegisterLockCensusTests.Every_decision_runs_in_one_locked_store_transaction.
        private T InDecision<T>(Func<SqliteConnection, SqliteTransaction, T> decide)
        {
            lock (_lock)
            {
                var mapAtStart = _nameToFingerprint;
                using var conn = SqliteCipherHelper.OpenEncrypted(_decisionConnectionString);
                conn.DefaultTimeout = _decisionBusySeconds;              // bounds the wait on another process's decision
                using var tx = conn.BeginTransaction(deferred: false);   // BEGIN IMMEDIATE: the write lock BEFORE the read
                try
                {
                    if (!Equals(ReadVersion(conn, tx), _cacheVersion)) ReloadCache(conn, tx, throwOnFault: true);
                    DecisionHookForTests?.Invoke();
                    var result = decide(conn, tx);
                    tx.Commit();
                    if (_seatsChangedPending) { _seatsChangedPending = false; SeatsChanged?.Invoke(); }   // after the commit only
                    return result;
                }
                catch
                {
                    _seatsChangedPending = false;
                    _cacheVersion = null;                                // the next decision and the next read reload from the store
                    foreach (var kv in _nameToFingerprint)                                            // a fault keeps its names (FC-01)
                        if (!mapAtStart.TryGetValue(kv.Key, out var was) || !string.Equals(was, kv.Value, StringComparison.OrdinalIgnoreCase))
                            _unpersistedNames[kv.Key] = kv.Value;
                    throw;
                }
            }
        }

        private static StoreVersion ReadVersion(SqliteConnection conn, SqliteTransaction? tx)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT seq, sig FROM seat_events ORDER BY seq DESC LIMIT 1;";
            using var r = cmd.ExecuteReader();
            return r.Read() ? new StoreVersion(r.GetInt64(0), r.GetString(1)) : new StoreVersion(0, string.Empty);
        }

        /// The read path's check (INV-U5a-13): one indexed SELECT on a fresh connection; a reload only when another
        /// connection wrote. A read made while this thread holds _lock (inside a decision, or the bundle-change reload)
        /// answers from that decision's own snapshot and never reloads. Fail-soft, as the tip's reads are: a reload that
        /// faults keeps the last snapshot, never an empty one (FC-08).
        private void RefreshIfStale()
        {
            if (Monitor.IsEntered(_lock)) return;
            try
            {
                StoreVersion now;
                using (var conn = SqliteCipherHelper.OpenEncrypted(_decisionConnectionString)) now = ReadVersion(conn, null);
                if (Equals(now, _cacheVersion)) return;
                lock (_lock) { if (!Equals(now, _cacheVersion)) ReloadCache(throwOnFault: true); }   // the catch below keeps the last snapshot
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[SEATS] Could not check the seat register for changes; answering from the last snapshot");
            }
        }

        // ── Cache projection ─────────────────────────────────────────────────────────

        /// <summary>
        /// Rebuilds the in-memory snapshot by replaying the chain in seq order. This is where the
        /// "first N by claimedUtc stay seated" adoption rule is applied, so it holds uniformly for a
        /// legacy estate meeting its first licence AND for any later drift.
        ///
        /// DETERMINISM: ordering is (claimedUtc, firstSeq), never claimedUtc alone. DateTime.UtcNow
        /// has ~15ms resolution, so several instances claimed in one run routinely share a
        /// timestamp; with a bare claimedUtc sort the tie would be broken by Dictionary iteration
        /// order, which is not a guaranteed order — meaning WHICH instances stayed seated could
        /// differ between restarts. firstSeq is the store's AUTOINCREMENT key: unique, monotonic,
        /// persisted, and exactly the order the claims were appended.
        ///
        /// With no connection it opens its own. With a connection and transaction (a decision) it reads through them,
        /// so the decision sees its own uncommitted rows, and defers SeatsChanged until InDecision commits. It sets
        /// the store's version (_cacheVersion) from the last row it read. With throwOnFault it rethrows and leaves
        /// the snapshot and the name map unchanged; without it a fault rebuilds an empty snapshot and sets
        /// _cacheVersion to null, so the next read retries (FC-08).
        /// </summary>
        private void ReloadCache(SqliteConnection? conn = null, SqliteTransaction? tx = null, bool throwOnFault = false)
        {
            var latest = new Dictionary<string, (string Display, string Alias, DateTime Claimed, long FirstSeq, DateTime? Released, bool Held)>(StringComparer.OrdinalIgnoreCase);
            // Rebuilt from the persisted alias column, NOT carried over from the live map: the
            // name→fingerprint join must survive a restart. Without this, a licensed install would
            // resolve NOTHING as seated after a restart until every server happened to be probed
            // again — i.e. the estate's reports would silently go dark. The alias column is written
            // on every claim precisely so this projection is possible.
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var head = string.Empty;
            StoreVersion? version = new StoreVersion(0, string.Empty);   // an empty store

            try
            {
                using var own = conn is null ? SqliteCipherHelper.OpenEncrypted(_connectionString) : null;
                using var cmd = (conn ?? own!).CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"SELECT fingerprint, display_name, alias, event, event_utc, sig, seq
                                    FROM seat_events ORDER BY seq ASC;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var fp = reader.GetString(0);
                    var display = reader.GetString(1);
                    var alias = reader.GetString(2);
                    var evt = reader.GetString(3);
                    var utc = ParseUtc(reader.GetString(4));
                    head = reader.GetString(5);
                    var seq = reader.GetInt64(6);
                    version = new StoreVersion(seq, head);

                    // Later events win: if an instance NAME is ever repointed at a different box,
                    // the newest claim under that name owns the join (and the old fingerprint keeps
                    // its own seat row until released).
                    if (evt == "claim" && !string.IsNullOrWhiteSpace(alias))
                        names[alias] = fp;

                    if (evt == "claim")
                    {
                        // First claim anchors claimedUtc AND firstSeq; a RE-claim of a released
                        // fingerprint (or a rename) keeps both, so it does not jump the adoption
                        // queue ahead of instances seated continuously for longer.
                        if (latest.TryGetValue(fp, out var prior))
                            latest[fp] = (display, alias, prior.Claimed, prior.FirstSeq, null, true);
                        else
                            latest[fp] = (display, alias, utc, seq, null, true);
                    }
                    else if (evt == "release" && latest.TryGetValue(fp, out var cur))
                    {
                        latest[fp] = (cur.Display, cur.Alias, cur.Claimed, cur.FirstSeq, utc, false);
                    }
                }
            }
            catch (Exception ex)
            {
                if (throwOnFault)
                {
                    _cacheVersion = null;
                    throw;   // the snapshot and the name map stay as they were (FC-08)
                }
                _logger.LogError(ex, "[SEATS] Failed to rebuild seat cache; treating register as empty");
                version = null;   // never (0, ""): the next read retries the store (FC-08)
            }

            // Apply the seat cap in (claimedUtc, firstSeq) order — oldest claims keep their seats.
            // The firstSeq tiebreaker is what makes this deterministic across restarts; see the
            // method comment.
            var seats = Seats;
            var seatedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (seats is null)
            {
                // Unlimited (absent seats field): every held fingerprint keeps a seat, and the swap
                // budget is irrelevant because an unlimited licence never needs to release.
                foreach (var kv in latest.Where(kv => kv.Value.Held)) seatedSet.Add(kv.Key);
            }
            else
            {
                // The swap budget is enforced HERE, not only in ClaimOnProbe, because the ledger is
                // PERSISTED: a claim recorded while swaps were exhausted (the branch records the
                // sighting honestly, then refuses) must not be silently re-derived as Seated by the
                // next restart's rebuild. A licence covers at most (seats + swapsAllowed) DISTINCT
                // fingerprints over its term; rank by firstSeq — first-sighting order — so the
                // ceiling is stable across restarts and a later sighting can never displace an
                // earlier one by winning a seat freed after the budget was already spent.
                var withinBudget = new HashSet<string>(
                    latest.OrderBy(kv => kv.Value.FirstSeq)
                          .Take(seats.Value + SwapsAllowed)
                          .Select(kv => kv.Key),
                    StringComparer.OrdinalIgnoreCase);

                var held = latest.Where(kv => kv.Value.Held && withinBudget.Contains(kv.Key))
                                 .OrderBy(kv => kv.Value.Claimed)
                                 .ThenBy(kv => kv.Value.FirstSeq)
                                 .ToList();
                foreach (var kv in held.Take(seats.Value)) seatedSet.Add(kv.Key);
            }

            var next = new Dictionary<string, SeatRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in latest)
            {
                var state = !kv.Value.Held ? SeatState.Released
                          : seatedSet.Contains(kv.Key) ? SeatState.Seated
                          : SeatState.OverAllocated;
                next[kv.Key] = new SeatRow(kv.Key, kv.Value.Display, kv.Value.Alias,
                    kv.Value.Claimed, kv.Value.Released, state);
            }

            _cache = next;
            // The name map is part of the cache (FC-01): built from the store's claims ALONE, so a rename, failover or
            // seat move another process recorded is seen here. The one overlay is a PAID fault's names
            // (_unpersistedNames, filled by InDecision's catch), each dropped once the store holds a claim for that
            // name to the same fingerprint. Guards: SeatRegisterCrossProcessTests.Name_remapped_in_one_register_is_seen_by_the_others_decision,
            // SeatRegisterCrossProcessTests.Seat_move_in_one_register_is_seen_by_the_others_reads.
            foreach (var kv in _unpersistedNames.ToList())
            {
                if (names.TryGetValue(kv.Key, out var stored) && string.Equals(stored, kv.Value, StringComparison.OrdinalIgnoreCase))
                    _unpersistedNames.Remove(kv.Key);
                else
                    names[kv.Key] = kv.Value;
            }
            _nameToFingerprint = names;
            _chainHead = head;
            _cacheVersion = version;
            if (tx is not null) _seatsChangedPending = true;   // InDecision raises it after the commit
            else SeatsChanged?.Invoke();
        }

        private void MapName(string instanceName, string fingerprint)
        {
            if (string.IsNullOrWhiteSpace(instanceName)) return;
            var next = new Dictionary<string, string>(_nameToFingerprint, StringComparer.OrdinalIgnoreCase)
            {
                [instanceName] = fingerprint,
            };
            _nameToFingerprint = next;
        }

        /// <summary>
        /// M1: the time a new seat event is stamped with: max(licence now, licence high-water, the latest stamp in the log),
        /// read on the decision's own connection and transaction. Every value is normalised to UTC so the "O" text sorts.
        /// </summary>
        private DateTime FlooredStamp(SqliteConnection conn, SqliteTransaction tx)
        {
            var stamp = AsUtc(_bundle.LicenceNowUtc);
            var mark = AsUtc(_bundle.LicenceHighWaterUtc);
            if (mark > stamp) stamp = mark;
            using var all = conn.CreateCommand();
            all.Transaction = tx;
            all.CommandText = "SELECT event_utc FROM seat_events;";
            using var reader = all.ExecuteReader();
            while (reader.Read())
            {
                var seen = AsUtc(ParseUtc(reader.GetString(0)));
                if (seen > stamp) stamp = seen;
            }
            return stamp;
        }

        private static DateTime AsUtc(DateTime d) => d.Kind switch
        {
            DateTimeKind.Utc => d,
            DateTimeKind.Local => d.ToUniversalTime(),
            _ => DateTime.SpecifyKind(d, DateTimeKind.Utc),
        };

        private static DateTime ParseUtc(string s) =>
            DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var d)
                ? d
                : DateTime.MinValue;

        // ── Verification ─────────────────────────────────────────────────────────────

        /// <inheritdoc/>
        public string? VerifyChain()
        {
            try
            {
                var key = GetOrCreateHmacKey();
                using var conn = SqliteCipherHelper.OpenEncrypted(_connectionString);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT seq, fingerprint, display_name, alias, event, event_utc, prev_sig, sig
                                    FROM seat_events ORDER BY seq ASC;";
                using var reader = cmd.ExecuteReader();

                var expectedPrev = string.Empty;
                while (reader.Read())
                {
                    var seq = reader.GetInt64(0);
                    var row = new SeatEventRow
                    {
                        Fingerprint = reader.GetString(1),
                        DisplayName = reader.GetString(2),
                        Alias = reader.GetString(3),
                        Event = reader.GetString(4),
                        EventUtc = reader.GetString(5),
                    };
                    var storedPrev = reader.GetString(6);
                    var storedSig = reader.GetString(7);

                    if (!CryptographicOperations.FixedTimeEquals(
                            Encoding.UTF8.GetBytes(storedPrev), Encoding.UTF8.GetBytes(expectedPrev)))
                        return $"Seat register chain broken at entry {seq}: previous-signature link does not match.";

                    var recomputed = ComputeSignature(row, storedPrev, key);
                    // Repo rule: constant-time on HMAC comparisons. Lengths are equal for two valid
                    // base64 SHA-256s; FixedTimeEquals returns false on a length mismatch anyway.
                    if (!CryptographicOperations.FixedTimeEquals(
                            Encoding.UTF8.GetBytes(recomputed), Encoding.UTF8.GetBytes(storedSig)))
                        return $"Seat register chain broken at entry {seq}: entry has been modified since it was written.";

                    expectedPrev = storedSig;
                }

                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[SEATS] Chain verification could not complete");
                // Do NOT report "intact" when we could not check — that would be a fabricated
                // assurance (DD rule). Say honestly that verification failed.
                return "Seat register chain could not be verified: " + SafeErrorText.ForSharedStore(ex, _logger);
            }
        }

        /// <summary>Row shape used for signing + verification. Mirrors the table columns that are signed.</summary>
        private sealed class SeatEventRow
        {
            public string Fingerprint { get; set; } = string.Empty;
            public string DisplayName { get; set; } = string.Empty;
            public string Alias { get; set; } = string.Empty;
            public string Event { get; set; } = string.Empty;
            public string EventUtc { get; set; } = string.Empty;
        }
    }
}
