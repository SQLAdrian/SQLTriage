/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Konscious.Security.Cryptography;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    // BM:RbacService.Class — role-based access control for users and OAuth providers
    /// <summary>
    /// Role-based access control service. Manages user-role mappings and OAuth
    /// provider configuration. Persists to Config/rbac-config.json and Config/rbac-users.json.
    ///
    /// In WPF mode, the local Windows user is treated as Admin (single-user desktop app).
    /// In Server Mode (Kestrel), RBAC is enforced via OAuth + cookie authentication.
    /// </summary>
    public class RbacService : IRbacEnforcementPostureAccessor
    {
        private readonly ILogger<RbacService> _logger;
        private readonly string _configPath;
        private readonly string _usersPath;
        private readonly object _lock = new();
        private RbacConfig _config = new();
        private List<RbacUser> _users = new();

        /// <summary>
        /// How the user store came off disk. NOT cosmetic: an empty <see cref="_users"/> means
        /// "no users configured" for a <see cref="ConfigLoadOutcome.Missing"/> file and "every
        /// account on this install is unreadable" for an <see cref="ConfigLoadOutcome.Unreadable"/>
        /// one, and those two must not produce the same security answer.
        /// </summary>
        private ConfigLoadOutcome _usersLoad = ConfigLoadOutcome.Missing;

        /// <summary>
        /// How <c>rbac-config.json</c> came off disk. The same discriminator the user store got,
        /// for the same reason and one round later: the expiry and the lapse report both read
        /// <c>_config.Enabled</c>, and a damaged config file yields defaults — <c>Enabled=false</c>,
        /// byte-identical to "the operator switched it off". Reasoning correctly over a fact that
        /// cannot be trusted is still reasoning over nothing.
        /// </summary>
        private ConfigLoadOutcome _configLoad = ConfigLoadOutcome.Missing;

        /// <summary>
        /// Path of the <c>.rejected-</c> copy taken when the store last failed to load, or
        /// <c>null</c> when no copy exists. See <see cref="DescribeStoreRecovery"/> — this is a
        /// measurement, and the recovery advice is composed from it rather than assumed.
        /// </summary>
        private string? _configQuarantine;

        private string? _usersQuarantine;

        /// <summary>The last enforcement posture reported to the log, so a lapse is announced when it happens rather than on every read.</summary>
        private string? _reportedPosture;

        /// <summary>
        /// The KIND of that last report, kept beside the key because the key alone cannot answer
        /// "did we just leave <see cref="PostureKind.Off"/>". The bootstrap-admin audit pair — one
        /// entry when the posture starts, one when it ends — is a statement about a TRANSITION, and
        /// a transition needs both ends. <c>null</c> means nothing has been reported yet, which is
        /// why a process that boots straight into Enforcing writes no "ended" entry for a posture it
        /// was never in.
        /// </summary>
        private PostureKind? _reportedKind;

        /// <summary>
        /// The audit sink, or <c>null</c> when the caller did not supply one (every test seam, and
        /// any host that builds this service without an audit log). Optional on purpose: a missing
        /// audit log must not stop RBAC loading, and <see cref="AuditLogService"/> depends on
        /// nothing in this class, so the reference is one-way and cannot cycle through DI.
        /// </summary>
        private readonly AuditLogService? _audit;

        /// <summary>
        /// INV-8h, SC-07. True when this service is constructed for a host that requires a proved local
        /// administrator on loopback (the Windows service, <c>--server</c>): the parameterless
        /// <see cref="DescribeEnforcementPosture()"/>, the startup report and the audit entry then carry
        /// <see cref="BootstrapAdminScopeLocalAdmins"/>. Set from the constructor, BEFORE the first
        /// report: that report fires inside the constructor, so a property set after construction could
        /// never precede it. The desktop's server mode shares the WPF instance (Desktop), whose report
        /// describes the window and stays true; its browser surfaces pass their own host's flag.
        /// Guard: <c>BootstrapPostureBannerRenderTests.The_service_host_startup_report_names_local_administrators</c>.
        /// </summary>
        private readonly bool _reportsForLocalAdministratorHost;

        /// <summary>Whether this instance reports for a host that requires a local administrator. See the field.</summary>
        public bool ReportsForLocalAdministratorHost => _reportsForLocalAdministratorHost;

        private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

        public RbacConfig Config
        {
            get { lock (_lock) return _config; }
        }

        public event Action? OnConfigChanged;

        /// <summary>
        /// The DI constructor. <paramref name="audit"/> is optional so every existing
        /// <c>new RbacService(logger)</c> call site keeps compiling and so a host without an audit
        /// log still builds; the container fills it because <c>AuditLogService</c> is a registered
        /// singleton (ServiceCollectionExtensions, WindowsServiceHost).
        /// </summary>
        /// <param name="host">The container's host flags (DI fills it; every shipped container registers one).
        /// Only its <see cref="HostEnvironmentInfo.LoopbackRequiresLocalAdministrator"/> is read, for the
        /// posture SENTENCE; it decides nothing.</param>
        public RbacService(ILogger<RbacService> logger, AuditLogService? audit = null, HostEnvironmentInfo? host = null)
            : this(logger,
                   Path.Combine(AppContext.BaseDirectory, "Config", "rbac-config.json"),
                   Path.Combine(AppContext.BaseDirectory, "Config", "rbac-users.json"),
                   audit,
                   host)
        {
        }

        // Test seam: lets callers point at arbitrary files (used by RbacServiceTests).
        public RbacService(ILogger<RbacService> logger, string configPath, string usersPath, AuditLogService? audit = null, HostEnvironmentInfo? host = null)
        {
            _logger = logger;
            _configPath = configPath;
            _usersPath = usersPath;
            _audit = audit;
            _reportsForLocalAdministratorHost = host?.LoopbackRequiresLocalAdministrator == true;
            LoadConfig();
            ResealStoredSecretsOnceAtLoad();
            LoadUsers();
            // I3 (lane bundle-u8-lan-sign-in): the sign-out store lives beside rbac-users.json, so a service over temp
            // paths has a temp store. Loaded here; written only at the first stamp or bump (SignOutGenerations).
            SignOutGenerations = new SignOutGenerations(
                Path.Combine(Path.GetDirectoryName(usersPath) ?? "", SignOutGenerations.FileName), logger);
            ReportEnforcementPosture("startup");
        }

        /// <summary>
        /// I3 (lane bundle-u8-lan-sign-in): the per-principal sign-out counters every sign-in ticket is stamped with and
        /// checked against. ONE per RbacService; UseSqlTriageAuth refuses a pipeline whose DI RbacService is another
        /// instance (one store per pipeline).
        /// </summary>
        internal SignOutGenerations SignOutGenerations { get; }

        // ── MUTATORS: the audit invariant (lane signin-onboarding-followups, I-3) ──────────
        //
        // Every PUBLIC method of this class that reaches SaveUsers or SaveConfig changes who can sign
        // in, or how. Each one takes a REQUIRED `string actor` and, after a SUCCESSFUL write and
        // OUTSIDE _lock, writes its own audit entry through _audit, naming the actor, the target and
        // the change (never a password or a hash). A refused or failed write writes none. The entry
        // is emitted HERE, not by the pages, so every caller (Settings, Onboarding, the REST API,
        // sign-in) is covered by one site and the compiler lists every caller of a new mutator.
        // Exempt from the actor parameter, by name: both RecordLogin overloads (the actor is fixed,
        // "sign-in auto-create (<provider>)") and ValidateLocalLogin (it writes LastLogin only, which
        // is deliberately not audited). The records this class hands out are COPIES, and the records
        // it stores are copies, so UpdateUser can diff what it is given against what it holds.
        // Censused from the compiled IL by RbacAuditCompletenessTests.

        // ── Configuration ────────────────────────────────────────────────

        /// <summary>
        /// Replaces the stored RBAC configuration.
        ///
        /// <para><b>Refused, by default, when <c>rbac-config.json</c> exists and did not load.</b>
        /// In that state <see cref="Config"/> is <see cref="RbacConfig"/> defaults, so anything a
        /// caller built from it — a Settings form pre-filled from those defaults, Onboarding
        /// mutating one field of them — is this code's guess about the operator's intent, and
        /// persisting it records the guess as their choice and destroys the damaged file that was
        /// the only evidence otherwise. Measured on 2026-08-04: the Enable-RBAC checkbox bound
        /// <c>@bind:after="SaveRbacConfig"</c>, so one click did it.</para>
        ///
        /// <para>The escape is <see cref="StoreWriteIntent.ReplaceUnreadableStore"/>, and it is the
        /// operator's to give, not a caller's to assume: the page must have told them the file is
        /// unreadable, that the values in front of them are defaults, and that saving overwrites it.
        /// That keeps the repair path the enforcement banner advertises — "re-enter the settings and
        /// save, which rewrites it" — while closing the accidental one.</para>
        ///
        /// <para>Returns rather than throws: a Blazor <c>@bind:after</c> handler that throws takes
        /// the circuit down. A caller that ignores the result still gets the safe behaviour, which
        /// is the point of putting the guard here instead of at each control.</para>
        /// </summary>
        public StoreWriteOutcome UpdateConfig(RbacConfig config, string actor,
                                              StoreWriteIntent intent = StoreWriteIntent.FromLoadedStore)
        {
            var outcome = UpdateConfigCore(config, intent, out var before, out var after);
            if (outcome == StoreWriteOutcome.Saved)
                _audit?.LogConfigurationChange("RBAC", "updated", before, after, actor);
            return outcome;
        }

        /// <summary>
        /// The guarded write behind <see cref="UpdateConfig"/> and <see cref="EnableLocalPasswordSignIn"/>,
        /// with no audit of its own, so each public caller writes exactly ONE entry. <paramref name="before"/>
        /// says what it actually knows: when the file did not load there is no prior value, and a summary
        /// of the defaults would attribute to the operator a state they never chose.
        /// </summary>
        private StoreWriteOutcome UpdateConfigCore(RbacConfig config, StoreWriteIntent intent,
                                                   out string before, out string after)
        {
            before = string.Empty;
            after = string.Empty;
            lock (_lock)
            {
                // Checked BEFORE _config is replaced, not just before the write: a refused save must
                // leave this service reporting the same thing it reported a moment ago, or the
                // banner and the log start describing a configuration that exists nowhere.
                if (ConfigFileHelper.WouldOverwriteUnreadStore(_configLoad, intent))
                {
                    _logger.LogWarning(
                        "[RBAC] Refused to overwrite {Path}: it exists and did not load ({Outcome}), so the "
                        + "configuration offered for saving descends from built-in defaults rather than from "
                        + "anything this process read. The file is unchanged.",
                        _configPath, _configLoad);
                    return StoreWriteOutcome.RefusedStoreUnreadable;
                }

                // Seal every [StoredSecret] field (the OAuth client secrets) before persisting, through the
                // ONE sealer, so the field set is the model's marks (StoredSecretCensusTests). A secret that
                // cannot be protected on this machine stops the save HERE, before _config or the file changes
                // (lane sweep2-sec1): until then Encrypt returned "" on a total failure and it was written
                // over the stored secret. Censused by CredentialProtectionCallerCensusTests.
                try
                {
                    StoredSecretSealer.Seal(config, _logger, "RBAC", _configPath);
                }
                catch (CredentialProtectionException)
                {
                    // The sealer logged the field, never the value.
                    _logger.LogWarning(
                        "[RBAC] Did not write {Path}: a value in it could not be encrypted on this machine, so nothing "
                        + "was written and the file keeps the values it had.", _configPath);
                    return StoreWriteOutcome.RefusedValueNotProtectable;
                }

                // No carry-over of anything the incoming config does not carry. There used to be
                // one — `config.BootstrapCompletedUtc ??= _config.BootstrapCompletedUtc` — because
                // Settings.SaveRbacConfig builds a fresh RbacConfig from the form fields, so a
                // save would otherwise have cleared the latch that expired the remote bootstrap
                // grant. That whole mechanism is gone with the grant it expired: bootstrap
                // eligibility is now the caller's socket address and nothing persisted, so there
                // is no stored security fact here for a save to drop.
                before = IsConfigStoreDamagedLocked()
                    ? $"(unknown: {_configPath} exists and did not load, so no prior value was read)"
                    : DescribeConfigForAudit(_config);
                var previous = _config;
                _config = config;
                if (!SaveConfig(intent))
                {
                    // Same rollback rule as the user mutators: the file did not change, so neither
                    // does what this process reports. Without it, Settings showed the new posture,
                    // the log announced it, and a restart silently reverted the lot.
                    _config = previous;
                    return StoreWriteOutcome.WriteFailed;
                }
                after = DescribeConfigForAudit(_config);
            }
            ReportEnforcementPosture("configuration saved");
            OnConfigChanged?.Invoke();
            return StoreWriteOutcome.Saved;
        }

        /// <summary>
        /// Turns local password sign-in on through UpdateConfig's guarded write, offering it a COPY so a refused
        /// save leaves _config exactly as it was (the contract at UpdateConfig's head).
        /// Pinned by OnboardingFirstAdminSignInTests.
        /// </summary>
        public StoreWriteOutcome EnableLocalPasswordSignIn(string actor)
        {
            RbacConfig copy;
            lock (_lock)
            {
                if (_config.LocalPassword.Enabled) return StoreWriteOutcome.NothingToWrite;
                // DEEP copy through this store's own serializer: UpdateConfig encrypts OAuth secrets IN PLACE.
                copy = JsonSerializer.Deserialize<RbacConfig>(JsonSerializer.Serialize(_config, _jsonOptions), _jsonOptions)!;
            }
            copy.LocalPassword.Enabled = true;
            // outside _lock: the core raises posture + OnConfigChanged outside its own lock. The core,
            // not UpdateConfig, so this change is audited ONCE (RbacAuditCompletenessTests).
            var outcome = UpdateConfigCore(copy, StoreWriteIntent.FromLoadedStore, out var before, out var after);
            if (outcome == StoreWriteOutcome.Saved)
                _audit?.LogConfigurationChange("RBAC", "updated", before, after, actor);
            return outcome;
        }

        /// <summary>
        /// Every leaf of <see cref="RbacConfig"/> as <c>Path=value</c>, walked by REFLECTION so a field
        /// added to the model is in the audit record without anyone remembering to add it. Skips every
        /// property named <c>ClientSecret</c>: a secret never enters the audit log, encrypted or not.
        /// Replaces the hand-written Settings summary, which omitted Windows.Enabled,
        /// Windows.AllowedDomains and LocalPassword.Enabled, so ticking Local passwords wrote an
        /// audit line whose old and new values were identical. Pinned by RbacAuditCompletenessTests.
        /// </summary>
        public static string DescribeConfigForAudit(RbacConfig config)
        {
            var parts = new List<string>();
            DescribeLeaves(config, string.Empty, parts, depth: 0);
            return string.Join(", ", parts);
        }

        private static void DescribeLeaves(object? node, string prefix, List<string> parts, int depth)
        {
            if (node == null) { parts.Add(prefix.TrimEnd('.') + "=(null)"); return; }
            var props = node.GetType()
                .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
                .OrderBy(p => p.MetadataToken);
            foreach (var p in props)
            {
                if (p.Name == "ClientSecret") continue;
                var value = p.GetValue(node);
                var path = prefix + p.Name;
                var type = p.PropertyType;
                if (type == typeof(string) || type.IsPrimitive || type.IsEnum || Nullable.GetUnderlyingType(type) != null
                    || type == typeof(DateTime) || type == typeof(decimal))
                    parts.Add(path + "=" + (value?.ToString() ?? string.Empty));
                else if (value is System.Collections.IEnumerable items)
                    parts.Add(path + "=[" + string.Join(",", items.Cast<object?>().Select(i => i?.ToString())) + "]");
                else if (depth < 4)
                    DescribeLeaves(value, path + ".", parts, depth + 1);
            }
        }

        /// <summary>
        /// The file path this service reads its configuration from, so a page that has to tell an
        /// operator WHICH file did not load can name it instead of guessing at a layout. Read-only.
        /// </summary>
        public string ConfigPath => _configPath;

        /// <summary>
        /// Reads the RBAC config straight off disk without building a service.
        ///
        /// <para>Both hosts need it BEFORE the DI container exists: whether Windows auth is on
        /// decides whether the HTTPS listener must be pinned to HTTP/1.1, and Kestrel is
        /// configured before <c>builder.Build()</c>. Read-only; returns defaults on any failure.</para>
        ///
        /// <para><b>Deliberately outcome-BLIND, reviewed 2026-08-04 when the write guard went out to
        /// the other config stores.</b> The guard is about writes, and this method has none — it is
        /// the only <c>ConfigFileHelper.Load</c> caller in the codebase with no save anywhere near
        /// it. Under damage it returns defaults, Windows auth reads as off, and the listener is not
        /// pinned to HTTP/1.1; that agrees with the rest of the process, which has loaded the same
        /// damaged file and is also treating every provider as off, and it is the same transport
        /// configuration a genuinely unconfigured install gets. The service instance separately
        /// records the real outcome and the Settings banner says the file did not load. Making this
        /// discriminate would add a second, earlier voice on the same fact for no decision it
        /// changes.</para>
        /// </summary>
        public static RbacConfig PeekConfig(string? configPath = null)
        {
            var path = configPath ?? Path.Combine(AppContext.BaseDirectory, "Config", "rbac-config.json");
            try
            {
                return ConfigFileHelper.Load<RbacConfig>(path, _jsonOptions) ?? new RbacConfig();
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[Auth] Could not read {Path} — assuming an unconfigured install", path);
                return new RbacConfig();
            }
        }

        private void LoadConfig()
        {
            try
            {
                // The REPORTING overload, for the same reason the user store uses it. Every answer
                // this service gives about the operator's intent — is RBAC switched on, which
                // sign-in providers did they configure — is read out of this object, and the plain
                // overload hands back defaults for four different reasons without saying which.
                // A damaged file then reads as a deliberate "off", and the Settings banner and the
                // log both say so on this discriminator rather than on Enabled alone.
                _config = ConfigFileHelper.Load<RbacConfig>(_configPath, _jsonOptions, out _configLoad, out _configQuarantine);
                _logger.LogInformation("RBAC config loaded: Enabled={Enabled}, Google={Google}, Microsoft={Microsoft} (store: {Outcome})",
                    _config.Enabled, _config.Google.Enabled, _config.Microsoft.Enabled, _configLoad);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load RBAC config");
                _config = new();
                _configLoad = ConfigLoadOutcome.Unreadable;
            }
        }

        /// <summary>Set once this store has ATTEMPTED its load-time re-seal (the service is a singleton: once per process).</summary>
        private int _resealAttempted;

        /// <summary>
        /// I-S (S2, ruling R-M2): an OAuth client secret left in plain text in <c>rbac-config.json</c> is sealed at the
        /// first clean load, through the ONE shared shape <see cref="StoredSecretSealer.ResealAtLoad{T}"/>: a deep copy
        /// through this store's own serializer (as <see cref="EnableLocalPasswordSignIn"/> takes one) is sealed, checked,
        /// swapped in under <see cref="_lock"/> and written by <see cref="SaveConfig"/>; a refused or failed write puts
        /// the previous config back. Only when the file LOADED. No posture report, no event, no audit row: nothing about
        /// who can sign in changed. Pinned by StoredSecretResealAtLoadTests.
        /// </summary>
        private void ResealStoredSecretsOnceAtLoad()
        {
            if (_configLoad != ConfigLoadOutcome.Loaded) return;
            StoredSecretSealer.ResealAtLoad(ref _resealAttempted, _config,
                loaded => JsonSerializer.Deserialize<RbacConfig>(JsonSerializer.Serialize(loaded, _jsonOptions), _jsonOptions)!,
                CommitResealedConfig, _logger, "RBAC", _configPath);
        }

        private bool CommitResealedConfig(RbacConfig sealedCopy)
        {
            lock (_lock)
            {
                var previous = _config;
                _config = sealedCopy;
                if (SaveConfig(StoreWriteIntent.FromLoadedStore)) return true;
                _config = previous;
                return false;
            }
        }

        /// <summary>
        /// The write chokepoint for <c>rbac-config.json</c>. The intent is a REQUIRED parameter, not
        /// an optional one, so a future mutator cannot reach the disk without stating which kind of
        /// write it is — it will not compile. See <see cref="StoreWriteIntent"/>.
        /// </summary>
        private bool SaveConfig(StoreWriteIntent intent)
        {
            // Second statement of the same guard, on purpose. UpdateConfig checks it before touching
            // _config so a refusal leaves the service coherent; this one is the guarantee that holds
            // for whatever calls SaveConfig next, written by whoever writes it.
            if (ConfigFileHelper.WouldOverwriteUnreadStore(_configLoad, intent))
            {
                _logger.LogWarning("[RBAC] Refused to write {Path} over an unreadable store ({Outcome})",
                    _configPath, _configLoad);
                return false;
            }

            try
            {
                ConfigFileHelper.Save(_configPath, _config, _jsonOptions);

                // The file on disk is now this object, written whole — so an operator who repaired
                // a damaged config through the UI clears the banner without a restart. Mirrors
                // SaveUsers. NOT set when the write throws: a failed save leaves the damage intact
                // and the lapse must keep saying so.
                _configLoad = ConfigLoadOutcome.Loaded;
                _logger.LogInformation("RBAC config saved");
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save RBAC config");
                return false;
            }
        }

        // ── User Management ──────────────────────────────────────────────

        /// <summary>
        /// The user list, as COPIES. It used to be <c>_users.ToList()</c>, a shallow copy of live
        /// records: Settings mutated an element and then called <see cref="UpdateUser"/>, so the
        /// store had already changed before the write was asked for, UpdateUser could not tell old
        /// from new, and its rollback restored the same mutated object. Pinned by
        /// RbacAuditCompletenessTests.
        /// </summary>
        public List<RbacUser> GetUsers()
        {
            lock (_lock) return _users.Select(CloneUser).ToList();
        }

        public RbacUser? GetUserByEmail(string email)
        {
            lock (_lock)
            {
                var user = _users.FirstOrDefault(u =>
                    u.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
                return user == null ? null : CloneUser(user);
            }
        }

        // ── Identity matching ────────────────────────────────────────────
        //
        // Match by (provider-class, key), never by the shape of the string. See AuthProviders
        // for why: a UPN-form Windows account and a Google address can be byte-identical and
        // are different principals.

        /// <summary>
        /// True when a stored user record is the same principal as an incoming
        /// (provider, key, sid) identity.
        ///
        /// <para>SID wins when both sides have one — account names get renamed, SIDs do not.
        /// A record with a SID that does NOT match is rejected outright rather than falling
        /// back to the name, because a name collision after a rename is exactly the case the
        /// SID exists to disambiguate.</para>
        /// </summary>
        private static bool IsSamePrincipal(RbacUser user, string provider, string key, string? sid)
        {
            if (AuthProviders.ClassOf(user.Provider) != AuthProviders.ClassOf(provider))
                return false;

            if (AuthProviders.IsWindows(provider))
            {
                if (!string.IsNullOrEmpty(user.Sid) && !string.IsNullOrEmpty(sid))
                    return string.Equals(user.Sid, sid, StringComparison.OrdinalIgnoreCase);

                return WindowsIdentityKey.Equal(user.Email, key);
            }

            return user.Email.Equals(key, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Finds the user record for an incoming identity, matched by provider class.
        /// Returns null when no record matches — which under RequireExplicitAccess is a denial.
        /// </summary>
        public RbacUser? FindUser(string provider, string key, string? sid = null)
        {
            lock (_lock)
            {
                var user = _users.FirstOrDefault(u => IsSamePrincipal(u, provider, key, sid));
                return user == null ? null : CloneUser(user);   // a copy: see GetUsers
            }
        }

        /// <summary>
        /// Adds a user. Returns what happened, so a caller cannot write an audit record for a change
        /// that did not reach the disk — <c>Settings.AddRbacUser</c> did exactly that until this
        /// returned anything, logging "Added x as admin" while the store refused the write.
        /// </summary>
        public StoreWriteOutcome AddUser(RbacUser user, string actor)
        {
            var record = CloneUser(user);   // the store holds its own copy; the caller's object stays theirs
            lock (_lock)
            {
                // Refused before the in-memory list is touched, so a refusal leaves no phantom
                // account that this process would go on authorizing until the next restart.
                if (ConfigFileHelper.WouldOverwriteUnreadStore(_usersLoad, StoreWriteIntent.FromLoadedStore))
                {
                    _logger.LogWarning("[RBAC] Refused to add {Principal}: the user store did not load ({Outcome})",
                        user.Email, _usersLoad);
                    return StoreWriteOutcome.RefusedStoreUnreadable;
                }

                // Prevent duplicates within the same provider class. Deliberately NOT a plain
                // string compare across all users: MSI\adrian (windows) and adrian@x.com (google)
                // are different principals and both are allowed to exist.
                if (_users.Any(u => IsSamePrincipal(u, user.Provider, user.Email, user.Sid)))
                {
                    _logger.LogWarning("User {Principal} already exists for provider {Provider}",
                        user.Email, user.Provider);
                    return StoreWriteOutcome.NothingToWrite;
                }
                _users.Add(record);
                if (!SaveUsers(StoreWriteIntent.FromLoadedStore))
                {
                    // Rolled back — see the class rule on SaveUsers. The account is not on disk, so
                    // this process must not go on authorizing it: an admin added during a full disk
                    // would work until the next restart and then be gone, which is the worst of the
                    // three possible states to hand an operator.
                    _users.Remove(record);
                    return StoreWriteOutcome.WriteFailed;
                }
            }
            _logger.LogInformation("Added RBAC user: {Principal} ({Provider}) as {Role}",
                record.Email, record.Provider, record.Role);
            ReportEnforcementPosture("user added");
            _audit?.LogUserAdded(actor, record.Email, record.Role);
            return StoreWriteOutcome.Saved;
        }

        /// <summary>
        /// The shortest password a LOCAL-provider account accepts. ONE constant, read by Onboarding's
        /// first administrator, the Settings add form and its Set password action, and by the
        /// refusals in <see cref="AddLocalUser"/> and <see cref="SetInitialLocalPassword"/>, so a page
        /// and the service cannot disagree about it.
        /// </summary>
        public const int MinimumLocalPasswordLength = 12;

        /// <summary>
        /// Creates a LOCAL-provider account WITH its password, in ONE write.
        ///
        /// <para><b>Why one write.</b> Onboarding used to call <see cref="AddUser"/> and then
        /// <see cref="SetPassword"/>. Between the two the account was on disk with
        /// <c>PasswordHash: null</c>, and when the second write failed the page could only say "set it
        /// from Settings", naming a control that did not exist. Here the hash is computed BEFORE the
        /// lock (Argon2id is ~19 MiB of work) and the record goes to disk with it or not at all.</para>
        ///
        /// <para><b>Refused, writing nothing:</b> a provider other than <see cref="AuthProviders.Local"/>
        /// or an empty or short password (<see cref="StoreWriteOutcome.NothingToWrite"/>; callers
        /// validate first with <see cref="MinimumLocalPasswordLength"/>, and this is the backstop), a
        /// user store that did not load (<see cref="StoreWriteOutcome.RefusedStoreUnreadable"/>), and
        /// a principal that already exists (<see cref="StoreWriteOutcome.NothingToWrite"/>). A failed
        /// write (<see cref="StoreWriteOutcome.WriteFailed"/>) leaves no record in memory or on disk.
        /// The caller's object is not modified: the stored record is a copy carrying the hash.</para>
        ///
        /// <para>Pinned by RbacServiceTests and RbacDamagedStoreWriteTests.</para>
        /// </summary>
        public StoreWriteOutcome AddLocalUser(RbacUser user, string password, string actor)
        {
            if (user == null || !string.Equals(user.Provider, AuthProviders.Local, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("[RBAC] Refused a local-account create for a non-local provider ({Provider})", user?.Provider);
                return StoreWriteOutcome.NothingToWrite;
            }
            if (string.IsNullOrEmpty(password) || password.Length < MinimumLocalPasswordLength)
            {
                _logger.LogWarning("[RBAC] Refused a local-account create for {Principal}: the password is shorter than {Min} characters",
                    user.Email, MinimumLocalPasswordLength);
                return StoreWriteOutcome.NothingToWrite;
            }

            var record = CloneUser(user);
            record.Provider = AuthProviders.Local;
            record.PasswordHash = HashPassword(password);

            lock (_lock)
            {
                if (ConfigFileHelper.WouldOverwriteUnreadStore(_usersLoad, StoreWriteIntent.FromLoadedStore))
                {
                    _logger.LogWarning("[RBAC] Refused to add {Principal}: the user store did not load ({Outcome})",
                        record.Email, _usersLoad);
                    return StoreWriteOutcome.RefusedStoreUnreadable;
                }

                if (_users.Any(u => IsSamePrincipal(u, record.Provider, record.Email, record.Sid)))
                {
                    _logger.LogWarning("User {Principal} already exists for provider {Provider}", record.Email, record.Provider);
                    return StoreWriteOutcome.NothingToWrite;
                }

                _users.Add(record);
                if (!SaveUsers(StoreWriteIntent.FromLoadedStore))
                {
                    _users.Remove(record);   // the SaveUsers class rule: memory equals disk
                    return StoreWriteOutcome.WriteFailed;
                }
            }
            _logger.LogInformation("Added RBAC user with a password: {Principal} (local) as {Role}", record.Email, record.Role);
            ReportEnforcementPosture("user added");
            _audit?.LogUserAdded(actor, record.Email, record.Role);   // one entry; the password is never named
            return StoreWriteOutcome.Saved;
        }

        /// <summary>
        /// Gives a LOCAL-provider account that has NO password its first one. Set-once, by ruling
        /// (SIGN-D1c = B, 2026-09-25): it never replaces a password, and the limit lives HERE, not in
        /// the Settings render, so a crafted event or a future caller cannot turn it into a reset.
        ///
        /// <para><b>Refused, writing nothing:</b> a user store that did not load
        /// (<see cref="StoreWriteOutcome.RefusedStoreUnreadable"/>); no record with that
        /// <see cref="RbacUser.Id"/> (matched by Id ONLY, never by Email: an email can equal another
        /// record's Id string); a record whose provider is not <see cref="AuthProviders.Local"/>; a
        /// record that already has a hash; an empty or short password. Every refusal after the store
        /// check returns <see cref="StoreWriteOutcome.NothingToWrite"/> rather than a new value of the
        /// shared <see cref="StoreWriteOutcome"/> enum, which every config store consumes. A failed
        /// write restores the previous (empty) hash in memory.</para>
        ///
        /// <para>Pinned by RbacServiceTests and RbacDamagedStoreWriteTests.</para>
        /// </summary>
        public StoreWriteOutcome SetInitialLocalPassword(string id, string password, string actor)
        {
            if (string.IsNullOrEmpty(password) || password.Length < MinimumLocalPasswordLength)
                return StoreWriteOutcome.NothingToWrite;

            var hash = HashPassword(password);
            string target;
            lock (_lock)
            {
                if (ConfigFileHelper.WouldOverwriteUnreadStore(_usersLoad, StoreWriteIntent.FromLoadedStore))
                {
                    _logger.LogWarning("[RBAC] Refused to set a password for {Id}: the user store did not load ({Outcome})",
                        id, _usersLoad);
                    return StoreWriteOutcome.RefusedStoreUnreadable;
                }

                var user = _users.FirstOrDefault(u => string.Equals(u.Id, id, StringComparison.Ordinal));
                if (user == null) return StoreWriteOutcome.NothingToWrite;

                if (!string.Equals(user.Provider, AuthProviders.Local, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("[RBAC] Refused to set a password for {Principal}: provider {Provider} is not local",
                        user.Email, user.Provider);
                    return StoreWriteOutcome.NothingToWrite;
                }

                if (!string.IsNullOrEmpty(user.PasswordHash))
                {
                    _logger.LogWarning("[RBAC] Refused to set a password for {Principal}: it already has one, and this write never replaces a password",
                        user.Email);
                    return StoreWriteOutcome.NothingToWrite;
                }

                var previous = user.PasswordHash;
                user.PasswordHash = hash;
                if (!SaveUsers(StoreWriteIntent.FromLoadedStore))
                {
                    user.PasswordHash = previous;   // the SaveUsers class rule: memory equals disk
                    return StoreWriteOutcome.WriteFailed;
                }
                _logger.LogInformation("Initial password set for local user: {Principal}", user.Email);
                target = user.Email;
            }
            ReportEnforcementPosture("password set");
            _audit?.LogUserUpdated(actor, target, "Password", "(none)", "(set)");   // never the value
            return StoreWriteOutcome.Saved;
        }

        /// <summary>A field-wise copy of a stored record, the same fields <c>Settings.RefuseIfItStrandsTheInstall</c> copies plus the timestamps.</summary>
        private static RbacUser CloneUser(RbacUser u) => new()
        {
            Id = u.Id,
            Email = u.Email,
            DisplayName = u.DisplayName,
            Provider = u.Provider,
            Sid = u.Sid,
            Role = u.Role,
            Enabled = u.Enabled,
            CreatedAt = u.CreatedAt,
            LastLogin = u.LastLogin,
            PasswordHash = u.PasswordHash,
            LastReviewedAt = u.LastReviewedAt,
            LastReviewedBy = u.LastReviewedBy,
        };

        public StoreWriteOutcome UpdateUser(RbacUser user, string actor)
        {
            List<(string Field, string Old, string New)> changes;
            string target;
            lock (_lock)
            {
                if (ConfigFileHelper.WouldOverwriteUnreadStore(_usersLoad, StoreWriteIntent.FromLoadedStore))
                {
                    _logger.LogWarning("[RBAC] Refused to update {Email}: the user store did not load ({Outcome})",
                        user.Email, _usersLoad);
                    return StoreWriteOutcome.RefusedStoreUnreadable;
                }

                var index = _users.FindIndex(u => u.Id == user.Id);
                if (index < 0) return StoreWriteOutcome.NothingToWrite;

                // The stored record is never a caller's object (GetUsers hands out copies and this
                // stores one), so this diff compares what was on disk with what is asked for.
                var previous = _users[index];
                var record = CloneUser(user);
                changes = AuditedChanges(previous, record);
                _users[index] = record;
                if (!SaveUsers(StoreWriteIntent.FromLoadedStore))
                {
                    _users[index] = previous;
                    return StoreWriteOutcome.WriteFailed;
                }
                target = record.Email;
                _logger.LogInformation("Updated RBAC user: {Email} → role={Role}, enabled={Enabled}",
                    record.Email, record.Role, record.Enabled);
            }
            ReportEnforcementPosture("user updated");
            foreach (var (field, old, @new) in changes)
                _audit?.LogUserUpdated(actor, target, field, old, @new);
            return StoreWriteOutcome.Saved;
        }

        // ── One-field writes by id (lane signin-onboarding-followups, fix round 1, brief section 9d F2) ──
        //
        // INVARIANT: a Settings action on one field changes only that field of the STORED record.
        // GetUsers hands out copies, and a copy the page loaded earlier can be stale: UpdateUser
        // replaces the whole record with it, so a row loaded before a password was set or a SID was
        // bound wiped that value on the next role change, enable toggle or "mark reviewed". These
        // three find the stored record by id and set their own field(s) and nothing else. Pinned by
        // RbacSettingsStaleRowTests (through the Settings handlers) and driven by
        // RbacAuditCompletenessTests (census rules 1 and 2). UpdateUser stays for the REST PUT route,
        // which rebuilds the record per request and carries the stored hash forward.

        /// <summary>
        /// Sets only <see cref="RbacUser.Role"/> of the stored record with this <paramref name="id"/>.
        /// Refuses a user store that did not load (<see cref="StoreWriteOutcome.RefusedStoreUnreadable"/>);
        /// <see cref="StoreWriteOutcome.NothingToWrite"/> when no record has that id; a failed write
        /// restores the old role in memory (<see cref="StoreWriteOutcome.WriteFailed"/>). Writes the one
        /// UserUpdated entry <see cref="AuditedChanges"/> gives for Role, and none when the role did not change.
        /// </summary>
        public StoreWriteOutcome ChangeUserRole(string id, string role, string actor)
        {
            List<(string Field, string Old, string New)> changes;
            string target;
            lock (_lock)
            {
                if (ConfigFileHelper.WouldOverwriteUnreadStore(_usersLoad, StoreWriteIntent.FromLoadedStore))
                {
                    _logger.LogWarning("[RBAC] Refused to change the role of {Id}: the user store did not load ({Outcome})",
                        id, _usersLoad);
                    return StoreWriteOutcome.RefusedStoreUnreadable;
                }

                var user = _users.FirstOrDefault(u => u.Id == id);
                if (user == null) return StoreWriteOutcome.NothingToWrite;

                var before = CloneUser(user);
                user.Role = role;
                changes = AuditedChanges(before, user);
                if (!SaveUsers(StoreWriteIntent.FromLoadedStore))
                {
                    user.Role = before.Role;   // the SaveUsers class rule: memory equals disk
                    return StoreWriteOutcome.WriteFailed;
                }
                target = user.Email;
                _logger.LogInformation("Changed the role of RBAC user {Email} to {Role} (by {Actor})", user.Email, user.Role, actor);
            }
            ReportEnforcementPosture("user role changed");
            foreach (var (field, old, @new) in changes)
                _audit?.LogUserUpdated(actor, target, field, old, @new);
            return StoreWriteOutcome.Saved;
        }

        /// <summary>
        /// Sets only <see cref="RbacUser.Enabled"/> of the stored record with this <paramref name="id"/>.
        /// Same refusals, rollback and audit rule as <see cref="ChangeUserRole"/>, for the Enabled field.
        /// </summary>
        public StoreWriteOutcome SetUserEnabled(string id, bool enabled, string actor)
        {
            List<(string Field, string Old, string New)> changes;
            string target;
            lock (_lock)
            {
                if (ConfigFileHelper.WouldOverwriteUnreadStore(_usersLoad, StoreWriteIntent.FromLoadedStore))
                {
                    _logger.LogWarning("[RBAC] Refused to enable or disable {Id}: the user store did not load ({Outcome})",
                        id, _usersLoad);
                    return StoreWriteOutcome.RefusedStoreUnreadable;
                }

                var user = _users.FirstOrDefault(u => u.Id == id);
                if (user == null) return StoreWriteOutcome.NothingToWrite;

                var before = CloneUser(user);
                user.Enabled = enabled;
                changes = AuditedChanges(before, user);
                if (!SaveUsers(StoreWriteIntent.FromLoadedStore))
                {
                    user.Enabled = before.Enabled;   // the SaveUsers class rule: memory equals disk
                    return StoreWriteOutcome.WriteFailed;
                }
                target = user.Email;
                _logger.LogInformation("Set RBAC user {Email} enabled={Enabled} (by {Actor})", user.Email, user.Enabled, actor);
            }
            ReportEnforcementPosture("user enabled or disabled");
            foreach (var (field, old, @new) in changes)
                _audit?.LogUserUpdated(actor, target, field, old, @new);
            return StoreWriteOutcome.Saved;
        }

        /// <summary>
        /// Sets only <see cref="RbacUser.LastReviewedAt"/> and <see cref="RbacUser.LastReviewedBy"/> of
        /// the stored record with this <paramref name="id"/>. Same refusals and rollback as
        /// <see cref="ChangeUserRole"/>. Writes NO UserUpdated entry: a review changes nobody's access
        /// (<see cref="AuditedChanges"/> leaves LastReviewed* out). Settings records the review with its
        /// own <c>LogUserAccessReviewed</c> call, as before.
        /// </summary>
        public StoreWriteOutcome MarkUserReviewed(string id, DateTime reviewedAtUtc, string reviewedBy, string actor)
        {
            lock (_lock)
            {
                if (ConfigFileHelper.WouldOverwriteUnreadStore(_usersLoad, StoreWriteIntent.FromLoadedStore))
                {
                    _logger.LogWarning("[RBAC] Refused to mark {Id} reviewed: the user store did not load ({Outcome})",
                        id, _usersLoad);
                    return StoreWriteOutcome.RefusedStoreUnreadable;
                }

                var user = _users.FirstOrDefault(u => u.Id == id);
                if (user == null) return StoreWriteOutcome.NothingToWrite;

                var oldAt = user.LastReviewedAt;
                var oldBy = user.LastReviewedBy;
                user.LastReviewedAt = reviewedAtUtc;
                user.LastReviewedBy = reviewedBy;
                if (!SaveUsers(StoreWriteIntent.FromLoadedStore))
                {
                    user.LastReviewedAt = oldAt;   // the SaveUsers class rule: memory equals disk
                    user.LastReviewedBy = oldBy;
                    return StoreWriteOutcome.WriteFailed;
                }
                _logger.LogInformation("Marked RBAC user {Email} reviewed (by {Actor})", user.Email, actor);
            }
            ReportEnforcementPosture("user access reviewed");
            return StoreWriteOutcome.Saved;
        }

        /// <summary>
        /// The fields of a user record that decide who can sign in, or as what: Role, Enabled,
        /// Provider, the identity key, the SID, and whether a password is set. NOT DisplayName,
        /// CreatedAt, LastLogin or LastReviewed*, which change nobody's access. A password is named
        /// only as "(none)", "(set)" or "(replaced)", never by value or hash.
        /// </summary>
        private static List<(string Field, string Old, string New)> AuditedChanges(RbacUser before, RbacUser after)
        {
            var changes = new List<(string, string, string)>();
            void Diff(string field, string? a, string? b)
            {
                if (!string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal))
                    changes.Add((field, a ?? string.Empty, b ?? string.Empty));
            }
            Diff("Role", before.Role, after.Role);
            Diff("Enabled", before.Enabled.ToString(), after.Enabled.ToString());
            Diff("Provider", before.Provider, after.Provider);
            Diff("Identity", before.Email, after.Email);
            Diff("Sid", before.Sid, after.Sid);
            var hadHash = !string.IsNullOrEmpty(before.PasswordHash);
            var hasHash = !string.IsNullOrEmpty(after.PasswordHash);
            if (hadHash != hasHash || (hadHash && !string.Equals(before.PasswordHash, after.PasswordHash, StringComparison.Ordinal)))
                changes.Add(("Password", hadHash ? "(set)" : "(none)", !hasHash ? "(none)" : hadHash ? "(replaced)" : "(set)"));
            return changes;
        }

        public StoreWriteOutcome RemoveUser(string id, string actor)
        {
            RbacUser user;
            lock (_lock)
            {
                if (ConfigFileHelper.WouldOverwriteUnreadStore(_usersLoad, StoreWriteIntent.FromLoadedStore))
                {
                    _logger.LogWarning("[RBAC] Refused to remove {Id}: the user store did not load ({Outcome})",
                        id, _usersLoad);
                    return StoreWriteOutcome.RefusedStoreUnreadable;
                }

                var found = _users.FirstOrDefault(u => u.Id == id);
                if (found == null) return StoreWriteOutcome.NothingToWrite;
                user = found;

                var at = _users.IndexOf(user);
                _users.Remove(user);
                if (!SaveUsers(StoreWriteIntent.FromLoadedStore))
                {
                    // The revoke did NOT happen. Restoring the record is the honest direction even
                    // though it is the less restrictive one: a removal held only in memory reverses
                    // itself at the next restart, so the operator would be told it failed while the
                    // account was actually locked out for the rest of the session and back
                    // afterwards. What this process enforces now equals what is on disk, and the
                    // caller is told to retry.
                    _users.Insert(at, user);
                    return StoreWriteOutcome.WriteFailed;
                }
                _logger.LogInformation("Removed RBAC user: {Email}", user.Email);
            }
            ReportEnforcementPosture("user removed");
            _audit?.LogUserRemoved(actor, user.Email, user.Role);
            return StoreWriteOutcome.Saved;
        }

        /// <summary>
        /// Records a login event for the given email. Creates a new user record
        /// with the default role if RequireExplicitAccess is false and the user
        /// doesn't exist yet.
        /// </summary>
        /// <returns>The user if login is allowed, null if denied.</returns>
        public RbacUser? RecordLogin(string email, string displayName, string provider)
            => RecordLogin(email, displayName, provider, null);

        /// <summary>
        /// Records a login for an identity key, matched by provider class.
        /// </summary>
        /// <param name="sid">
        /// Windows SID, when the authenticating scheme supplied one. Persisted on first sight
        /// and preferred over the account name on every later match, so a renamed account keeps
        /// its role instead of silently dropping to the default.
        /// </param>
        public RbacUser? RecordLogin(string email, string displayName, string provider, string? sid)
        {
            var key = AuthProviders.IsWindows(provider)
                ? WindowsIdentityKey.Normalize(email)
                : email;

            RbacUser result;
            var auditAutoCreate = false;
            lock (_lock)
            {
                var user = _users.FirstOrDefault(u => IsSamePrincipal(u, provider, key, sid));
                var autoCreated = false;

                if (user == null)
                {
                    if (_config.RequireExplicitAccess)
                    {
                        _logger.LogWarning("Login denied for {Principal} ({Provider}) — not in RBAC user list",
                            key, provider);
                        return null;
                    }

                    // Auto-create with default role
                    user = new RbacUser
                    {
                        Email = key,
                        DisplayName = displayName,
                        Provider = AuthProviders.IsWindows(provider) ? AuthProviders.Windows : provider,
                        Role = _config.DefaultRole,
                        CreatedAt = DateTime.UtcNow
                    };
                    _users.Add(user);
                    autoCreated = true;
                    _logger.LogInformation("Auto-created RBAC user: {Principal} as {Role}", key, user.Role);
                }

                if (!user.Enabled)
                {
                    _logger.LogWarning("Login denied for {Principal} — account disabled", key);
                    return null;
                }

                // Durability: bind the SID on first successful Windows sign-in.
                if (!string.IsNullOrEmpty(sid) && string.IsNullOrEmpty(user.Sid))
                {
                    user.Sid = sid;
                    _logger.LogInformation("Bound SID to RBAC user {Principal} — future matches survive a rename", key);
                }

                // Keep the stored key current when a SID match found a renamed account.
                if (AuthProviders.IsWindows(provider) && !string.IsNullOrEmpty(key)
                    && !WindowsIdentityKey.Equal(user.Email, key))
                {
                    _logger.LogInformation("RBAC user {Old} matched by SID under new name {New} — updating stored key",
                        user.Email, key);
                    user.Email = key;
                }

                user.LastLogin = DateTime.UtcNow;
                if (!string.IsNullOrEmpty(displayName))
                    user.DisplayName = displayName;

                // Deliberately NOT refused up front, and deliberately not returning null: this
                // method's answer is an authorization one and this change does not touch it. The
                // WRITE is refused, which is the whole exposure — an auto-created user persisted
                // over a store that did not load would delete every real account. What survives a
                // refusal is an in-memory record that dies at the next restart, on an install whose
                // enforcement has already lapsed for the same reason (see DescribeEnforcementLapse),
                // so nothing is being granted here that the damaged store was not already granting.
                var persisted = SaveUsers(StoreWriteIntent.FromLoadedStore);

                // Audited ONLY when the new account reached the disk (C-7): an in-memory record over
                // a refused store dies at the next restart and was never an account on this install.
                // The actor is fixed here: nobody chose this, a sign-in did. SID binding and renames
                // below are not audited (they follow a successful sign-in, not an operator choice).
                auditAutoCreate = autoCreated && persisted;
                result = CloneUser(user);
            }

            if (auditAutoCreate)
                _audit?.LogUserAdded("sign-in auto-create (" + result.Provider + ")", result.Email, result.Role);
            return result;
        }

        // ── Authorization Checks ─────────────────────────────────────────

        /// <summary>
        /// The raw permission matrix: role against permission, and nothing else. It does not know
        /// whether RBAC is being enforced, and it does not know whether this caller is entitled to
        /// the unconfigured-install bootstrap hatch. Both of those are the caller's job, which is
        /// why the only callers are the ones listed below.
        ///
        /// <para><b>PRIVATE since 2026-08-17, and the modifier IS the control.</b> From 2026-08-01
        /// to 2026-08-16, seven rounds of <c>RbacServerModeLockoutTests</c> tried to stop a shipped
        /// page spelling a call to this method in a way a text scan could not see. Each round closed
        /// a spelling; each was defeated by the next, because a text instrument can always be
        /// out-spelt. <c>private</c> ends the class by construction: a page cannot NAME this method,
        /// so there is no spelling left to hide. Every escape the census chased — the <c>@@</c>
        /// escape, an <c>@{ }</c> markup block, a raw string literal, a mid-line block comment, an
        /// interpolation hole, a namespace alias, a split <c>[Inject]</c>, a run-away <c>@*</c> —
        /// now fails to COMPILE with CS0122 rather than failing a test.</para>
        ///
        /// <para><b><c>internal</c> would not have done it.</b> <c>Pages/</c> and <c>Components/</c>
        /// compile into this same assembly, so an internal member is fully visible to every page.
        /// Only <c>private</c> puts the boundary where a page cannot reach.</para>
        ///
        /// <para>Callers, all of them: <see cref="IsAuthorized(string, string, AppUserState.BootstrapEligibilityProof)"/> — the one
        /// true gate, which every UI surface reaches through
        /// <see cref="AppUserState.IsAuthorized(string)"/> — and
        /// <see cref="EvaluateApiKeyPermission"/>, the API-key trust tier, which has its own note
        /// explaining why it is a different question.</para>
        /// </summary>
        private static bool HasPermission(string role, string permission)
        {
            // Normalise both inputs so callers with mixed casing are handled consistently.
            var normRole = role?.Trim().ToLowerInvariant() ?? "";
            var normPerm = permission?.Trim().ToLowerInvariant() ?? "";

            return normPerm switch
            {
                // Admin-only operations
                "settings" or "manage_servers" or "manage_users" or "manage_alerts"
                    => normRole == AppRoles.Admin,

                // Admin + Operator
                "execute_checks" or "run_scripts" or "export_data" or "acknowledge_alerts"
                    => normRole is AppRoles.Admin or AppRoles.Operator,

                // Everyone (including viewer)
                "view_dashboard" or "view_results" or "view_audit_log"
                    => true,

                // Unknown permissions default to admin-only
                _ => normRole == AppRoles.Admin
            };
        }

        /// <summary>
        /// The permission matrix, for the API-key REST tier and for nothing else.
        ///
        /// <para><b>Pages and components must never call this, and the reason is not style.</b> It
        /// is the raw matrix. It does not know whether RBAC is enforced, and it does not know
        /// whether the caller may use the unconfigured-install bootstrap hatch. A UI surface calling
        /// it would be answering its own authorization question from a table, which is exactly the
        /// defect <see cref="AppUserState.IsAuthorized(string)"/> exists to prevent. UI gates go
        /// through that method. Always. There is no exception and no allowlist.</para>
        ///
        /// <para><b>Why <c>/api</c> is a different question.</b> <see cref="ApiAuthorization"/> is a
        /// separate trust tier that has already decided the parts this method does not cover, in its
        /// own file and by its own rules: it resolves a principal from the store and refuses
        /// anything not <c>IsActive</c> before it asks the matrix at all, and it handles the
        /// bootstrap-equivalent case SEPARATELY and afterwards — an explicit branch requiring both a
        /// dormant install and a loopback address, skipped entirely on a fail-closed endpoint.
        /// Handing that caller the matrix hands it precisely the one part it has not already
        /// settled, so this is a narrowing, not a hatch.</para>
        ///
        /// <para><b><c>internal</c> rather than <c>private</c>, and that makes it the one remaining
        /// surface.</b> <see cref="ApiAuthorization"/> is a different file in the same assembly, so
        /// private is not available. Internal means a page technically COULD name this — which is
        /// why <c>RbacChokepointTests.NoShippedUiNamesTheApiKeyPermissionEvaluator</c> exists. That
        /// is one small lint on one named method, and it is proportionate for exactly that reason:
        /// the open-ended spelling war ended when <see cref="HasPermission"/> went private, and this
        /// is not a revival of it.</para>
        /// </summary>
        internal static bool EvaluateApiKeyPermission(string role, string permission)
            => HasPermission(role, permission);

        /// <summary>
        /// THE definition of "this caller may use the unconfigured-install bootstrap hatch", in one
        /// place. Three call sites used to spell it out by hand — the HTTP admission gate, the
        /// per-circuit <see cref="AppUserState"/>, and the <c>/auth/me</c> report — and one of them
        /// spelled it differently.
        ///
        /// <para><b>ONE term: the caller is on loopback.</b> A person on loopback already has the
        /// box — they can stop the service, edit <c>Config\rbac-users.json</c> and restart — so the
        /// hatch grants them no authority they lack; it removes an hour of downtime from the
        /// recovery path. It is unconditional, including under enforced RBAC, because break-glass
        /// has to survive enforcement or an operator who mis-configures RBAC has no way back. That
        /// is the lockout the L1/L2/L3 guards exist to prevent.</para>
        ///
        /// <para><b>There is no second term, and the history of the one there used to be is the
        /// reason.</b> <c>allowRemoteBootstrapAdmin</c> extended this to any unauthenticated client
        /// that could reach the listener, until some expiry closed it. Four rounds wrote that
        /// expiry and four were defeated, each by a state transition nobody had enumerated:</para>
        /// <list type="number">
        /// <item>No expiry at all. Measured with the flag on and RBAC ENFORCED: an unauthenticated
        ///   non-loopback caller was admitted, negotiated a Blazor circuit and was rendered ungated
        ///   controls on a fully configured install.</item>
        /// <item><c>&amp;&amp; !IsRbacEnforced()</c>. <see cref="IsRbacEnforced"/> is a RUNTIME,
        ///   FAIL-SAFE predicate that WITHHOLDS enforcement whenever the install looks unusable, so
        ///   that an operator cannot lock themselves out; read as an expiry its polarity inverts and
        ///   "this install looks unusable" starts to mean "admit anonymous strangers". Truncating
        ///   <c>rbac-users.json</c> reopened the door with no attacker and no operator action.</item>
        /// <item><c>Config.Enabled</c>. Not an expiry but a MIRROR of a switch: "over once RBAC is
        ///   on" is identically "back once RBAC is off". Measured with NO file damage of any kind —
        ///   a stranger from 192.168.10.32 got <c>/servers</c>, <c>/query</c>, <c>/settings</c>,
        ///   <c>/server-configuration</c>, <c>/audit-log</c> and <c>/service-management</c> at 200
        ///   and a live circuit.</item>
        /// <item>A written-down one-way latch, <c>bootstrapCompletedUtc</c>, raised by every RBAC
        ///   mutator. Defeated because <c>RecordLogin</c> is not one of them: with
        ///   <c>requireExplicitAccess=false</c> and <c>defaultRole=admin</c> — both first-class
        ///   Settings controls — an operator signs in through the shipped path, the install is
        ///   fully bootstrapped, and the latch is still null until some later settings save.</item>
        /// </list>
        ///
        /// <para>The fourth is the shape of the whole problem: a latch is only as good as every
        /// mutator remembering to raise it, and the comment claiming "one method so that a new
        /// mutator gets both or neither" was one enumeration short of true. A fifth guard would be
        /// a fifth enumeration of the same open-ended set, and this lane has now proved that shape
        /// unwinnable four separate times. So the grant is DELETED rather than guarded again: the
        /// flag, the latch and the machinery that expired it are gone from the model, the service,
        /// the Settings page and the config file.</para>
        ///
        /// <para><b>What that costs, stated plainly.</b> A headless server with no console cannot
        /// be bootstrapped from another machine over HTTP any more. It is administered over RDP or
        /// SSH like every other task on it — and from that session the browser is on loopback, so
        /// this arm covers it. What is no longer possible is bootstrapping the app from anywhere on
        /// the network with no credential at all, which was never distinguishable from the attack.</para>
        /// </summary>
        /// <param name="loopbackTrusted">
        /// <see cref="LoopbackTrust.Qualifies"/> for this caller: its SOCKET address is a loopback
        /// address and, on a host that requires one, a local-administrator proof is attached (INV-8h).
        /// Every call passes that call INLINE (or <see cref="AppUserState.IsLoopbackTrusted"/>, which is
        /// it); <c>LoopbackTrustCensusTests.Every_loopback_privilege_goes_through_LoopbackTrust</c> reads
        /// the IL and goes red on any other argument.
        /// </param>
        public bool IsBootstrapEligible(bool loopbackTrusted) => loopbackTrusted;

        /// <summary>
        /// True when <c>rbac-users.json</c> exists but did not yield its contents. Distinct from
        /// "no users": a MISSING file is a fresh install and is not damage.
        /// </summary>
        public bool IsUserStoreDamaged
        {
            get { lock (_lock) return IsUserStoreDamagedLocked(); }
        }

        /// <summary>
        /// True when <c>rbac-config.json</c> exists but did not yield its contents — so
        /// <c>_config</c> is <see cref="RbacConfig"/> defaults and everything it says about the
        /// operator's intent, <c>Enabled</c> included, is this code's guess rather than their
        /// choice. Distinct from "never configured": a MISSING file is a fresh install.
        /// </summary>
        public bool IsConfigStoreDamaged
        {
            get { lock (_lock) return IsConfigStoreDamagedLocked(); }
        }

        private bool IsUserStoreDamagedLocked()
            => _usersLoad is ConfigLoadOutcome.Unreadable or ConfigLoadOutcome.Empty;

        private bool IsConfigStoreDamagedLocked()
            => _configLoad is ConfigLoadOutcome.Unreadable or ConfigLoadOutcome.Empty;

        /// <summary>
        /// How to recover one of THIS service's two stores. A naming convenience over the register —
        /// <see cref="ConfigFileHelper.DescribeStoreRecovery"/> — which is where the sentence itself
        /// lives and is the only place it is written.
        ///
        /// <para>It started here, covering these two files. Extending the write guard to the other
        /// config stores on 2026-08-04 would have needed the same sentence in seven more services,
        /// which is the defect below with a bigger denominator, so the text moved to
        /// <c>ConfigFileHelper</c> and this became a two-line forward. Callers, tests and the
        /// Settings banner are unchanged.</para>
        ///
        /// <para><b>Why it exists.</b> Four surfaces — this service's lapse reason,
        /// <c>Settings.razor</c>, <c>Settings.razor.cs</c> and <c>Onboarding.razor</c> — each carried
        /// their own copy of "a copy of the unparseable one is kept beside it with a .rejected-
        /// suffix", unconditionally. The quarantine is NOT unconditional: an empty file is damage and
        /// gets no copy, because copying zero bytes preserves nothing. So on the 0-byte shape all
        /// four surfaces pointed the operator at a file that had never been written. Measured live by
        /// control higher up the page.</para>
        ///
        /// <para>Four copies of a sentence drift because nothing makes them agree. One register
        /// cannot: this is the same correction <see cref="DescribeEnforcementPosture"/> applied to
        /// the banner. The sentence is conditioned on <see cref="_configQuarantine"/> /
        /// <see cref="_usersQuarantine"/>, which are what <c>ConfigFileHelper</c> actually did, not
        /// what it usually does.</para>
        /// </summary>
        /// <param name="forConfigStore">true for rbac-config.json, false for rbac-users.json.</param>
        public string DescribeStoreRecovery(bool forConfigStore)
        {
            lock (_lock)
                return ConfigFileHelper.DescribeStoreRecovery(
                    forConfigStore ? _configLoad : _usersLoad,
                    forConfigStore ? _configQuarantine : _usersQuarantine);
        }

        /// <summary>
        /// Returns the role for the current desktop user (WPF mode = always Admin).
        /// </summary>
        public string GetDesktopUserRole() => AppRoles.Admin;

        /// <summary>
        /// True when RBAC enforcement is active. THREE conditions, all required:
        /// <list type="number">
        /// <item>the feature is explicitly enabled;</item>
        /// <item>at least one enabled Admin user exists;</item>
        /// <item>at least one USABLE way to sign in as that admin is configured.</item>
        /// </list>
        ///
        /// <para>Condition 3 is the lockout guard (L1). Without it, flipping Enabled with one
        /// admin and no sign-in method closed every gate — including Settings, the only page
        /// that can undo the change — leaving the install recoverable only by deleting
        /// Config/rbac-users.json on disk. Adrian was one click from that on 2026-08-01.</para>
        ///
        /// <para>This is a fail-SAFE, not a policy: it only ever WITHHOLDS enforcement in a
        /// state where enforcement is unusable, so it is strictly narrower than the dormancy
        /// that already existed. It cannot be bypassed by a UI path that forgot to check.</para>
        ///
        /// <para><b>Therefore: never compose this into an authorization decision.</b> A predicate
        /// whose failure mode is "grant less enforcement" becomes "grant more access" the instant
        /// it is read as a permission term. <see cref="IsBootstrapEligible"/> did exactly that for
        /// one round and turned a truncated file into an open door. It does not call this at all
        /// now, and cannot: it reads one socket-level fact and nothing off disk.</para>
        ///
        /// <para>Answered as "switched on, and nothing lapsed" so this and
        /// <see cref="DescribeEnforcementLapse"/> cannot disagree — the state that the UI reports
        /// and the state the gates act on are one register.</para>
        /// </summary>
        public bool IsRbacEnforced()
        {
            lock (_lock) return _config.Enabled && DescribeEnforcementLapse().Count == 0;
        }

        /// <summary>
        /// Why this install is not enforcing RBAC when it should be, or when it cannot say. Empty
        /// means either enforcing, or deliberately switched off — both states the operator chose.
        ///
        /// <para>This exists because the fail-safe above is silent. Enforcement can lapse with no
        /// operator action at all: a half-written user store, a disabled sign-in provider, an OAuth
        /// client secret that expired on a calendar the install knows nothing about. Before
        /// 2026-08-03 the only place that showed was the <c>enforced</c> field of <c>/auth/me</c>,
        /// which nobody reads on a normal day. A security posture that changes quietly because a
        /// file got truncated is the defect; the door it opened was the symptom. The Settings page
        /// renders these strings as a banner and
        /// <see cref="ReportEnforcementPosture"/> writes them to the log on every transition.</para>
        ///
        /// <para><b>The config file is checked BEFORE what the config says</b>, because
        /// "switched off is not a lapse" is only sound when the switch was actually read. A damaged
        /// <c>rbac-config.json</c> yields <see cref="RbacConfig"/> defaults, <c>Enabled=false</c>,
        /// indistinguishable from an operator who turned it off — and the early return below then
        /// reports "nothing to see" about an install running on a configuration nobody wrote. The
        /// boundary still holds in that state — the hatch's flag reads false with the rest of the
        /// defaults, so a non-loopback caller gets no eligibility and is refused like any other
        /// anonymous caller — which makes this fail-SILENT rather than fail-open; but
        /// "the install says when it stops enforcing" is the deliverable, and an install that
        /// cannot read its own configuration must say so rather than infer consent from it.</para>
        /// </summary>
        public IReadOnlyList<string> DescribeEnforcementLapse()
        {
            lock (_lock)
            {
                var reasons = new List<string>();

                if (IsConfigStoreDamagedLocked())
                {
                    reasons.Add(
                        $"The access-control configuration ({_configPath}) exists but did not load ({_configLoad}). "
                        + "This process is running on built-in defaults, which means access control is OFF and "
                        + "every sign-in method is off — whatever the file was meant to say. Nothing here can tell "
                        + "you what the operator configured, so nothing here should be read as their choice. "
                        + DescribeStoreRecovery(forConfigStore: true)
                        + " Or re-enter the settings and save, which rewrites it.");
                    return reasons;
                }

                // Switched off is not a lapse — there is nothing to have fallen out of. Sound only
                // because the check above established that this IS the operator's switch.
                if (!_config.Enabled) return reasons;

                if (IsUserStoreDamagedLocked())
                    reasons.Add(
                        $"The user store ({_usersPath}) exists but did not load ({_usersLoad}). "
                        + "Every account, role and password hash on this install is missing from this process, "
                        + "so nobody can be recognised and RBAC cannot be enforced. "
                        + DescribeStoreRecovery(forConfigStore: false));
                else if (!HasEnabledAdmin(_users))
                    reasons.Add(
                        "No enabled Admin user exists, so enforcing RBAC would lock everyone out. Add an Admin account.");
                else if (!HasUsableLoginProvider(_config, _users))
                    reasons.Add(
                        "No enabled Admin can sign in with the sign-in methods currently configured — "
                        + DescribeSignInGap()
                        + " Until an Admin can sign in, enforcing RBAC would lock everyone out, so it is not enforced.");

                return reasons;
            }
        }

        /// <summary>
        /// Names the specific reason no admin can sign in, so the banner says what to fix rather
        /// than that something is wrong. Called under <c>_lock</c>.
        /// </summary>
        private string DescribeSignInGap()
        {
            var admins = _users
                .Where(u => u.Enabled && string.Equals(u.Role, AppRoles.Admin, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (admins.Any(u => AuthProviders.IsWindows(u.Provider)) && !_config.Windows.Enabled)
                return "an Admin holds a Windows account but Windows authentication is switched off.";

            if (admins.Any(u => !AuthProviders.IsWindows(u.Provider)))
            {
                if (_config.LocalPassword.Enabled && admins.All(u => string.IsNullOrEmpty(u.PasswordHash)))
                    return "local passwords are on, but no Admin has a password set.";

                var google = _config.Google.Enabled ? DescribeOAuthProblem(_config.Google) : null;
                if (google != null) return $"the Google provider is switched on but {google}.";

                var microsoft = _config.Microsoft.Enabled ? DescribeOAuthProblem(_config.Microsoft) : null;
                if (microsoft != null) return $"the Microsoft provider is switched on but {microsoft}.";
            }

            return "no sign-in method matches an enabled Admin account.";
        }

        /// <summary>
        /// Which of the four states this install is in, and the exact sentence that says so.
        ///
        /// <para>Deliberately carries the WORDS and not just the state, because the words are the
        /// thing that was wrong. The Settings banner used to hard-code the headline "RBAC is
        /// switched on but is NOT being enforced" and render it on <c>lapse.Count &gt; 0</c>, while
        /// the log branched on <see cref="IsConfigStoreDamaged"/> and said DID NOT LOAD. Driven
        /// across all seven damaged-config shapes — truncated, empty, whitespace, wrong-type,
        /// wrong-shape, literal null, bad-latch-type — every one produced <c>Enabled=false</c> and
        /// <c>lapse.Count=1</c>, so the banner rendered a claim about a switch nobody had read.
        /// Two registers for one fact is how a human-read surface comes to assert more than the
        /// code established, and this lane has now shipped that defect seven rounds running.</para>
        ///
        /// <para>So there is one register. <see cref="Headline"/> is the sentence, and it goes to
        /// the log and the banner unaltered — byte for byte, so an operator at the screen and an
        /// auditor in the log file are reading the same claim. It is the caller's job to render it,
        /// never to compose its own.</para>
        /// </summary>
        public sealed class EnforcementPosture
        {
            internal EnforcementPosture(PostureKind kind, string headline, string detail, IReadOnlyList<string> reasons)
            {
                Kind = kind;
                Headline = headline;
                Detail = detail;
                Reasons = reasons;
            }

            public PostureKind Kind { get; }

            /// <summary>The one-sentence claim. Rendered as the banner headline and logged verbatim.</summary>
            public string Headline { get; }

            /// <summary>The consequence, or empty when the state has none worth stating.</summary>
            public string Detail { get; }

            /// <summary>The specific things to fix. Empty unless something has actually lapsed.</summary>
            public IReadOnlyList<string> Reasons { get; }

            /// <summary>
            /// Whether this state needs an operator's attention — the one condition the banner and
            /// the log's WARNING level are both keyed off, so neither can shout while the other
            /// stays quiet.
            /// </summary>
            public bool IsProblem => Kind is PostureKind.ConfigDidNotLoad or PostureKind.Lapsed;
        }

        /// <summary>
        /// The consequence of <see cref="PostureKind.Off"/>, in the words the Settings page has
        /// used since the remote-bootstrap switch was deleted (Pages/Settings.razor, "Setting up
        /// the first administrator").
        ///
        /// <para>⚠ IT LIVES HERE, not in the markup, because the shell banner's rule is that every
        /// word it renders is COMPUTED — the same rule the Lapsed and ConfigDidNotLoad arms already
        /// follow. A literal sitting beside a computed condition is the exact defect the Settings
        /// banner shipped seven rounds running, and putting this sentence in MainLayout.razor would
        /// reintroduce it one banner to the left.</para>
        ///
        /// <para>⚠ It states SCOPE, not just state. "Access control is off" invites an operator to
        /// assume the LAN can reach an admin session; <see cref="IsBootstrapEligible"/> says
        /// otherwise and nothing can widen it, so the sentence that ships beside the headline has
        /// to say so or the loud banner makes the install sound worse than it is.</para>
        /// </summary>
        internal const string BootstrapAdminScope =
            "Setting up the first administrator: while access control is unconfigured, SQLTriage serves every "
            + "connection from this machine as a full administrator. That holds only for connections from this "
            + "machine, and no setting can extend it to the network.";

        /// <summary>
        /// The Off arm's scope sentence on a host that requires a proved local administrator
        /// (INV-8h: the Windows service, <c>--server</c>, the desktop's server mode). There,
        /// <see cref="BootstrapAdminScope"/> is false: a local caller who is not a member of the
        /// Administrators group gets nothing. Table 3.9: <c>BootstrapPostureBannerRenderTests</c>.
        /// </summary>
        internal const string BootstrapAdminScopeLocalAdmins =
            "Setting up the first administrator: while access control is unconfigured, SQLTriage gives full "
            + "administrator rights to members of this computer's Administrators group after they sign in with "
            + "Windows on this machine. No setting can extend it to the network.";

        public enum PostureKind
        {
            /// <summary><c>rbac-config.json</c> exists and did not parse, so nothing it appears to say is the operator's.</summary>
            ConfigDidNotLoad,

            /// <summary>Switched on — established from a config that DID load — and not being enforced.</summary>
            Lapsed,

            /// <summary>Switched on and enforced.</summary>
            Enforcing,

            /// <summary>Switched off, by an operator whose switch was actually read.</summary>
            Off
        }

        /// <summary>
        /// The posture, for anything that has to TELL somebody: the Settings banner and
        /// <see cref="ReportEnforcementPosture"/>. See <see cref="EnforcementPosture"/>.
        /// </summary>
        public EnforcementPosture DescribeEnforcementPosture() => DescribeEnforcementPosture(_reportsForLocalAdministratorHost);

        /// <summary>
        /// The posture, worded for a host. <paramref name="loopbackRequiresLocalAdministrator"/> picks
        /// the Off arm's scope sentence (table 3.9: Off+false -> <see cref="BootstrapAdminScope"/>,
        /// Off+true -> <see cref="BootstrapAdminScopeLocalAdmins"/>); every other kind ignores it. A
        /// browser surface passes ITS container's flag, because desktop server mode shares the WPF
        /// instance whose own flag describes the window.
        /// </summary>
        public EnforcementPosture DescribeEnforcementPosture(bool loopbackRequiresLocalAdministrator)
        {
            lock (_lock)
            {
                var reasons = DescribeEnforcementLapse();

                // Checked FIRST, and in its own words, for the reason DescribeEnforcementLapse
                // checks it first: this state arrives with Enabled=false because defaults are all
                // there is, so any sentence about the switch would attribute to the operator a
                // state they never chose.
                if (IsConfigStoreDamagedLocked())
                    return new EnforcementPosture(
                        PostureKind.ConfigDidNotLoad,
                        "The access-control configuration DID NOT LOAD.",
                        "This process is running on built-in defaults and cannot say what the operator configured, "
                        + "so nothing here should be read as their choice. Every request is being served as though "
                        + "access control were off.",
                        reasons);

                if (reasons.Count > 0)
                    return new EnforcementPosture(
                        PostureKind.Lapsed,
                        "Access control is switched ON but is NOT BEING ENFORCED.",
                        "Every request is being served as though access control were off.",
                        reasons);

                return _config.Enabled
                    ? new EnforcementPosture(PostureKind.Enforcing, "Access control is switched on and ENFORCED.", string.Empty, reasons)
                    : new EnforcementPosture(PostureKind.Off, "Access control is switched OFF.",
                        loopbackRequiresLocalAdministrator ? BootstrapAdminScopeLocalAdmins : BootstrapAdminScope, reasons);
            }
        }

        /// <summary>
        /// Writes the enforcement posture to the log, once per TRANSITION rather than per read.
        /// Called from every path that can change it: startup, a config save, and any user add,
        /// update or removal.
        ///
        /// <para>Composes NOTHING. The sentence comes from <see cref="DescribeEnforcementPosture"/>
        /// and so does the decision to warn, which is what makes this and the banner one register
        /// rather than two things that agreed when they were written.</para>
        /// </summary>
        private void ReportEnforcementPosture(string trigger)
        {
            EnforcementPosture posture;
            PostureKind? previousKind;

            lock (_lock)
            {
                posture = DescribeEnforcementPosture();

                // Transition key: the state AND the specific reasons, so a lapse that changes
                // cause is announced again rather than swallowed as "same posture".
                var key = posture.Kind + "|" + string.Join(" ", posture.Reasons);
                if (key == _reportedPosture) return;
                previousKind = _reportedKind;
                _reportedPosture = key;
                _reportedKind = posture.Kind;
            }

            if (posture.IsProblem)
                _logger.LogWarning(
                    "[RBAC] {Headline} ({Trigger}) {Detail} Reason: {Reasons}",
                    posture.Headline, trigger, posture.Detail, string.Join(" ", posture.Reasons));
            else if (posture.Kind == PostureKind.Off)
                // ⚠ WARNING, NOT INFORMATION — Adrian's ruling of 2026-09-06 ("accept and be
                // loud"). An unconfigured install serves the bootstrap hatch (every loopback caller on
                // the desktop; a proved local administrator on a browser host, INV-8h) as a full
                // administrator; that is a deliberate, defended state, so nothing here refuses it,
                // but a headless service has no screen and INFORMATION is where an operator's log
                // level starts filtering. The level says "read me"; the Detail says how narrow the
                // hatch actually is, so the loudness does not overstate the exposure.
                _logger.LogWarning("[RBAC] {Headline} ({Trigger}) {Detail}", posture.Headline, trigger, posture.Detail);
            else
                _logger.LogInformation("[RBAC] {Headline} ({Trigger})", posture.Headline, trigger);

            // The audit half of the same ruling. Once per TRANSITION, off the same dedupe the log
            // uses, so this is never per request and never per render: one entry when the
            // bootstrap-admin posture starts, one when it ends. `previousKind` is null on the very
            // first report, so a process that boots straight into Enforcing writes neither.
            //
            // enforcedNow tells the audit method whether the wide-open window actually CLOSED.
            // Leaving Off only closes it when the destination is Enforcing; Off -> Lapsed and
            // Off -> ConfigDidNotLoad still serve every request as though access control were off,
            // so the "ended" claim would over-state the same way the enforcement banner once did.
            if (posture.Kind == PostureKind.Off)
                _audit?.LogBootstrapAdminPosture(active: true, trigger, posture.Headline, posture.Detail,
                    localAdministratorsOnly: _reportsForLocalAdministratorHost);
            else if (previousKind == PostureKind.Off)
                _audit?.LogBootstrapAdminPosture(active: false, trigger, posture.Headline, posture.Detail,
                    enforcedNow: posture.Kind == PostureKind.Enforcing);
        }

        /// <summary>
        /// True when at least one enabled Admin could actually sign in with the configuration as
        /// it stands. "Configured" means what the auth pipeline requires, not what the flag says.
        /// </summary>
        public bool HasUsableLoginProvider()
        {
            lock (_lock) return HasUsableLoginProvider(_config, _users);
        }

        private static bool HasEnabledAdmin(IEnumerable<RbacUser> users) =>
            users.Any(u => u.Enabled && string.Equals(u.Role, AppRoles.Admin, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// True when SOME ENABLED ADMIN can use SOME ENABLED PROVIDER.
        ///
        /// <para>This used to ask the two questions separately — "is a provider on?" and, elsewhere,
        /// "is an admin present?" — and answering both yes is not the same as an admin who can get
        /// in. Windows authentication on with only an email-identity admin passed the old test and
        /// locked the box: Negotiate hands back <c>MSI\afsul</c>, no stored record matches it by
        /// provider class, and the only way back was loopback break-glass, which a headless server
        /// does not have. Pair the admin to the provider or the guard is decorative.</para>
        /// </summary>
        private static bool HasUsableLoginProvider(RbacConfig config, IReadOnlyCollection<RbacUser> users) =>
            users.Any(u => u.Enabled
                           && string.Equals(u.Role, AppRoles.Admin, StringComparison.OrdinalIgnoreCase)
                           && CanSignIn(u, config));

        /// <summary>
        /// Whether this specific stored principal has a way in under this configuration.
        ///
        /// <para>Windows-class records need Negotiate; email-class records need local passwords
        /// with a hash on the record, or a fully configured OAuth provider whose domain
        /// restriction admits them. Email-class is deliberately not per-provider: <see
        /// cref="RecordLogin(string, string, string, string?)"/> matches by provider CLASS, so a
        /// record stored as <c>google</c> signs in through Microsoft too, and both sign-in paths
        /// reach the same record.</para>
        /// </summary>
        private static bool CanSignIn(RbacUser user, RbacConfig config)
        {
            if (AuthProviders.IsWindows(user.Provider))
                return config.Windows.Enabled;

            // Local password needs an admin who actually HAS a hash. This is the exact shape the
            // Onboarding SetPassword defect produced: local auth "on", admin present, hash null,
            // nobody can sign in.
            if (config.LocalPassword.Enabled && !string.IsNullOrEmpty(user.PasswordHash))
                return true;

            if (IsOAuthProviderUsable(config.Google) && OAuthDomainAdmits(config.Google, user.Email))
                return true;

            if (IsOAuthProviderUsable(config.Microsoft) && OAuthDomainAdmits(config.Microsoft, user.Email))
                return true;

            return false;
        }

        /// <summary>
        /// True when an OAuth provider is enabled AND completely enough configured that the auth
        /// pipeline will register it — see <see cref="DescribeOAuthProblem"/>.
        /// </summary>
        public static bool IsOAuthProviderUsable(OAuthProviderConfig? provider) =>
            provider is { Enabled: true } && DescribeOAuthProblem(provider) == null;

        /// <summary>
        /// Names what stops an OAuth provider from working, or null when it is fully configured.
        /// Only meaningful for a provider that is switched on.
        ///
        /// <para><b>Why the secret is decrypted here.</b> <c>AddGoogle</c>/<c>AddMicrosoftAccount</c>
        /// validate their options on the FIRST REQUEST, inside <c>UseAuthentication()</c>, and an
        /// empty ClientSecret throws <c>ArgumentException: The value cannot be an empty string</c>
        /// there. That middleware runs before routing, so the throw is not scoped to the OAuth
        /// endpoints — it takes out <c>/settings</c>, <c>/auth/login</c> and <c>/_server/health</c>
        /// alike, on loopback as well as the LAN, with RBAC on or off. A half-typed provider
        /// (client id saved, secret not) is therefore a TOTAL, UI-REACHABLE LOCKOUT that
        /// break-glass cannot reach, because break-glass also needs the host to answer. Measured
        /// on 2026-08-01. An "aes:" blob that no longer decrypts (key regenerated, config copied
        /// from another machine) produces the same empty string and the same dead host, which is
        /// why this decrypts rather than merely checking for a non-empty ciphertext.</para>
        /// </summary>
        public static string? DescribeOAuthProblem(OAuthProviderConfig provider)
        {
            if (provider == null) return "the provider is not configured at all";
            if (string.IsNullOrWhiteSpace(provider.ClientId)) return "no Client ID is set";
            if (string.IsNullOrWhiteSpace(provider.ClientSecret)) return "no Client Secret is set";

            string secret;
            try
            {
                secret = CredentialProtector.Decrypt(provider.ClientSecret);
            }
            catch (Exception ex)
            {
                return "the stored Client Secret could not be decrypted (" + ex.GetType().Name + ")";
            }

            if (string.IsNullOrWhiteSpace(secret))
                return "the stored Client Secret could not be decrypted — re-enter it";

            return null;
        }

        /// <summary>
        /// Whether a provider's optional domain restriction admits this identity key. Mirrors the
        /// check <c>/auth/complete</c> applies, so the lockout guard sees the same answer the
        /// sign-in path will.
        /// </summary>
        private static bool OAuthDomainAdmits(OAuthProviderConfig provider, string principal)
        {
            if (string.IsNullOrWhiteSpace(provider.AllowedDomain)) return true;
            var domain = (principal ?? "").Split('@').LastOrDefault() ?? "";
            return domain.Equals(provider.AllowedDomain.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// L2 of the lockout guard: pre-flights a PROSPECTIVE configuration and returns the
        /// reasons it could not be enforced. Empty means the change is safe to save.
        ///
        /// <para>L1 alone silently doing nothing is its own trap — "I enabled RBAC and nothing
        /// changed". The Settings save calls this and refuses, naming what is missing. The same
        /// check guards removing or disabling the last usable admin.</para>
        /// </summary>
        /// <param name="prospectiveConfig">The config about to be saved. Null = the current one.</param>
        /// <param name="prospectiveUsers">The user list about to be saved. Null = the current one.</param>
        public IReadOnlyList<string> DescribeEnforcementBlockers(
            RbacConfig? prospectiveConfig = null,
            IEnumerable<RbacUser>? prospectiveUsers = null)
        {
            RbacConfig config;
            List<RbacUser> users;
            lock (_lock)
            {
                config = prospectiveConfig ?? _config;
                users = (prospectiveUsers ?? _users).ToList();
            }

            var blockers = new List<string>();

            // Not turning RBAC on? Then there is nothing to lock yourself out of.
            if (!config.Enabled) return blockers;

            if (!HasEnabledAdmin(users))
                blockers.Add("No enabled Admin user exists. Add an Admin account before enforcing RBAC.");

            if (!HasUsableLoginProvider(config, users))
                blockers.Add(
                    "No enabled Admin can sign in with this configuration. An Admin needs a sign-in method that "
                    + "matches the account: a Windows account needs Windows authentication enabled, and an email "
                    + "account needs local passwords with a password set on it, or a fully configured OAuth "
                    + "provider that admits its domain — otherwise nobody, including you, will be able to sign in.");

            return blockers;
        }

        /// <summary>
        /// Names every enabled-but-incomplete OAuth provider in a prospective config. Empty means
        /// the auth pipeline can be built from it.
        ///
        /// <para>Deliberately SEPARATE from <see cref="DescribeEnforcementBlockers"/>, and checked
        /// regardless of <c>config.Enabled</c>: this is not an RBAC-lockout question, it is a DEAD
        /// HOST question. <c>AddSqlTriageAuth</c> registers providers whether or not RBAC is
        /// enforced, and an enabled provider whose secret is missing or undecryptable makes
        /// <c>UseAuthentication()</c> throw on EVERY request — /settings, /auth/login and
        /// /_server/health all 500, loopback included, so there is no surface left to undo it
        /// from. The Settings save calls this and refuses; it must never reach disk.</para>
        ///
        /// <para>Kept out of the enforcement blockers so it cannot false-positive the OTHER caller:
        /// the guard on removing or disabling a user asks "would THIS change lock everyone out",
        /// and a provider that was already half-configured before the change is not that change's
        /// fault.</para>
        /// </summary>
        public IReadOnlyList<string> DescribeProviderConfigProblems(RbacConfig? prospectiveConfig = null)
        {
            RbacConfig config;
            lock (_lock) config = prospectiveConfig ?? _config;

            var problems = new List<string>();
            foreach (var (name, provider) in new[]
                     {
                         ("Google", config.Google),
                         ("Microsoft", config.Microsoft)
                     })
            {
                if (provider is not { Enabled: true }) continue;
                var problem = DescribeOAuthProblem(provider);
                if (problem != null)
                    problems.Add($"{name} sign-in is switched on but {problem}. Complete it or switch it off — "
                                 + "a half-configured provider stops this server answering ANY request, "
                                 + "including this page.");
            }
            return problems;
        }

        // ── Principal resolution ─────────────────────────────────────────

        /// <summary>Whether a stored record backs an authenticated principal, and in what state.</summary>
        public enum PrincipalStatus
        {
            /// <summary>A matching record exists and is enabled.</summary>
            Active,

            /// <summary>No record matches this (provider-class, key/SID) — removed, or never listed.</summary>
            Unknown,

            /// <summary>A record matches but is disabled.</summary>
            Disabled
        }

        /// <summary>The store's answer for an authenticated principal.</summary>
        public readonly record struct PrincipalResolution(PrincipalStatus Status, string Role, RbacUser? User)
        {
            /// <summary>True when the store still backs this principal.</summary>
            public bool IsActive => Status == PrincipalStatus.Active;
        }

        /// <summary>
        /// Resolves an authenticated principal against the USER STORE and returns the role the
        /// store says it has — never the role the caller's cookie says.
        ///
        /// <para><b>Why.</b> The session cookie carries <c>ClaimTypes.Role</c>, stamped at
        /// sign-in and valid for 8 hours with sliding renewal. Trusting it made Settings' remove,
        /// disable and demote advisory: a user deleted from the store kept full admin from the
        /// LAN under enforced RBAC, across service restarts, renewing indefinitely as long as
        /// they kept browsing. Measured 2026-08-01. Revocation has to take effect on the next
        /// request, so the store is consulted on every circuit and every <c>/auth/me</c>.</para>
        ///
        /// <para>A missing or disabled record resolves to <see cref="AppRoles.Viewer"/>, never to
        /// the cookie's claim. The caller decides whether viewer is a demotion or a refusal.</para>
        /// </summary>
        public PrincipalResolution ResolvePrincipal(string? provider, string? identityKey, string? sid = null)
        {
            if (string.IsNullOrWhiteSpace(identityKey))
                return new PrincipalResolution(PrincipalStatus.Unknown, AppRoles.Viewer, null);

            var key = AuthProviders.IsWindows(provider)
                ? WindowsIdentityKey.Normalize(identityKey)
                : identityKey;

            var user = FindUser(provider ?? string.Empty, key, sid);
            if (user == null)
                return new PrincipalResolution(PrincipalStatus.Unknown, AppRoles.Viewer, null);

            if (!user.Enabled)
                return new PrincipalResolution(PrincipalStatus.Disabled, AppRoles.Viewer, user);

            var role = AppRoles.IsValid(user.Role) ? user.Role.Trim().ToLowerInvariant() : AppRoles.Viewer;
            return new PrincipalResolution(PrincipalStatus.Active, role, user);
        }

        /// <summary>
        /// <b>THE authorization gate</b>, with the bootstrap hatch scoped to callers entitled to it.
        /// When RBAC is not enforced an eligible caller is allowed outright; otherwise the answer is
        /// the permission matrix. Every UI surface reaches this through
        /// <see cref="AppUserState.IsAuthorized(string)"/>, which supplies both the role and the
        /// eligibility — a page supplies neither, and that is the whole design.
        ///
        /// <para><b>THE THIRD ARGUMENT IS A CAPABILITY, NOT A BOOL — closed 2026-08-17, the lane
        /// after the chokepoint.</b> Until that day this method was <c>public</c> and took
        /// <c>bootstrapEligible</c> as an ordinary <c>bool</c>, so a page holding an
        /// <c>RbacService</c> could pass a literal <c>true</c> and reproduce the deleted two-argument
        /// overload's semantics exactly — that overload was nothing but <c>=&gt; IsAuthorized(role,
        /// permission, bootstrapEligible: true)</c>. That was not hypothetical: MEASURED at 8959044,
        /// <c>@if (!RbacService.IsAuthorized(UserState.Role, "settings", true))</c> planted in
        /// <c>Pages/Settings.razor</c> — the page that carried this very defect for 77 days — built
        /// with 0 errors. The parameter is now
        /// <see cref="AppUserState.BootstrapEligibilityProof"/>, a sealed class whose only
        /// constructor is private to the token type itself: it mints one instance at type
        /// initialisation and hands it to a private field of <see cref="AppUserState"/>, and THAT
        /// instance is the only one this method accepts (<see cref="AppUserState.IsTheMintedProof"/>,
        /// added in the same lane's fix round when a compiling mint defeated the modifier — see the
        /// paragraph below). MEASURED on the same page after the
        /// change, one plant at a time, each exactly one error: the literal <c>true</c> is
        /// <c>CS1503</c> (cannot convert from <c>bool</c>), <c>new
        /// AppUserState.BootstrapEligibilityProof()</c> is <c>CS0122</c> (inaccessible due to its
        /// protection level), and a subclass carrying its own constructor is <c>CS0509</c> (cannot
        /// derive from sealed type). The control that makes those mean something is the first plant
        /// building clean at the base SHA.</para>
        ///
        /// <para><b>What is still NOT closed, so no sentence here is read as more than it is.</b>
        /// (1) <c>null</c> is spellable from anywhere, and deliberately so — it is the DENY case, and
        /// a page writing it gets a caller with no hatch, which is the safe answer, pinned by
        /// <c>RbacChokepointTests.ANullProofDeniesWhereARealProofWouldHaveGranted</c>. MEASURED on
        /// the same page: <c>IsAuthorized(role, perm, default)</c> BUILDS, 0 errors — because
        /// <c>default</c> on a reference type is <c>null</c>, which denies. That plant is the reason
        /// the token is a class: on a struct, <c>default</c> would have been a constructor-free
        /// instance and the same line would have GRANTED. (2) A caller can still OBTAIN an instance
        /// without naming the constructor — <c>Activator.CreateInstance(..., nonPublic: true)</c>, or
        /// <c>[UnsafeAccessor(UnsafeAccessorKind.Constructor)]</c>, which is a declaration the
        /// compiler accepts rather than a reflection call. That is why this method tests IDENTITY:
        /// both of those produce a second instance, and a second instance denies (measured — the
        /// UnsafeAccessor plant granted before the check and denies after it). (3) THEFT of the one
        /// minted instance out of <c>AppUserState</c>'s private field grants, because the stolen token
        /// is the real one. Nothing in-process closes that; the census in
        /// <c>RbacChokepointTests.NothingInTheAssemblyReachesTheBootstrapProof</c> is what stands
        /// against it, together with
        /// <c>RbacServerModeLockoutTests.NoShippedUiComputesAnAuthorizationDecisionItself</c>, which
        /// bans a page computing the verdict at all whatever the third argument is.</para>
        ///
        /// <para><b>DELETED 2026-08-17: <c>public bool IsAuthorized(string role, string permission)</c>.</b>
        /// The fail-open two-argument overload stood here. It passed
        /// <c>bootstrapEligible: true</c> unconditionally, so a page calling it returned true for
        /// ANY caller on an unconfigured install — including one arriving over the LAN. It had zero
        /// callers in the tree (measured exhaustively 2026-08-17), so nothing needed rerouting and
        /// it is simply gone. <b>MEASURED 2026-08-17</b>, each shape compiled in a shipped UI file:
        /// calling it with two arguments is <c>CS7036</c> ("no argument given that corresponds to the
        /// required parameter 'bootstrapEligible'"), and naming it as a method group is <c>CS0123</c>
        /// ("no overload for 'IsAuthorized' matches delegate"). It is <b>not</b> <c>CS1061</c> — that
        /// code means the type has no such member, and the name still resolves, to the three-argument
        /// gate this comment documents. An earlier draft of this line said CS1061; it was never
        /// measured.</para>
        ///
        /// <para>Its history is kept here rather than discarded, because the history is the argument
        /// for the deletion. This is the record of two METHODS closed by the compiler on that day;
        /// the eligibility TERM was closed the same way one lane later, and the paragraphs above say
        /// what each of the three closes and what it does not. The surviving gate is
        /// <see cref="IsAuthorized(string, string, AppUserState.BootstrapEligibilityProof)"/> — the method this comment documents —
        /// reached by every UI surface through <see cref="AppUserState.IsAuthorized(string)"/>.</para>
        ///
        /// <para><b>What the old doc's claim rested on, and what it did not (corrected three times on
        /// 2026-08-15, rounds 1-3 of one lane).</b> It was written as a property of the codebase and
        /// was a property of neither the code nor the test. Three separate holes, all now
        /// closed:</para>
        /// <list type="number">
        ///   <item><description>The test carried an allowlist, <c>KnownOffenders</c>, holding
        ///   <c>Pages/AuditLogViewer.razor</c> from 2026-08-01. The census named that page on every
        ///   run and was told to ignore it. Measured live: on a fresh browser-hosted install the page
        ///   refused a loopback caller the hatch had already admitted everywhere else. The allowlist
        ///   was emptied, and a test held it empty until 2026-08-17, when both were retired with the
        ///   scan they belonged to. The lesson outlived them and is restated in
        ///   <c>RbacChokepointTests</c>: an exemption is permanent by default, so it may never rest
        ///   on a promise that another lane will land the fix.</description></item>
        ///   <item><description>The census banned ONE token, <c>RbacService.HasPermission(</c>, while
        ///   this paragraph claimed it banned both. The unguarded half was the dangerous one:
        ///   <c>HasPermission</c> fails CLOSED, whereas THIS overload passes
        ///   <c>bootstrapEligible: true</c> unconditionally, so a page calling it would return true
        ///   for any caller on an unconfigured install — the LAN outcome named two paragraphs up.
        ///   Nothing in the tree calls it TODAY (measured 2026-08-15), but this shape is not
        ///   hypothetical: <c>Pages/Settings.razor</c> gated on this overload from 84b944e
        ///   (2026-05-16) to a5497e5 (2026-08-01), 77 days, on the app's largest settings surface.
        ///   a5497e5 replaced it with <c>UserState.IsAuthorizedWithBreakGlass("settings")</c> and
        ///   created the census in the SAME commit — so the census never overlapped the live call, and
        ///   would not have named it if it had. Read "the hole was in the instrument" as luck of
        ///   timing, not as a property of the codebase.
        ///   <c>NoShippedUiCallsTheTwoArgIsAuthorizedDirectly</c> was added for it, and retired on
        ///   2026-08-17 when the overload it banned was deleted.</description></item>
        ///   <item><description>Both of those fixes banned a RECEIVER, and a receiver is a name the
        ///   page chooses. This overload is an INSTANCE method, so it is always called through a
        ///   variable — and <c>@inject RbacService Rbac</c> renames that variable in one line.
        ///   <c>Pages/ServerDocs.razor:11</c> held exactly that inject, dangling and unused, from
        ///   bec0d4e. MEASURED at 3fe19a3: a gate planted through it —
        ///   <c>@if (!Rbac.IsAuthorized(UserState.Role, "settings"))</c> — compiled with 0 errors and
        ///   passed all 88 census tests, exit 0. The same fact rereads the item above: the historical
        ///   <c>Pages/Settings.razor</c> call was an instance call too (<c>a5497e5^:25</c> injects the
        ///   service under the variable name <c>RbacService</c>, and <c>:35</c> calls through it), so
        ///   the regex named it by coincidence of that name and not because it was a static call.
        ///   Closed by <c>NoShippedUiComputesAnAuthorizationDecisionItself</c>, which asks what the
        ///   CALL is — any <c>HasPermission(</c>, or any <c>IsAuthorized(</c> with two or more
        ///   arguments — and never who the receiver is. Argument count is fixed by the overload, not
        ///   chosen by the caller, so it survives every rename.
        ///   <c>TheOnlyShippedUiFilesHoldingAnRbacServiceInstanceAreThePinnedThree</c> additionally
        ///   holds the set of shipped UI files that may hold the service at Login, Onboarding and
        ///   Settings — the three that administer RBAC. ServerDocs' inject and a second dangling one
        ///   at <c>Pages/ReportBundles.razor:12</c> were deleted the same day.</description></item>
        ///   <item><description><b>2026-08-16, round 4 — three holes in the INSTRUMENT, not in the
        ///   tree.</b> Rounds 1-3 each closed a way a page could SPELL a bypass; round 4 closed three
        ///   ways the census could fail to LOOK. (a) Four of its regexes spelled the type qualifier
        ///   <c>[\w.]*</c>, which cannot match a colon, so
        ///   <c>@inject global::SQLTriage.Data.Services.RbacService Rbac</c> acquired the service
        ///   unseen. (b) A line-initial <c>/* … */</c> span in Razor MARKUP is not a comment — Razor
        ///   emits the slashes as literal text and compiles every <c>@</c> transition between them,
        ///   PROVED by planting an invalid member inside one in <c>Pages/ServerDocs.razor</c> and
        ///   getting <c>CS1061</c> at that line, while the identical lines inside that file's
        ///   <c>@code</c> block built clean — yet the census blanked the span as prose. (c) The two
        ///   scans round 3 added had no tail-blindness guard of their own. The method-group
        ///   indirection round 3 documented as a limit (<c>_gate = Rbac.IsAuthorized;</c>, then
        ///   <c>_gate(role, permission)</c> with no banned name at the call) is now an offence too.
        ///   All three holes were LATENT — a raw grep proved the tree at e5ef5cc hid nothing in any of
        ///   them — and all three were proved by exercise: planted together they compiled with 0
        ///   errors and left the e5ef5cc census green (41/41 in the census class, 740/740 across the
        ///   whole Rbac filter, exit 0), and with the fixes in place the same plants are named by
        ///   file and line.</description></item>
        ///   <item><description><b>2026-08-16, round 5 — round 4 closed three holes and left three
        ///   SIBLINGS of them open, all silent.</b> (a) The ruling behind (b) above was "a Razor
        ///   MARKUP span is not a comment", and it reached one of the two comment strippers. The
        ///   other still blanked any line beginning <c>//</c>, <c>///</c> or <c>*</c> wherever it
        ///   stood — all three are text in markup, PROVED by <c>CS1061</c> on each — so a fail-open
        ///   gate written on such a line, reaching the service through a two-line <c>[Inject]</c>,
        ///   was invisible to every scan. (b) The holder pin claimed "the four DI acquisition forms …
        ///   any spelling of the type" while matching one LINE at a time, so the ordinary two-line
        ///   <c>[Inject]</c> spelling, a verbatim <c>@RbacService</c>, and a generic split across
        ///   lines all acquired the service unseen; the verbatim spelling defeated both import bans
        ///   too, so the layer named as the pin's backstop shared the blind spot. (c) Round 4's
        ///   sentence "this closes the run-away class by construction … not as silence" was false as
        ///   written: a <c>/*</c> inside a STRING LITERAL in a <c>@code</c> block still opened a span
        ///   whose <c>*/</c> was hunted unbounded into markup, and one in
        ///   <c>Pages/ScheduledTasks.razor</c> blanked a live static two-argument gate 200 lines
        ///   below. All three were LATENT at 28f7669 and all three were PROVED in the tree: planted
        ///   together they compiled with 0 errors and left the census at 59/59 and the whole Rbac
        ///   filter at 758/758, exit 0; with the fixes in place each is named by file and line. The
        ///   comment strippers now read the language on both sides, the acquisition scan reads the
        ///   whole file, and the block-comment walk reads each C# region as C# — skipping literals
        ///   and requiring the close inside the same region.</description></item>
        ///   <item><description><b>2026-08-17 — the structural close, and the end of the list.</b>
        ///   Rounds 6 and 7 closed four more <c>@*</c> and literal-scope siblings and the round-7
        ///   re-gate predicted an eighth spelling before anyone wrote it, which is the point at which
        ///   the arms race was ruled unwinnable: every round closed a SPELLING, and spellings are
        ///   unbounded. The two methods every round was chasing are now unreachable from a page by
        ///   the language rather than by a scan — this overload deleted, and
        ///   <see cref="HasPermission"/> made <c>private</c>. All eight of rounds 4-7's evasion
        ///   shapes were re-planted in a shipped page on this date and every one failed to COMPILE —
        ///   six <c>CS0122</c> naming the private matrix, two <c>CS7036</c> calling the deleted
        ///   overload. (An earlier draft of this line said CS1061 for the deleted overload; the
        ///   measurement says CS7036, and the correction is recorded here rather than quietly
        ///   applied.) A spelling that cannot compile does not need to be detectable — but that day
        ///   closed the two METHODS and not the fail-open capability, which survived one more lane in
        ///   this gate's third parameter.</description></item>
        ///   <item><description><b>2026-08-17, the capability-token lane — the last spellable
        ///   shape.</b> The <c>bool bootstrapEligible</c> parameter became
        ///   <see cref="AppUserState.BootstrapEligibilityProof"/>, minted at one private site inside
        ///   <see cref="AppUserState.IsAuthorized(string)"/>. A page can no longer WRITE the term
        ///   that grants the hatch in ordinary C#; the spellings it can write are <c>null</c> and
        ///   <c>default</c>, which deny. Measured plants and their codes are in the second paragraph
        ///   of this comment.</description></item>
        ///   <item><description><b>2026-08-17, the fix round of that same lane — where the close
        ///   actually is.</b> Accessibility turned out not to hold it:
        ///   <c>[UnsafeAccessor(UnsafeAccessorKind.Constructor)]</c> mints the proof from anywhere in
        ///   the assembly in source that BUILDS with 0 errors, using no reflection API, so the
        ///   verifier reproduced the deleted overload's semantics one file away from a page. The
        ///   eligibility term is now settled by IDENTITY —
        ///   <see cref="AppUserState.IsTheMintedProof"/>, a reference comparison against the single
        ///   minted instance — so a forged token denies. What is left is THEFT of that instance, which
        ///   is the reflection class and is held by a census, not by the
        ///   language.</description></item>
        /// </list>
        /// <para>The rounds above are the record of a TEXT LINT, and it is kept because the lint's
        /// defeat is the argument for the modifier. The boundary was always that
        /// <see cref="AppUserState"/> is the only type that knows <c>IsBootstrapEligible</c>. The
        /// compiler enforces that boundary for two of the three surfaces the rounds were about — the
        /// deleted two-argument overload and the private matrix — and it is the wrong instrument for
        /// the third. This gate's eligibility term is enforced at RUNTIME by
        /// <see cref="AppUserState.IsTheMintedProof"/>, because an accessibility modifier cannot stop
        /// <c>[UnsafeAccessor]</c> and no version of this type could have. What remains of the census
        /// is described in its own header — see <c>RbacServerModeLockoutTests</c>.</para>
        /// </summary>
        /// <param name="bootstrapProof">
        /// Non-null when this caller may use the unconfigured-install hatch: the WPF desktop, or a
        /// LOOPBACK connection. There is no third case — see <see cref="IsBootstrapEligible"/>.
        ///
        /// <para><b><c>null</c> FAILS CLOSED and that is a deliberate, pinned decision.</b> A null
        /// proof is read as "no hatch", never as "unknown, be generous": the caller gets the plain
        /// permission matrix, which for an unauthenticated circuit is viewer. Every remote client
        /// arrives this way, and so does every caller that simply has no proof to give — a test, a
        /// future service, a page. The one direction that costs anything is the safe one: a
        /// legitimate hatch caller whose proof went missing sees a denial, not an escalation.</para>
        /// </param>
        public bool IsAuthorized(string role, string permission, AppUserState.BootstrapEligibilityProof? bootstrapProof)
        {
            // IDENTITY is the claim, not presence. The token is minted once, held privately by
            // AppUserState, and handed over only on the branch where the circuit is
            // bootstrap-eligible; AppUserState is the only type that can say whether THIS reference is
            // that one. Presence was the original test and it was defeated by measurement: an
            // [UnsafeAccessor(UnsafeAccessorKind.Constructor)] declaration compiles anywhere in the
            // assembly and mints a second instance, so "a token exists" was manufacturable by any
            // file. No token, or a token we did not mint, means no hatch.
            var bootstrapEligible = AppUserState.IsTheMintedProof(bootstrapProof);

            if (!IsRbacEnforced())
            {
                // security-8 (2026-08-31): a previously-ENFORCED install whose store was later
                // DAMAGED flips IsRbacEnforced() false, and before this branch that handed the
                // anon loopback caller full admin through bootstrapEligible — a silent
                // enforced→unenforced downgrade on every IsAuthorized-gated page. The bootstrap
                // hatch exists for a NEVER-configured install (PostureKind.Off), not for one that
                // meant to enforce and cannot. When the posture is a PROBLEM (Lapsed /
                // ConfigDidNotLoad) the eligible caller collapses to the SAME result an enforced
                // install returns — HasPermission(role, permission), i.e. viewer for an
                // unauthenticated circuit — never the hatch. This touches ONLY the IsProblem
                // branch: never-configured (Off) keeps the hatch and stays byte-identical (B1).
                //
                // The recovery surfaces (Onboarding, Settings ▸ Access Control) are NOT stranded
                // by this: they are reached through AppUserState.IsAuthorizedWithBreakGlass, which
                // is independent of this decision (loopback + browser-hosted, unconditional), so a
                // lapsed install is still repairable from the box. The re-seed WRITE those surfaces
                // perform is governed by the store write guard (SaveUsers / WouldOverwriteUnreadStore),
                // and re-seeding creates the admin CREDENTIAL without signing this session in —
                // the caller stays viewer here until they AUTHENTICATE as the re-seeded admin.
                if (DescribeEnforcementPosture().IsProblem)
                    return HasPermission(role, permission);

                return bootstrapEligible || HasPermission(role, permission);
            }

            return HasPermission(role, permission);
        }

        /// <summary>
        /// I2 (lane bundle-u8-lan-sign-in): the role a caller's rights ACTUALLY come from, for a label or a record.
        /// <see cref="AppRoles.Admin"/> exactly when the bootstrap hatch is open to this caller (the minted proof, RBAC not
        /// enforced, the posture not a problem), else <paramref name="role"/>. It MIRRORS the hatch branch of
        /// <see cref="IsAuthorized(string, string, AppUserState.BootstrapEligibilityProof)"/> and decides nothing: it
        /// takes the proof by value and returns a string. Guard: <c>EffectiveRoleTests</c> (it equals Admin exactly when
        /// IsAuthorized grants every permission).
        /// </summary>
        public string EffectiveRole(string role, AppUserState.BootstrapEligibilityProof? bootstrapProof)
            => AppUserState.IsTheMintedProof(bootstrapProof) && !IsRbacEnforced() && !DescribeEnforcementPosture().IsProblem
                ? AppRoles.Admin
                : role;

        // ── Local password authentication (Argon2id) ─────────────────────
        //
        // Format: argon2id$v=19$m=19456,t=2,p=1$<salt-b64>$<hash-b64>
        // Parameters follow OWASP 2024 recommendations (19 MiB memory, 2 iterations, 1 lane).
        // Salt: 16 bytes random. Hash: 32 bytes. Verification is constant-time.

        private const int Argon2MemoryKib = 19456;   // 19 MiB
        private const int Argon2Iterations = 2;
        private const int Argon2Parallelism = 1;
        private const int Argon2SaltBytes = 16;
        private const int Argon2HashBytes = 32;

        /// <summary>
        /// Hashes a password with Argon2id. Returns a self-describing string
        /// that can be stored as-is and later passed to <see cref="VerifyPassword"/>.
        /// </summary>
        public static string HashPassword(string password)
        {
            if (string.IsNullOrEmpty(password))
                throw new AuthoredArgumentException("Password cannot be empty", nameof(password));

            var salt = RandomNumberGenerator.GetBytes(Argon2SaltBytes);
            var hash = ComputeArgon2(password, salt);
            return $"argon2id$v=19$m={Argon2MemoryKib},t={Argon2Iterations},p={Argon2Parallelism}$" +
                   $"{Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
        }

        /// <summary>
        /// Verifies a password against a stored Argon2id hash in constant time.
        /// Returns false for malformed hashes; never throws on user input.
        /// </summary>
        public static bool VerifyPassword(string password, string storedHash)
        {
            if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(storedHash))
                return false;

            var parts = storedHash.Split('$');
            if (parts.Length != 5 || parts[0] != "argon2id") return false;

            try
            {
                var salt = Convert.FromBase64String(parts[3]);
                var expected = Convert.FromBase64String(parts[4]);
                var actual = ComputeArgon2(password, salt);
                return CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            catch
            {
                return false;
            }
        }

        private static byte[] ComputeArgon2(string password, byte[] salt)
        {
            using var argon2 = new Argon2id(Encoding.UTF8.GetBytes(password))
            {
                Salt = salt,
                DegreeOfParallelism = Argon2Parallelism,
                MemorySize = Argon2MemoryKib,
                Iterations = Argon2Iterations
            };
            return argon2.GetBytes(Argon2HashBytes);
        }

        /// <summary>
        /// Sets a password for a user, identified by either its identity key or its record Id.
        /// The plaintext is hashed with Argon2id before storage; plaintext is never persisted.
        /// </summary>
        /// <param name="emailOrId">
        /// The user's identity key OR its <see cref="RbacUser.Id"/>.
        ///
        /// <para>Accepting the Id is not convenience, it is a defect fix. Onboarding created the
        /// first admin and then called <c>SetPassword(admin.Id, …)</c> against a lookup that only
        /// matched on Email. A GUID never matches an email, so it took the not-found branch,
        /// logged a warning nobody read, and wrote the admin to rbac-users.json with
        /// <c>PasswordHash: null</c> — an account that could never sign in. The call site is
        /// fixed too; this makes the same mistake impossible to make again silently.</para>
        /// </param>
        /// <returns>True when a user was found and updated.</returns>
        public bool SetPassword(string emailOrId, string password, string actor)
        {
            if (string.IsNullOrEmpty(password))
                throw new AuthoredArgumentException("Password cannot be empty", nameof(password));

            var hash = HashPassword(password);
            string target;
            bool hadHash;
            lock (_lock)
            {
                var user = _users.FirstOrDefault(u =>
                                u.Email.Equals(emailOrId, StringComparison.OrdinalIgnoreCase))
                           ?? _users.FirstOrDefault(u =>
                                u.Id.Equals(emailOrId, StringComparison.OrdinalIgnoreCase));

                if (user == null)
                {
                    _logger.LogWarning("SetPassword called for unknown user: {Principal}", emailOrId);
                    return false;
                }

                var previous = user.PasswordHash;
                hadHash = !string.IsNullOrEmpty(previous);
                user.PasswordHash = hash;
                if (!SaveUsers(StoreWriteIntent.FromLoadedStore))
                {
                    // The hash is not on disk; saying otherwise is how Onboarding shipped an account
                    // that could never sign in. And the one in memory goes back too (the SaveUsers
                    // class rule), or this process would accept a password a restart forgets.
                    user.PasswordHash = previous;
                    return false;
                }
                _logger.LogInformation("Password set for user: {Principal}", user.Email);
                target = user.Email;
            }

            // This is a state change like any other, and it is the one that completes the
            // Onboarding path: local passwords on, admin present, hash written — the admin can now
            // sign in, so bootstrap is done and the hatch latches shut. It was the only mutator
            // that reported nothing, which is why the two calls are now one.
            ReportEnforcementPosture("password set");
            _audit?.LogUserUpdated(actor, target, "Password", hadHash ? "(set)" : "(none)", "(set)");   // never the value
            return true;
        }

        /// <summary>
        /// Validates a local-auth login. Returns the user if the password matches
        /// and the account is enabled; null otherwise. Runs in roughly constant
        /// time regardless of whether the user exists (to limit enumeration).
        /// </summary>
        public RbacUser? ValidateLocalLogin(string email, string password)
        {
            RbacUser? user;
            string? storedHash;

            lock (_lock)
            {
                // Email-class providers only. A Windows-provider record must not be signable
                // with a password: its authority is the Windows credential, and a password on
                // that record would be a second, weaker key to the same principal.
                user = _users.FirstOrDefault(u =>
                    AuthProviders.ClassOf(u.Provider) == AuthProviders.ClassEmail
                    && u.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
                storedHash = user?.PasswordHash;
            }

            // Always run the Argon2 work — even on miss — so timing does not
            // reveal whether the email exists. The dummy hash is well-formed but
            // never produced by HashPassword for any real password.
            if (string.IsNullOrEmpty(storedHash))
            {
                _ = VerifyPassword(password, "argon2id$v=19$m=19456,t=2,p=1$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");
                return null;
            }

            if (!VerifyPassword(password, storedHash))
                return null;

            if (user == null || !user.Enabled)
                return null;

            lock (_lock)
            {
                user.LastLogin = DateTime.UtcNow;
                SaveUsers(StoreWriteIntent.FromLoadedStore);
                return CloneUser(user);   // a copy: see GetUsers
            }
        }

        /// <summary>Checks if a user has the specified role.</summary>
        public bool HasRole(string email, string role)
        {
            lock (_lock)
            {
                var user = _users.FirstOrDefault(u =>
                    u.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
                return user != null && user.Role.Equals(role, StringComparison.OrdinalIgnoreCase);
            }
        }

        // ── Persistence ──────────────────────────────────────────────────

        private void LoadUsers()
        {
            try
            {
                _users = ConfigFileHelper.Load<List<RbacUser>>(_usersPath, _jsonOptions, out _usersLoad, out _usersQuarantine);
                _logger.LogInformation("Loaded {Count} RBAC users (store: {Outcome})", _users.Count, _usersLoad);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load RBAC users");
                _users = new();
                _usersLoad = ConfigLoadOutcome.Unreadable;
            }
        }

        /// <summary>
        /// The write chokepoint for <c>rbac-users.json</c>, and the reason it is guarded the same way
        /// <see cref="SaveConfig"/> is: a truncated user store deserialises to an EMPTY LIST, which
        /// is byte-identical in memory to an install that has no users yet. Every mutator here then
        /// writes that empty list back plus whatever it just did — one add, one login — and every
        /// account, role and password hash on the install is gone, with the damaged file that would
        /// have proved it overwritten in the same stroke.
        ///
        /// <para>Intent is REQUIRED, so a new mutator has to answer the question at the call site.
        /// Every existing caller answers <see cref="StoreWriteIntent.FromLoadedStore"/>: none of
        /// them is an operator saying "discard the file". The enforcement banner's advice for this
        /// store is to restore the file, and unlike the config store there is no re-enter-and-save
        /// repair, so no UI path passes the other value.</para>
        ///
        /// <para><b>Returning false means NOTHING reached the disk, for either reason</b> — refused,
        /// or allowed and then thrown (full disk, ACL, lock). The rule the mutators apply to it is
        /// one line: <i>on a false return, roll the in-memory change back, so what this process
        /// enforces is what is on disk.</i> Before 2026-08-04 they ignored it on the IO path and
        /// returned <see cref="StoreWriteOutcome.Saved"/>, so <c>Settings ▸ Access Control</c>
        /// announced an added admin, an audit line recorded it, and the account existed only until
        /// the next restart. The guard against the damaged store was pre-checked and correct; the
        /// claim that followed it was not conditioned on the write.</para>
        /// </summary>
        private bool SaveUsers(StoreWriteIntent intent)
        {
            if (ConfigFileHelper.WouldOverwriteUnreadStore(_usersLoad, intent))
            {
                _logger.LogWarning(
                    "[RBAC] Refused to write {Path}: it exists and did not load ({Outcome}), so the list in "
                    + "memory is not this install's accounts and writing it would delete them. The file is unchanged.",
                    _usersPath, _usersLoad);
                return false;
            }

            try
            {
                ConfigFileHelper.Save(_usersPath, _users, _jsonOptions);

                // The store on disk is now this object, written whole. A damaged store that an
                // operator repaired through the UI must clear the lapse without a restart —
                // otherwise the banner outlives the defect and stops meaning anything.
                _usersLoad = ConfigLoadOutcome.Loaded;
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save RBAC users");
                return false;
            }
        }
    }
}
