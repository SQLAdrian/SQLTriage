/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SQLTriage.Data
{
    /// <summary>
    /// Service for managing user settings that persist across sessions.
    /// Stores settings in a JSON file in the application directory.
    /// Thread-safe: all reads/writes are protected by a lock.
    /// </summary>
    public class UserSettingsService : Services.IUserSettingsService
    {
        private readonly string _settingsFilePath;
        private readonly object _lock = new();
        private UserSettings _settings;

        // ── Audit concurrency bounds (single source of truth) ──
        // Consumed by CheckExecutionService (the throttle), Settings.razor (the persisted
        // default) and QuickCheck.razor (the per-run override), so all three agree on the
        // range and on what "unchanged behaviour" means.
        // The ceiling is 16 by Adrian's ruling (2026-07-19). Config/appsettings.json's
        // ConnectionPool.MaxPerServer was raised 13 -> 16 in the same change so the desktop
        // lane's connection pool cannot cap a value the UI offers.
        /// <summary>Lowest audit concurrency the UI accepts. 1 = fully serialized queries.</summary>
        public const int AuditConcurrencyMin = 1;
        /// <summary>Highest audit concurrency the UI accepts.</summary>
        public const int AuditConcurrencyMax = 16;
        /// <summary>Audit concurrency used when nothing is stored — the pre-setting constant.</summary>
        public const int AuditConcurrencyDefault = 7;

        /// <summary>
        /// The environment variable a HOST is pointed elsewhere with. Absent or blank => the settings
        /// file is <c>%APPDATA%\SQLTriage\user-settings.json</c>, byte for byte the path this service
        /// has always bound; set => the directory named holds this host's <c>user-settings.json</c>.
        ///
        /// <para><b>Why it exists (2026-08-10).</b> Both DI registrations
        /// (<c>ServiceCollectionExtensions.AddSharedServices</c> and
        /// <c>WindowsServiceHost.RegisterAllServices</c>) use the parameterless constructor, and the path
        /// seam beside it is <c>internal</c>. A RUNNING host could therefore only ever store licence
        /// activation in the live per-user install, so no agent could ever activate a bundle in a
        /// throwaway build output and RENDER a licensed page — four gates in a row recorded that gap.
        /// The variable closes it without moving production one byte.</para>
        ///
        /// <para><b>This is not %APPDATA% redirection.</b> <see cref="RealUserProfileGuard"/> is right
        /// that redirecting <c>%APPDATA%</c> does nothing, because
        /// <see cref="Environment.GetFolderPath(Environment.SpecialFolder)"/> goes through the shell
        /// API. This variable is read by this code and composed into a path, so it is the same kind of
        /// seam as the constructor parameter, reachable from a host that cannot pass one.</para>
        ///
        /// <para><b>Fail-safe.</b> Every failure mode lands on the production default: unset, blank,
        /// whitespace, a value that will not compose into a path, and a value that composes but names
        /// a location this host cannot hold a settings file in. There is no state in which this
        /// variable causes settings to be read from somewhere unintended and none in which it can
        /// silently lose them.</para>
        ///
        /// <para><b>Composability is not usability</b> (MEASURED 2026-08-11, and the reason
        /// <see cref="CanHoldSettingsFile"/> exists). <see cref="Path.GetFullPath(string)"/> ACCEPTS
        /// <c>|||&lt;&gt;:invalid</c> and a value naming an existing FILE, so a composability check
        /// passed both and the failure landed one line later, in
        /// <see cref="Directory.CreateDirectory(string)"/>, as an unhandled <see cref="IOException"/>
        /// at the composition root: a plain console host resolving this service through
        /// <c>AddSharedServices</c> did not start. Resolution therefore PREPARES the location it is
        /// about to return, because attempting it is the only honest test of it.</para>
        /// </summary>
        internal const string SettingsDirectoryVariable = "SQLTRIAGE_SETTINGS_DIR";

        /// <summary>
        /// The settings file a host with no explicit path binds: <see cref="SettingsDirectoryVariable"/>'s
        /// directory when it names one this host can actually use, otherwise
        /// <see cref="DefaultSettingsFilePath"/>.
        ///
        /// <para>This is the one place resolution touches the disk, deliberately — see
        /// <see cref="CanHoldSettingsFile"/>. It touches ONLY a directory the variable itself named,
        /// and never the real profile: a variable pointed back at <see cref="DefaultSettingsFilePath"/>
        /// short-circuits to the default before any probe, so the guard in the constructor still fires
        /// on an untouched directory exactly as it did before.</para>
        /// </summary>
        internal static string ResolveSettingsFilePath()
        {
            string? configured = ConfiguredSettingsFilePath();
            if (configured is null) return DefaultSettingsFilePath();

            string @default = DefaultSettingsFilePath();
            if (string.Equals(configured, @default, StringComparison.OrdinalIgnoreCase))
                return @default;

            return CanHoldSettingsFile(configured) ? configured : @default;
        }

        /// <summary>
        /// Can this host actually keep <paramref name="settingsFilePath"/> — i.e. does its directory
        /// exist, or can it be made? Attempting the directory IS the check, because no string test
        /// separates the classes that fail: <c>|||&lt;&gt;:invalid</c> and a value naming an existing
        /// file both compose cleanly and both throw on creation (measured 2026-08-11).
        ///
        /// <para><b>What it does NOT prove:</b> that a WRITE will succeed. A directory that exists but
        /// refuses a write still fails at save time, exactly as it did before this seam — that is
        /// <c>SaveSettings</c>'s business, unchanged. This answers the narrower question the fail-safe
        /// claim rests on: can the host START here.</para>
        /// </summary>
        private static bool CanHoldSettingsFile(string settingsFilePath)
        {
            try
            {
                string? directory = Path.GetDirectoryName(settingsFilePath);
                if (string.IsNullOrEmpty(directory)) return false;
                Directory.CreateDirectory(directory);

                // A directory sitting where the settings FILE belongs would fail every read and write.
                return !Directory.Exists(settingsFilePath);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>The real per-user profile path: <c>%APPDATA%\SQLTriage\user-settings.json</c>.</summary>
        internal static string DefaultSettingsFilePath() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SQLTriage",
            "user-settings.json");

        /// <summary>
        /// The contained settings file <see cref="SettingsDirectoryVariable"/> COMPOSES to, or null
        /// when the variable is unset, blank, or will not compose at all. Nothing here throws: a host
        /// that cannot read the variable must still start, on the default path. Whether the composed
        /// path is one this host can USE is a separate question, answered by
        /// <see cref="CanHoldSettingsFile"/> — the two are not the same, and treating them as one is
        /// what let a malformed value crash a host at the composition root.
        /// </summary>
        private static string? ConfiguredSettingsFilePath()
        {
            string? directory;
            try
            {
                directory = Environment.GetEnvironmentVariable(SettingsDirectoryVariable);
            }
            catch (Exception)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(directory)) return null;

            try
            {
                return Path.Combine(Path.GetFullPath(directory.Trim()), "user-settings.json");
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Production constructor. Binds <c>%APPDATA%\SQLTriage\user-settings.json</c> unless
        /// <see cref="SettingsDirectoryVariable"/> points this host at a contained location. With the
        /// variable absent the bound path is byte-identical to what it has always been, guard included.
        /// </summary>
        public UserSettingsService() : this(null) { }

        /// <summary>
        /// Test seam (InternalsVisibleTo SQLTriage.Tests): lets a test point this service at its own
        /// temp file instead of the operator's real profile.
        ///
        /// <para><b>Why this exists.</b> Measured 2026-08-04: fourteen call sites across seven test
        /// files used the parameterless constructor, so the suite bound the developer's real
        /// <c>%APPDATA%\SQLTriage\user-settings.json</c>. Two of those files called
        /// <c>ClearLicense()</c> and <c>TryActivate(...)</c>, which WRITE — a test-fixture licence
        /// named <c>TEST_CLIENT_NEVER_PROD</c> was written into the real file and later cleared
        /// again, and the file was observed oscillating between two states for a whole session.
        /// Nobody noticed for weeks. <c>%APPDATA%</c> redirection does not sandbox .NET —
        /// <see cref="Environment.SpecialFolder.ApplicationData"/> resolves through the shell API —
        /// so REDIRECTING that variable cannot fix this, and a path this code composes is the only
        /// seam that works. (<see cref="SettingsDirectoryVariable"/>, added 2026-08-10 for hosts that
        /// cannot pass a parameter, is the same kind of seam: a value this code reads and composes,
        /// not a redirection the shell API resolves around.)</para>
        ///
        /// <para>Pass null for the production path. Mirrors
        /// <c>AdminAuthService</c>'s <c>configPathOverride</c> and <c>RbacService</c>'s explicit-path
        /// constructor.</para>
        /// </summary>
        /// <param name="settingsFilePathOverride">
        /// Absolute path to the settings JSON this instance should own, or null for
        /// <c>%APPDATA%\SQLTriage\user-settings.json</c>.
        /// </param>
        internal UserSettingsService(string? settingsFilePathOverride)
        {
            // The resolution happens FIRST and the guard is then applied to what was resolved, rather
            // than to the default path on the way past. A host pointed elsewhere by
            // SettingsDirectoryVariable must not trip the guard; a host pointed BACK at the real
            // profile by that same variable must still trip it, and comparing the resolved path is
            // what makes both true without a second rule.
            _settingsFilePath = settingsFilePathOverride ?? ResolveSettingsFilePath();

            if (settingsFilePathOverride is null
                && string.Equals(_settingsFilePath, DefaultSettingsFilePath(), StringComparison.OrdinalIgnoreCase))
            {
                // Runtime chokepoint — see RealUserProfileGuard. Throws only under a test host, and
                // only on this default path; an explicit path is never second-guessed.
                RealUserProfileGuard.RefuseRealProfileUnderTest(
                    nameof(UserSettingsService), _settingsFilePath,
                    "new UserSettingsService(Path.Combine(myTempDir, \"user-settings.json\"))");
            }

            var dir = Path.GetDirectoryName(_settingsFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            _settings = LoadSettings();

            // INV-A/INV-D (lane bundle-dashboard-refresh-default): after the load, never inside LoadSettings
            // (_settings is null there, and a save would serialise null over the file, License included).
            MoveRefreshDefaultOnce();
        }

        /// <summary>
        /// The one-time move of the dashboard refresh default from 15 s to
        /// <see cref="UserSettings.DefaultRefreshIntervalSeconds"/> (lane bundle-dashboard-refresh-default, 2026-10-26).
        ///
        /// <para>Ruled by that lane's orchestrator: an install whose SAVED interval is exactly 15 s moves once to the
        /// new default, because the old default cannot be told apart from a deliberate 15. Every other saved value is
        /// kept (a user's explicit choice). <see cref="UserSettings.RefreshDefaultMovedTo300"/> records that the move
        /// ran, so a 15 chosen AFTER it is kept.</para>
        ///
        /// <para><b>INV-D: a Missing file is never created here.</b> Any entry in the settings folder makes
        /// <c>InstallProvenanceService</c> read the install as EXISTING, which opens the no-password admin gate
        /// (<c>AdminAuthService.IsOpenUnprotected</c>). So on Missing the flag is set IN MEMORY only and the first
        /// ordinary save persists it. On Unreadable or Empty nothing happens (saves are refused there anyway).
        /// Pinned by RefreshDefaultTests.</para>
        /// </summary>
        private void MoveRefreshDefaultOnce()
        {
            if (_settings.RefreshDefaultMovedTo300) return;
            if (_load == ConfigLoadOutcome.Missing)
            {
                _settings.RefreshDefaultMovedTo300 = true;
                return;
            }
            if (_load != ConfigLoadOutcome.Loaded) return;

            if (_settings.RefreshIntervalSeconds == 15)
                _settings.RefreshIntervalSeconds = UserSettings.DefaultRefreshIntervalSeconds;
            _settings.RefreshDefaultMovedTo300 = true;
            SaveSettings();
        }

        /// <summary>
        /// The settings file this instance actually owns.
        ///
        /// <para>Exists so that <c>UserSettingsLicenseExtensions</c> — which rewrites the License
        /// section of the same file through its own <see cref="System.Text.Json.Nodes.JsonNode"/>
        /// writer — asks THIS object where its file is rather than re-deriving the path. Before
        /// 2026-08-04 that helper took a <see cref="UserSettingsService"/> and discarded it
        /// (the parameter was literally named <c>_</c>), recomputing <c>%APPDATA%</c> itself. A
        /// seam on this class alone would therefore have left every licence write still landing on
        /// the operator's real profile — green tests, moving file.</para>
        /// </summary>
        internal string SettingsFilePath => _settingsFilePath;

        /// <summary>
        /// User settings that persist across sessions
        /// </summary>
        public class UserSettings
        {
            /// <summary>
            /// INV-A (lane bundle-dashboard-refresh-default): THE one default for every dashboard's refresh, in
            /// seconds. Only Live Sessions has its own faster default (<see cref="SessionsRefreshInterval"/>).
            /// Every other site that needs the default names this constant: AutoRefreshService's startup fallback,
            /// DashboardToolbar and the Settings page initialisers, SchedulerRegistryService. Pinned by
            /// RefreshDefaultTests.
            /// </summary>
            public const int DefaultRefreshIntervalSeconds = 300;

            public int RefreshIntervalSeconds { get; set; } = DefaultRefreshIntervalSeconds;

            /// <summary>
            /// True once the one-time 15 s to 5 min move has run for this file (see MoveRefreshDefaultOnce). No
            /// initializer: a file written before the move loads false.
            /// </summary>
            public bool RefreshDefaultMovedTo300 { get; set; }

            /// <summary>
            /// The dashboard toolbar's pause/play state, install-wide (lane bundle-dashboard-refresh-default, INV-C).
            /// Read by DynamicDashboard.ApplySavedAutoRefresh; written only by DashboardToolbar.ToggleAutoRefresh for a
            /// caller allowed to change settings. Pinned by ToolbarAutoRefreshMemoryTests.
            /// </summary>
            public bool AutoRefresh { get; set; } = true;
            public int DefaultTimeRangeMinutes { get; set; } = 60;
            public bool ShowDiagnosticPane { get; set; } = false;
            /// <summary>INV-FP2: Full Diagnostics keeps the procedures it installs in master after a run (the default, for new
            /// AND upgraded installs: a settings file without the key loads true). The confirm step's clean-up box starts at
            /// !KeepDiagnosticProcedures (FullDiagnosticsConfirm.NextTick). Guards: SettingsPersistenceTests
            /// (KeepDiagnosticProcedures_*), FullAuditConfirmRenderTests (NextTick_truth_table).</summary>
            public bool KeepDiagnosticProcedures { get; set; } = true;
            /// <summary>The confirm step's reinstall box starts at this. Default false, for new and upgraded installs. A ticked run
            /// drops and re-creates the procedures its scripts install and reuses no earlier rows (DiagnosticProcedureInstallCheck).
            /// Guards: SettingsPersistenceTests (ReinstallDiagnosticProcedures_*), DiagnosticProcedureInstallCheckTests.</summary>
            public bool ReinstallDiagnosticProcedures { get; set; }
            /// <summary>Which view the home route ("/") renders: "hero" (marketing landing),
            /// "guide" (the Guide page), or "dashboard" (Repository Dashboard). Default "hero".</summary>
            public string LandingView { get; set; } = "hero";
            /// <summary>Data source: "sqlwatch" or "pm" (PerformanceMonitor)</summary>
            public string DataSource { get; set; } = "master";
            /// <summary>WebView2 zoom level as a percentage (e.g. 100, 125, 150). Default 150.</summary>
            public int ZoomLevel { get; set; } = 150;

            // ── UX / Appearance ──
            /// <summary>Enable UI animations (e.g. terminal typing effect). Off = blazing fast.</summary>
            public bool EnableAnimations { get; set; } = false;
            /// <summary>When true, pages yield before heavy initialisation so the UI renders a
            /// skeleton screen instantly. Feels snappier but keeps more concurrent state in
            /// memory. Turn off on memory-constrained servers (&lt;500 MB budget).</summary>
            public bool FastAppLoad { get; set; } = false;

            // ── Auto-Export Settings ──
            public bool AutoExportAuditCsv { get; set; } = false;
            public bool AutoExportAuditJson { get; set; } = false;
            public bool AutoExportAuditPdf { get; set; } = false;
            public bool AutoExportQuickCheckCsv { get; set; } = false;
            public bool AutoExportQuickCheckPdf { get; set; } = false;
            public bool AutoExportVulnerabilityAssessmentCsv { get; set; } = false;
            public bool AutoExportVulnerabilityAssessmentPdf { get; set; } = false;

            // ── Diagnostics ──
            /// <summary>When true, silent catch blocks emit warnings to the log file. No restart required.</summary>
            public bool EnableDebugLogging { get; set; } = false;
            /// <summary>When true, real server names are replaced with SRV-001 aliases in log output.</summary>
            public bool AnonymiseServerNames { get; set; } = false;

            // ── Query Plan Icons ──
            /// <summary>When true, uses high-res individual PNG icons for query plans. When false, uses coloured sprite sheet (v1).</summary>
            public bool UseV2PlanIcons { get; set; } = false;

            // ── VA Query Visibility ──
            /// <summary>When true, the SQL query executed for each VA check is shown inline in the results table.</summary>
            public bool ShowVaQueries { get; set; } = false;

            // ── Onboarding ──
            // OnboardingComplete was REMOVED 2026-10-26 (lane bundle-dashboard-refresh-default): saved and never
            // read; the wizard shows while no server is configured (MainLayout). An old file's key is now a foreign
            // section, kept verbatim by ReloadForeignSections.

            /// <summary>
            /// Set true once the operator has DECLINED the break-glass recovery-password prompt at
            /// the end of onboarding (adminguard-breakglass, 2026-09-01 — the MIDDLE policy Adrian
            /// ruled). While this is true and no recovery password is configured, the recovery
            /// surfaces show a loud, persistent "recovery is unprotected" warning rather than
            /// re-prompting on every visit. Setting a recovery password later makes the warning moot.
            /// </summary>
            public bool RecoveryPasswordPromptDeclined { get; set; } = false;

            // ── Release Notes ──
            /// <summary>The last version for which the "What's new" modal was shown. Empty = never shown.</summary>
            public string LastSeenVersion { get; set; } = "";
            /// <summary>When true, shows the "What's new" modal automatically when the version changes.</summary>
            public bool ShowReleaseNotesOnUpdate { get; set; } = true;

            // ── No-Pants Mode ──
            /// <summary>When true, shows dangerous server-modification controls in dashboards. Off by default.</summary>
            public bool NoPantsMode { get; set; } = false;
            /// <summary>Whether the user has accepted the no-pants disclaimer at least once.</summary>
            public bool NoPantsDisclaimerAccepted { get; set; } = false;

            // ── Legacy certificate trust notice (U8 C10.4, SB-20) ──
            /// <summary>Ids of legacy-trust server records the operator acknowledged in the Servers page notice. Ids,
            /// not one bool, so a legacy record that appears later (a restored or copied connections file) is listed.
            /// Guard: ServersLegacyTrustNoticeTests.</summary>
            public List<string> LegacyCertificateTrustNoticeAckedIds { get; set; } = new();

            // ── App logo ──
            /// <summary>
            /// The mark the app shows: an <c>AppLogoCatalog</c> id. Stored verbatim, so an id a newer
            /// build wrote survives here; <see cref="GetAppLogoId"/> reads an unknown one as "standard".
            /// </summary>
            public string AppLogoId { get; set; } = Services.AppLogoCatalog.StandardId;

            // ── Accessibility ──
            /// <summary>When true, status indicators use a colorblind-safe palette (blue/yellow/orange) instead of red/green.</summary>
            public bool ColorBlindMode { get; set; } = false;
            public bool NarrationMode { get; set; } = false;

            // ── Report identity ──
            /// <summary>Company name shown on exported reports. Blank = none.</summary>
            public string ReportCompanyName { get; set; } = "";
            /// <summary>Operator / author name on reports. Blank = the local Windows username (without the computer name).</summary>
            public string ReportOperatorName { get; set; } = "";
            /// <summary>When true, exported reports carry a DRAFT watermark for non-production servers. Default OFF.</summary>
            public bool ReportDraftWatermark { get; set; } = false;

            // ── SoD preferred-state baseline (paid-only SoD Permissions Matrix, slice 2) ──
            /// <summary>Absolute path to the per-client preferred-state SoD baseline JSON the SoD
            /// Permissions Matrix diffs live collections against. Blank = no baseline configured (the
            /// page/PDF then render an honest "not configured" state, never a clean diff). Only ever set
            /// from the gated SoD page; unused in the community build (that page is compiled out).</summary>
            public string SodPreferredBaselinePath { get; set; } = "";

            // ── Live Sessions Monitoring ──
            /// <summary>Auto-refresh enabled for Live Sessions page.</summary>
            public bool SessionsAutoRefresh { get; set; } = true;
            /// <summary>Refresh interval in seconds for Live Sessions page.</summary>
            public int SessionsRefreshInterval { get; set; } = 5;
            /// <summary>Hide sleeping sessions by default.</summary>
            public bool SessionsHideSleeping { get; set; } = false;
            /// <summary>Show only blocked/blocking sessions.</summary>
            public bool SessionsShowOnlyBlocked { get; set; } = false;
            /// <summary>Hide low-IO sessions.</summary>
            public bool SessionsHideLowIO { get; set; } = false;
            /// <summary>Search text for filtering sessions.</summary>
            public string SessionsSearchText { get; set; } = "";
            /// <summary>Maximum number of sessions to display.</summary>
            public int SessionsMaxDisplay { get; set; } = 500;

            // ── Performance Inspector ──
            /// <summary>When true, enables performance tracing for dashboard loads.</summary>
            public bool EnablePerfInspector { get; set; } = true;

            // ── Query Concurrency ──
            /// <summary>Maximum concurrent heavy queries (TimeSeries panels). Default 5. Range 1-20.</summary>
            public int MaxHeavyConcurrent { get; set; } = 5;
            /// <summary>Maximum concurrent light queries (StatCard, BarGauge, CheckStatus, DataGrid). Default 10. Range 2-50.</summary>
            public int MaxLightConcurrent { get; set; } = 10;
            /// <summary>Maximum concurrent queries per individual server. Default 3. Range 1-10.</summary>
            public int MaxConcurrentPerServer { get; set; } = 3;
            /// <summary>
            /// Concurrent queries per instance during an AUDIT run (CheckExecutionService's
            /// per-instance throttle). Range 1-16, default 7 — 7 is the value that shipped as a
            /// hard-coded constant before this setting existed, so an upgraded install with no
            /// stored value behaves exactly as it did before. Distinct from
            /// <see cref="MaxConcurrentPerServer"/>, which governs the live dashboard orchestrator.
            /// </summary>
            public int AuditMaxConcurrentPerInstance { get; set; } = AuditConcurrencyDefault;
            /// <summary>When true, temporarily raises concurrency limits during burst periods.</summary>
            public bool EnableBurstMode { get; set; } = false;
            /// <summary>Multiplier applied to concurrency limits during burst mode. Default 2.0. Range 1.0-5.0.</summary>
            public double BurstConcurrencyMultiplier { get; set; } = 2.0;
            /// <summary>Duration of burst mode in seconds. Default 60. Range 10-300.</summary>
            public int BurstDurationSec { get; set; } = 60;

            // ── Cache ──
            /// <summary>Maximum data points returned per chart series from the SQLite cache. Lower = less memory, faster render.</summary>
            public int ChartDataPointCap { get; set; } = 2000;

            // ── Welcome tour ──
            /// <summary>True once the user has either taken or dismissed the first-launch
            /// welcome tour. Suppresses the CTA toast on subsequent launches. Users can
            /// re-trigger the tour from Settings.</summary>
            public bool HasSeenWelcomeTour { get; set; } = false;

            // ── Remediation Cost Estimate ──
            /// <summary>When true, CIO Dashboard displays the estimated remediation cost block. Off hides the costing entirely.</summary>
            public bool ShowRemediationCost { get; set; } = true;
            /// <summary>Hourly rate (USD) used to compute the raw technical labour line.</summary>
            public double RemediationHourlyRate { get; set; } = 295.0;
            /// <summary>Compliance tier driving the project-cost multiplier. One of: "None", "SOC2", "ISO27001", "PCI", "SOX", "HIPAA".</summary>
            public string ComplianceTier { get; set; } = "None";
            /// <summary>Optional consultancy brand displayed in the dashboard conversion footer. Blank hides the footer entirely.</summary>
            public string ConsultancyName { get; set; } = "";
            /// <summary>Typical engagement duration string (e.g. "1-2 weeks"). Shown alongside ConsultancyName. Hidden if blank.</summary>
            public string EngagementDuration { get; set; } = "";
            /// <summary>Monthly OPEX per server (NZD) — running costs + ops management + support services. Drives 3-year TCO calculation.</summary>
            public double MonthlyOpexPerServerNZD { get; set; } = 400.0;

            // ── Threshold-Based Highlighting (triage aid; not monitoring) ──
            /// <summary>When true, rows/bubbles exceeding any configured threshold are highlighted. Off by default — opt-in.</summary>
            public bool ThresholdsEnabled { get; set; } = false;
            /// <summary>CPU time threshold in milliseconds. Sessions with CpuTime &gt;= this value are highlighted. 0 = disabled.</summary>
            public int ThresholdCpuMs { get; set; } = 5000;
            /// <summary>Wait time threshold in milliseconds. Sessions with WaitTime &gt;= this value are highlighted. 0 = disabled.</summary>
            public int ThresholdWaitTimeMs { get; set; } = 1000;
            /// <summary>Memory threshold in MB. Sessions with MemoryUsageKB / 1024 &gt;= this value are highlighted. 0 = disabled.</summary>
            public int ThresholdMemoryMb { get; set; } = 0;
            /// <summary>Logical reads threshold in KB. Sessions with LogicalReads &gt;= this value are highlighted. 0 = disabled.</summary>
            public int ThresholdReadsKb { get; set; } = 0;
            /// <summary>Writes threshold in KB. Sessions with Writes &gt;= this value are highlighted. 0 = disabled.</summary>
            public int ThresholdWritesKb { get; set; } = 0;
            /// <summary>Total elapsed time threshold in milliseconds. Sessions with TotalElapsedTime &gt;= this value are highlighted. 0 = disabled.</summary>
            public int ThresholdDurationMs { get; set; } = 5000;

            // ── Updates ──
            /// <summary>Optional HTTP/HTTPS proxy URL for update checks. Null = use system proxy.</summary>
            public string? UpdateProxyUrl { get; set; }

            // ── Alert Baseline ──
            /// <summary>When true, alert evaluation collects baseline samples and applies IQR-based dynamic thresholds.</summary>
            public bool AlertBaselineEnabled { get; set; } = true;
            /// <summary>When true, baseline thresholds are computed per-server rather than globally across all servers.</summary>
            public bool AlertBaselinePerServer { get; set; } = true;

            // ── Notifications ──
            /// <summary>When false, toast notifications are suppressed (the nav notifications switch is off).</summary>
            public bool NotificationsEnabled { get; set; } = true;

            // ── Experimental Mode ──
            /// <summary>When true, shows experimental/preview features that are not yet production-ready.</summary>
            public bool ExperimentalMode { get; set; } = false;
            /// <summary>When true, shows the Maturity Roadmap page in the nav. Requires No-Pants + Experimental. Off by default.</summary>
            public bool ShowMaturityRoadmap { get; set; } = false;

            // ── Vulnerability Assessment Scheduled PDF ──
            public bool VaScheduledPdfEnabled { get; set; } = false;
            public string VaScheduledPdfType { get; set; } = "Weekly";
            public string VaScheduledPdfTime { get; set; } = "07:30";
            public int VaScheduledPdfDayOfWeek { get; set; } = 1;
            public int VaScheduledPdfDayOfMonth { get; set; } = 1;
            public DateTime VaScheduledPdfLastRun { get; set; } = DateTime.MinValue;

            // ── Roadmap Scheduled PDF ──
            /// <summary>When true, the Diagnostics Roadmap page auto-exports a PDF on the configured schedule.</summary>
            public bool RoadmapScheduledPdfEnabled { get; set; } = false;
            /// <summary>Schedule type: "Daily", "Weekly", "Monthly".</summary>
            public string RoadmapScheduledPdfType { get; set; } = "Weekly";
            /// <summary>Time of day in HH:mm for the scheduled export.</summary>
            public string RoadmapScheduledPdfTime { get; set; } = "07:00";
            /// <summary>Day of week (0=Sun…6=Sat) for Weekly schedule.</summary>
            public int RoadmapScheduledPdfDayOfWeek { get; set; } = 1; // Monday
            /// <summary>Day of month (1-28) for Monthly schedule.</summary>
            public int RoadmapScheduledPdfDayOfMonth { get; set; } = 1;
            /// <summary>When true, exports one PDF per domain instead of a combined PDF.</summary>
            public bool RoadmapScheduledPdfSplitByDomain { get; set; } = false;
            /// <summary>Last time the scheduled roadmap PDF was exported (UTC).</summary>
            public DateTime RoadmapScheduledPdfLastRun { get; set; } = DateTime.MinValue;

            /// <summary>Immutable snapshot of VA schedule settings for thread-safe reads.</summary>
            public record VaScheduleSnapshot(
                bool Enabled,
                string Type,
                string Time,
                int DayOfWeek,
                int DayOfMonth,
                DateTime LastRun)
            {
                public VaScheduleSnapshot(UserSettings s) : this(
                    s.VaScheduledPdfEnabled,
                    s.VaScheduledPdfType,
                    s.VaScheduledPdfTime,
                    s.VaScheduledPdfDayOfWeek,
                    s.VaScheduledPdfDayOfMonth,
                    s.VaScheduledPdfLastRun)
                { }
            }

            /// <summary>Immutable snapshot of roadmap schedule settings for thread-safe reads.</summary>
            public record RoadmapScheduleSnapshot(
                bool Enabled,
                string Type,
                string Time,
                int DayOfWeek,
                int DayOfMonth,
                bool SplitByDomain,
                DateTime LastRun)
            {
                public RoadmapScheduleSnapshot(UserSettings s) : this(
                    s.RoadmapScheduledPdfEnabled,
                    s.RoadmapScheduledPdfType,
                    s.RoadmapScheduledPdfTime,
                    s.RoadmapScheduledPdfDayOfWeek,
                    s.RoadmapScheduledPdfDayOfMonth,
                    s.RoadmapScheduledPdfSplitByDomain,
                    s.RoadmapScheduledPdfLastRun)
                { }
            }

            /// <summary>
            /// Top-level keys in user-settings.json that this class does not model — today just
            /// "License", which <c>UserSettingsLicenseExtensions</c> writes directly. Serializing
            /// the POCO used to drop them, so saving any setting deactivated an installed licence.
            /// Refreshed from disk on every save (see <see cref="ReloadForeignSections"/>) because
            /// that writer bypasses this service.
            /// </summary>
            [JsonExtensionData]
            public Dictionary<string, JsonElement> ForeignSections { get; set; } = new();
        }

        /// <summary>
        /// JSON names of every property this POCO owns. Anything else found in the file is
        /// foreign data to be preserved verbatim.
        /// </summary>
        private static readonly HashSet<string> KnownPropertyNames =
            typeof(UserSettings).GetProperties()
                .Where(p => p.Name != nameof(UserSettings.ForeignSections))
                .Select(p => p.Name)
                .ToHashSet(StringComparer.Ordinal);

        /// <summary>
        /// How user-settings.json came off disk. See <see cref="SaveSettingsChecked"/> for why this file is
        /// guarded at the grade of a credential store rather than of a preferences file.
        /// </summary>
        private ConfigLoadOutcome _load = ConfigLoadOutcome.Missing;

        private string? _quarantine;

        /// <summary>
        /// True when user-settings.json exists and did not load — so every setting this service
        /// reports is a built-in default rather than the user's, and saves are refused.
        /// </summary>
        public bool IsStoreDamaged { get { lock (_lock) return _load is ConfigLoadOutcome.Unreadable or ConfigLoadOutcome.Empty; } }

        /// <summary>What to do about it. The ONE register — never a locally written sentence.</summary>
        public string DescribeStoreRecovery()
        {
            lock (_lock) return ConfigFileHelper.DescribeStoreRecovery(_load, _quarantine);
        }

        private UserSettings LoadSettings()
            => ConfigFileHelper.Load<UserSettings>(_settingsFilePath, null, out _load, out _quarantine);

        /// <summary>
        /// Persists the settings object. <b>REFUSED when user-settings.json exists and did not
        /// load</b>, and the reason is not the settings.
        ///
        /// <para>This file is not only preferences. It carries the top-level <c>License</c> section —
        /// the client name and the DPAPI-wrapped licence key — written by a different writer
        /// (<c>UserSettingsLicenseExtensions</c>) and carried through here as
        /// <see cref="UserSettings.ForeignSections"/>. That carry-through is exactly what breaks
        /// under damage: <see cref="ReloadForeignSections"/> re-reads the raw file to recover
        /// unmodelled keys, its parse throws on a damaged one, and its documented fallback is to
        /// "keep whatever we already hold" — which, when the load ALSO failed, is an empty set. So
        /// the save writes a file with no License section at all. Setting the theme deactivates the
        /// install, and overwrites the file that still held the key.</para>
        ///
        /// <para>That is the same defect this method was already fixed for once: serialising the
        /// POCO over the whole file used to delete the License section outright. The fallback added
        /// then is right in its own terms — "losing a licence to a transient read failure would be
        /// worse than a stale carry-over" — it just cannot see the case where there is no carry-over
        /// to be stale. Refusing the write is that same judgement applied one state further out.</para>
        ///
        /// <para><b>The outcome (K7a, lane antigravity-waves-1-7-land).</b> INVARIANT: a settings save that failed
        /// is never shown as saved. This returns the EXISTING <see cref="StoreWriteOutcome"/>:
        /// <see cref="StoreWriteOutcome.RefusedStoreUnreadable"/> for the refusal above,
        /// <see cref="StoreWriteOutcome.WriteFailed"/> when the write was allowed and then failed (a read-only
        /// file, a handle held past the mover's retries), else <see cref="StoreWriteOutcome.Saved"/>. The outcome is
        /// the RETURN VALUE of this call, decided inside the lock; there is no shared last-outcome field, so two
        /// saves that race each read their own. A setter whose caller shows "saved" or writes an audit row returns
        /// it (<see cref="SetUpdateProxyUrl"/> is the first); the page tests it BEFORE the toast and the audit row.
        /// Guard: SettingsSaveOutcomeCensusTests (every page method that saves and then shows success reads an
        /// outcome first; from the IL).</para>
        ///
        /// <para><b>The lock is held across the write, and the write can wait.</b> ConfigFileHelper.Save promotes
        /// its temp file through AtomicFileMover, which retries a held target for up to 1,575 ms. So a save that
        /// meets a held user-settings.json holds <c>_lock</c> for at most that long, and every getter waits behind
        /// it. Bounded, and accepted: releasing the lock before the write would let two saves interleave their
        /// read of the foreign sections and their write.</para>
        /// </summary>
        public StoreWriteOutcome SaveSettingsChecked()
        {
            lock (_lock)
            {
                if (ConfigFileHelper.WouldOverwriteUnreadStore(_load, StoreWriteIntent.FromLoadedStore))
                {
                    Serilog.Log.Warning(
                        "[UserSettings] Refused to write {Path}: it exists and did not load ({Outcome}), so the "
                        + "settings in memory are built-in defaults and the file's unmodelled sections — the "
                        + "License, holding this install's client name and wrapped licence key — could not be read "
                        + "back either. Writing would deactivate the install. The file is unchanged. {Recovery}",
                        _settingsFilePath, _load,
                        ConfigFileHelper.DescribeStoreRecovery(_load, _quarantine));
                    return StoreWriteOutcome.RefusedStoreUnreadable;
                }

                try
                {
                    ReloadForeignSections(_settings);
                    ConfigFileHelper.Save(_settingsFilePath, _settings);

                    // The file is now this object, written whole — so an install whose settings file
                    // was repaired on disk and re-read starts saving again. Not set when the write
                    // throws: the damage stands and must keep refusing.
                    _load = ConfigLoadOutcome.Loaded;
                    _quarantine = null;
                    return StoreWriteOutcome.Saved;
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "[UserSettings] Failed to save user settings to {Path}", _settingsFilePath);
                    return StoreWriteOutcome.WriteFailed;
                }
            }
        }

        /// <summary>
        /// <see cref="SaveSettingsChecked"/> for a caller that shows nothing about the save (a preference toggle
        /// with no "saved" message and no audit row). The refusal and the failure are still logged. A caller that
        /// shows success or audits calls <see cref="SaveSettingsChecked"/>, or a setter that returns the outcome.
        /// </summary>
        public void SaveSettings() => SaveSettingsChecked();

        /// <summary>
        /// INVARIANT (A1-G10, lane antigravity-waves-1-7-land; ruled 2026-12-01): <b>a setting that was not saved is
        /// not kept in memory either.</b> Every setter and <see cref="ResetToDefaults"/> changes the value, saves,
        /// and, when the save did not write (<see cref="StoreWriteOutcome.WriteFailed"/> or
        /// <see cref="StoreWriteOutcome.RefusedStoreUnreadable"/>), puts the PREVIOUS value back, so the service never
        /// reports a value the file does not hold and a page that reverts its control agrees with it. A change
        /// event is raised only for a value that was kept. ONE lock hold covers the change, the save and the
        /// restore: two setters cannot interleave, and no reader sees the value that is about to be taken back
        /// outside that hold. Every setter goes through here (or, for <see cref="ResetToDefaults"/>, the same three
        /// steps on the whole object); the guard that enumerates the public mutators by reflection and drives each
        /// one against a read-only and a damaged file is <c>UserSettingsRollbackTests</c>.
        /// </summary>
        private StoreWriteOutcome SaveOrRestore<T>(Func<UserSettings, T> read, Action<UserSettings, T> write, T value)
        {
            lock (_lock)
            {
                var previous = read(_settings);
                write(_settings, value);
                var outcome = SaveSettingsChecked();
                if (!WasKept(outcome)) write(_settings, previous);
                return outcome;
            }
        }

        /// <summary>False for the two outcomes of a save that wrote nothing it was asked to write (see <see cref="SaveOrRestore{T}"/>).</summary>
        private static bool WasKept(StoreWriteOutcome outcome) =>
            outcome != StoreWriteOutcome.WriteFailed && outcome != StoreWriteOutcome.RefusedStoreUnreadable;

        // IUserSettingsService keeps these setters void (K7a): the interface is what services and test fakes hold, and
        // none of them shows a save result. A page injects this class, so it gets the outcome-returning members below.
        void Services.IUserSettingsService.SetNoPantsMode(bool enabled) => SetNoPantsMode(enabled);
        void Services.IUserSettingsService.SetNoPantsDisclaimerAccepted(bool accepted) => SetNoPantsDisclaimerAccepted(accepted);
        void Services.IUserSettingsService.SetMaxHeavyConcurrent(int limit) => SetMaxHeavyConcurrent(limit);
        void Services.IUserSettingsService.SetMaxLightConcurrent(int limit) => SetMaxLightConcurrent(limit);
        void Services.IUserSettingsService.SetAuditMaxConcurrentPerInstance(int limit) => SetAuditMaxConcurrentPerInstance(limit);
        void Services.IUserSettingsService.SetFastAppLoad(bool enabled) => SetFastAppLoad(enabled);
        void Services.IUserSettingsService.SetThresholdsEnabled(bool enabled) => SetThresholdsEnabled(enabled);
        void Services.IUserSettingsService.SetThresholdCpuMs(int ms) => SetThresholdCpuMs(ms);
        void Services.IUserSettingsService.SetThresholdWaitTimeMs(int ms) => SetThresholdWaitTimeMs(ms);
        void Services.IUserSettingsService.SetThresholdMemoryMb(int mb) => SetThresholdMemoryMb(mb);
        void Services.IUserSettingsService.SetThresholdReadsKb(int kb) => SetThresholdReadsKb(kb);
        void Services.IUserSettingsService.SetThresholdWritesKb(int kb) => SetThresholdWritesKb(kb);
        void Services.IUserSettingsService.SetThresholdDurationMs(int ms) => SetThresholdDurationMs(ms);

        /// <summary>
        /// Replaces <see cref="UserSettings.ForeignSections"/> with whatever unmodelled top-level
        /// keys are on disk right now. Replace rather than merge, so a section another writer has
        /// removed (e.g. ClearLicense) is not resurrected by the next save. Leaves the existing
        /// set untouched if the file cannot be read — losing a licence to a transient read failure
        /// would be worse than a stale carry-over.
        /// </summary>
        private void ReloadForeignSections(UserSettings target)
        {
            try
            {
                if (!File.Exists(_settingsFilePath))
                {
                    target.ForeignSections.Clear();
                    return;
                }

                var json = File.ReadAllText(_settingsFilePath);
                if (string.IsNullOrWhiteSpace(json)) { target.ForeignSections.Clear(); return; }

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

                var onDisk = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (KnownPropertyNames.Contains(prop.Name)) continue;
                    onDisk[prop.Name] = prop.Value.Clone();
                }
                target.ForeignSections = onDisk;
            }
            catch (Exception ex)
            {
                // Keep whatever we already hold; do not blank the file's foreign sections.
                System.Diagnostics.Debug.WriteLine($"[UserSettings] Could not re-read foreign sections: {ex.Message}");
            }
        }

        /// <summary>
        /// Resets every modelled setting to its factory default and saves. The License section is
        /// not a modelled setting and is carried through by the save — resetting preferences does
        /// not deactivate the install. Use ClearLicense to remove a licence.
        /// </summary>
        public StoreWriteOutcome ResetToDefaults()
        {
            string previousLogo;
            StoreWriteOutcome outcome;
            lock (_lock)
            {
                var previous = _settings;
                previousLogo = Services.AppLogoCatalog.Resolve(_settings.AppLogoId).Id;
                _settings = new UserSettings();
                // A reset is a fresh choice of defaults, so the one-time 15 s move must never re-run over it.
                _settings.RefreshDefaultMovedTo300 = true;
                outcome = SaveSettingsChecked();
                // A1-G10: a reset that was not saved did not happen. The object that was live is live again, and no
                // listener is told of a change (see SaveOrRestore).
                if (!WasKept(outcome)) _settings = previous;
            }
            if (!WasKept(outcome)) return outcome;
            // Fire mode-change events so NavMenu toggles update immediately
            OnNoPantsModeChanged?.Invoke(false);
            OnExperimentalModeChanged?.Invoke(false);
            // I7: the reset changes the stored AppLogoId too, so the window, tray and brand follow it.
            if (!string.Equals(previousLogo, Services.AppLogoCatalog.StandardId, StringComparison.Ordinal))
                OnAppLogoChanged?.Invoke(Services.AppLogoCatalog.StandardId);
            return outcome;
        }

        // ── UX / Appearance ──
        public bool GetEnableAnimations() { lock (_lock) return _settings.EnableAnimations; }
        public void SetEnableAnimations(bool enabled)
        {
            SaveOrRestore(store => store.EnableAnimations, (store, x) => store.EnableAnimations = x, enabled);
        }

        // ── Fast App Load ──
        public bool GetFastAppLoad() { lock (_lock) return _settings.FastAppLoad; }
        public StoreWriteOutcome SetFastAppLoad(bool enabled)
        {
            return SaveOrRestore(store => store.FastAppLoad, (store, x) => store.FastAppLoad = x, enabled);
        }

        public int GetRefreshInterval() { lock (_lock) return _settings.RefreshIntervalSeconds; }

        public void SetRefreshInterval(int seconds)
        {
            SaveOrRestore(store => store.RefreshIntervalSeconds, (store, x) => store.RefreshIntervalSeconds = x, seconds);
        }

        public bool GetAutoRefresh() { lock (_lock) return _settings.AutoRefresh; }

        public void SetAutoRefresh(bool enabled)
        {
            SaveOrRestore(store => store.AutoRefresh, (store, x) => store.AutoRefresh = x, enabled);
        }

        public int GetDefaultTimeRange() { lock (_lock) return _settings.DefaultTimeRangeMinutes; }

        public void SetDefaultTimeRange(int minutes)
        {
            SaveOrRestore(store => store.DefaultTimeRangeMinutes, (store, x) => store.DefaultTimeRangeMinutes = x, minutes);
        }

        public bool GetShowDiagnosticPane() { lock (_lock) return _settings.ShowDiagnosticPane; }

        public void SetShowDiagnosticPane(bool enabled)
        {
            SaveOrRestore(store => store.ShowDiagnosticPane, (store, x) => store.ShowDiagnosticPane = x, enabled);
        }

        public bool GetKeepDiagnosticProcedures() { lock (_lock) return _settings.KeepDiagnosticProcedures; }
        public void SetKeepDiagnosticProcedures(bool keep) { SaveOrRestore(store => store.KeepDiagnosticProcedures, (store, x) => store.KeepDiagnosticProcedures = x, keep); }
        public bool GetReinstallDiagnosticProcedures() { lock (_lock) return _settings.ReinstallDiagnosticProcedures; }
        public void SetReinstallDiagnosticProcedures(bool reinstall) { SaveOrRestore(store => store.ReinstallDiagnosticProcedures, (store, x) => store.ReinstallDiagnosticProcedures = x, reinstall); }

        public string GetLandingView() { lock (_lock) return string.IsNullOrWhiteSpace(_settings.LandingView) ? "hero" : _settings.LandingView; }

        public void SetLandingView(string view)
        {
            SaveOrRestore(store => store.LandingView, (store, x) => store.LandingView = x, view);
        }

        public string GetDataSource() { lock (_lock) return _settings.DataSource; }

        public void SetDataSource(string source)
        {
            SaveOrRestore(store => store.DataSource, (store, x) => store.DataSource = x, source);
        }

        public int GetZoomLevel() { lock (_lock) return _settings.ZoomLevel; }

        public void SetZoomLevel(int zoomPercent)
        {
            if (WasKept(SaveOrRestore(store => store.ZoomLevel, (store, x) => store.ZoomLevel = x, zoomPercent)))
                OnZoomChanged?.Invoke(zoomPercent);
        }

        /// <summary>
        /// Fired when zoom level changes so MainWindow can apply it to WebView2.
        /// </summary>
        public event Action<int>? OnZoomChanged;

        // ── Debug Logging ──
        public bool GetDebugLogging() { lock (_lock) return _settings.EnableDebugLogging; }

        public void SetDebugLogging(bool enabled)
        {
            if (WasKept(SaveOrRestore(store => store.EnableDebugLogging, (store, x) => store.EnableDebugLogging = x, enabled)))
                OnDebugLoggingChanged?.Invoke(enabled);
        }

        /// <summary>Fired when debug logging is toggled so App can adjust Serilog level at runtime.</summary>
        public event Action<bool>? OnDebugLoggingChanged;

        // ── Anonymise Server Names in Logs ──
        public bool GetAnonymiseServerNames() { lock (_lock) return _settings.AnonymiseServerNames; }

        public void SetAnonymiseServerNames(bool enabled)
        {
            if (!WasKept(SaveOrRestore(store => store.AnonymiseServerNames, (store, x) => store.AnonymiseServerNames = x, enabled)))
                return;   // A1-G10: the switch did not move, so the alias map stays

            // When the user disables anonymisation, drop the existing alias
            // map so previously-anonymised log entries don't keep their old
            // aliases on subsequent runs. Symmetric reset on enable too —
            // forces a fresh allocation of aliases rather than reusing
            // stale ones from a prior session.
            LogAnon.Reset();
        }

        // ── Query Plan Icons ──
        public bool GetUseV2PlanIcons() { lock (_lock) return _settings.UseV2PlanIcons; }

        public void SetUseV2PlanIcons(bool enabled)
        {
            SaveOrRestore(store => store.UseV2PlanIcons, (store, x) => store.UseV2PlanIcons = x, enabled);
        }

        // ── VA Query Visibility ──
        public bool GetShowVaQueries() { lock (_lock) return _settings.ShowVaQueries; }

        public void SetShowVaQueries(bool enabled)
        {
            SaveOrRestore(store => store.ShowVaQueries, (store, x) => store.ShowVaQueries = x, enabled);
        }

        // ── No-Pants Mode ──
        public bool GetNoPantsMode() { lock (_lock) return BuildModules.Community ? false : _settings.NoPantsMode; }

        public StoreWriteOutcome SetNoPantsMode(bool enabled)
        {
            if (BuildModules.Community) return StoreWriteOutcome.NothingToWrite;
            var outcome = SaveOrRestore(store => store.NoPantsMode, (store, x) => store.NoPantsMode = x, enabled);
            if (WasKept(outcome)) OnNoPantsModeChanged?.Invoke(enabled);
            return outcome;
        }

        public bool GetNoPantsDisclaimerAccepted() { lock (_lock) return _settings.NoPantsDisclaimerAccepted; }

        /// <summary>The acknowledged legacy-trust record Ids (a copy).</summary>
        public IReadOnlyList<string> GetLegacyCertificateTrustNoticeAckedIds()
        {
            lock (_lock) return (_settings.LegacyCertificateTrustNoticeAckedIds ?? new List<string>()).ToList();
        }

        /// <summary>Adds record Ids to the acknowledged set and saves. Ids already present are not duplicated.</summary>
        public void AddLegacyCertificateTrustNoticeAckedIds(IEnumerable<string> ids)
        {
            lock (_lock)
            {
                // A1-G10: the ids are added to a COPY, so a save that fails puts the list that was there back untouched.
                var list = (_settings.LegacyCertificateTrustNoticeAckedIds ?? new List<string>()).ToList();
                foreach (var id in ids)
                    if (!string.IsNullOrEmpty(id) && !list.Contains(id, StringComparer.Ordinal)) list.Add(id);
                SaveOrRestore(store => store.LegacyCertificateTrustNoticeAckedIds, (store, x) => store.LegacyCertificateTrustNoticeAckedIds = x, list);
            }
        }

        public StoreWriteOutcome SetNoPantsDisclaimerAccepted(bool accepted)
        {
            return SaveOrRestore(store => store.NoPantsDisclaimerAccepted, (store, x) => store.NoPantsDisclaimerAccepted = x, accepted);
        }

        /// <summary>Fired when no-pants mode is toggled so dashboard components can show/hide dangerous controls.</summary>
        public event Action<bool>? OnNoPantsModeChanged;

        // ── App logo ──
        // The NoPantsMode SHAPE without its community guard: the logo ships in both profiles.
        // ⚠ Invariant I7: EVERY path that changes the stored AppLogoId raises OnAppLogoChanged.
        // Today two: SetAppLogoId below and ResetToDefaults. UserSettingsAppLogoTests pins both.
        /// <summary>The current app logo id, normalised: an unknown stored id reads as "standard" (one warning).</summary>
        public string GetAppLogoId()
        {
            string? stored;
            lock (_lock) stored = _settings.AppLogoId;
            return Services.AppLogoCatalog.Normalise(stored);
        }

        /// <summary>
        /// Stores <paramref name="id"/> normalised through <c>AppLogoCatalog.Resolve</c> (unknown
        /// means "standard"), saves, and raises <see cref="OnAppLogoChanged"/> only when the
        /// normalised value changed. Raised outside the lock.
        /// </summary>
        public void SetAppLogoId(string? id)
        {
            var next = Services.AppLogoCatalog.Resolve(id).Id;
            bool changed;
            lock (_lock)
            {
                changed = !string.Equals(
                    Services.AppLogoCatalog.Resolve(_settings.AppLogoId).Id, next, StringComparison.Ordinal);
                // A1-G10: a logo that was not saved is not kept, and nobody is told it changed.
                changed &= WasKept(SaveOrRestore(store => store.AppLogoId, (store, x) => store.AppLogoId = x, next));
            }
            if (changed) OnAppLogoChanged?.Invoke(next);
        }

        /// <summary>Fired with the new normalised id when the app logo changes, so the brand, window, tray and favicon follow it.</summary>
        public event Action<string>? OnAppLogoChanged;

        // ── Color-Blind Mode ──
        public bool GetColorBlindMode() { lock (_lock) return _settings.ColorBlindMode; }
        public void SetColorBlindMode(bool enabled)
        {
            SaveOrRestore(store => store.ColorBlindMode, (store, x) => store.ColorBlindMode = x, enabled);
            OnColorBlindModeChanged?.Invoke(enabled);
        }
        public event Action<bool>? OnColorBlindModeChanged;

        // ── Narration Mode (progressive disclosure: opinionated commentary on demand) ──
        public bool GetNarrationMode() { lock (_lock) return _settings.NarrationMode; }
        public void SetNarrationMode(bool enabled)
        {
            SaveOrRestore(store => store.NarrationMode, (store, x) => store.NarrationMode = x, enabled);
            OnNarrationModeChanged?.Invoke(enabled);
        }
        public event Action<bool>? OnNarrationModeChanged;

        // ── Report identity ──
        public string GetReportCompanyName()  { lock (_lock) return _settings.ReportCompanyName ?? ""; }
        public void   SetReportCompanyName(string v) { SaveOrRestore(store => store.ReportCompanyName, (store, x) => store.ReportCompanyName = x, v ?? ""); }
        public string GetReportOperatorName() { lock (_lock) return _settings.ReportOperatorName ?? ""; }
        public void   SetReportOperatorName(string v) { SaveOrRestore(store => store.ReportOperatorName, (store, x) => store.ReportOperatorName = x, v ?? ""); }
        public bool   GetReportDraftWatermark()  { lock (_lock) return _settings.ReportDraftWatermark; }
        public void   SetReportDraftWatermark(bool v) { SaveOrRestore(store => store.ReportDraftWatermark, (store, x) => store.ReportDraftWatermark = x, v); }

        // ── SoD preferred-state baseline path (paid-only; community returns blank — the SoD page that
        //    sets it is compiled out there, mirroring the NoPantsMode community guard above). ──
        public string GetSodPreferredBaselinePath() { lock (_lock) return BuildModules.Community ? "" : (_settings.SodPreferredBaselinePath ?? ""); }
        public StoreWriteOutcome   SetSodPreferredBaselinePath(string v) { return SaveOrRestore(store => store.SodPreferredBaselinePath, (store, x) => store.SodPreferredBaselinePath = x, v ?? ""); }

        // ── Alert Baseline ──
        public bool GetAlertBaselineEnabled() { lock (_lock) return _settings.AlertBaselineEnabled; }
        public void SetAlertBaselineEnabled(bool enabled)
        {
            SaveOrRestore(store => store.AlertBaselineEnabled, (store, x) => store.AlertBaselineEnabled = x, enabled);
            OnAlertBaselineEnabledChanged?.Invoke(enabled);
        }
        public event Action<bool>? OnAlertBaselineEnabledChanged;

        public bool GetAlertBaselinePerServer() { lock (_lock) return _settings.AlertBaselinePerServer; }
        public void SetAlertBaselinePerServer(bool enabled)
        {
            SaveOrRestore(store => store.AlertBaselinePerServer, (store, x) => store.AlertBaselinePerServer = x, enabled);
        }

        // ── Experimental Mode ──
        public bool GetExperimentalMode() { lock (_lock) return BuildModules.Community ? false : _settings.ExperimentalMode; }

        public void SetExperimentalMode(bool enabled)
        {
            if (BuildModules.Community) return;
            if (WasKept(SaveOrRestore(store => store.ExperimentalMode, (store, x) => store.ExperimentalMode = x, enabled)))
                OnExperimentalModeChanged?.Invoke(enabled);
        }

        /// <summary>Fired when experimental mode is toggled.</summary>
        public event Action<bool>? OnExperimentalModeChanged;

        // ── Notifications ──
        public bool GetNotificationsEnabled() { lock (_lock) return _settings.NotificationsEnabled; }

        public void SetNotificationsEnabled(bool enabled)
        {
            if (WasKept(SaveOrRestore(store => store.NotificationsEnabled, (store, x) => store.NotificationsEnabled = x, enabled)))
                OnNotificationsEnabledChanged?.Invoke(enabled);
        }

        /// <summary>Fired when the notifications switch is toggled.</summary>
        public event Action<bool>? OnNotificationsEnabledChanged;

        // ── Maturity Roadmap ──
        public bool GetShowMaturityRoadmap() { lock (_lock) return _settings.ShowMaturityRoadmap; }
        public void SetShowMaturityRoadmap(bool enabled)
        {
            SaveOrRestore(store => store.ShowMaturityRoadmap, (store, x) => store.ShowMaturityRoadmap = x, enabled);
            OnShowMaturityRoadmapChanged?.Invoke(enabled);
        }

        /// <summary>Fired when Show Maturity Roadmap is toggled.</summary>
        public event Action<bool>? OnShowMaturityRoadmapChanged;

        // ── Performance Inspector ──
        public bool GetEnablePerfInspector() { lock (_lock) return _settings.EnablePerfInspector; }
        public void SetEnablePerfInspector(bool enabled)
        {
            SaveOrRestore(store => store.EnablePerfInspector, (store, x) => store.EnablePerfInspector = x, enabled);
        }

        // ── Break-glass recovery-password prompt (adminguard-breakglass) ──
        public bool GetRecoveryPasswordPromptDeclined() { lock (_lock) return _settings.RecoveryPasswordPromptDeclined; }
        public void SetRecoveryPasswordPromptDeclined(bool declined) { SaveOrRestore(store => store.RecoveryPasswordPromptDeclined, (store, x) => store.RecoveryPasswordPromptDeclined = x, declined); }

        // ── Release Notes ──
        public string GetLastSeenVersion() { lock (_lock) return _settings.LastSeenVersion; }
        public void SetLastSeenVersion(string version) { SaveOrRestore(store => store.LastSeenVersion, (store, x) => store.LastSeenVersion = x, version); }
        public bool GetShowReleaseNotesOnUpdate() { lock (_lock) return _settings.ShowReleaseNotesOnUpdate; }
        public void SetShowReleaseNotesOnUpdate(bool value) { SaveOrRestore(store => store.ShowReleaseNotesOnUpdate, (store, x) => store.ShowReleaseNotesOnUpdate = x, value); }

        // ── Live Sessions Monitoring ──
        public bool GetSessionsAutoRefresh() { lock (_lock) return _settings.SessionsAutoRefresh; }
        public void SetSessionsAutoRefresh(bool value) { SaveOrRestore(store => store.SessionsAutoRefresh, (store, x) => store.SessionsAutoRefresh = x, value); }

        public int GetSessionsRefreshInterval() { lock (_lock) return _settings.SessionsRefreshInterval; }
        public void SetSessionsRefreshInterval(int seconds) { SaveOrRestore(store => store.SessionsRefreshInterval, (store, x) => store.SessionsRefreshInterval = x, seconds); }

        public bool GetSessionsHideSleeping() { lock (_lock) return _settings.SessionsHideSleeping; }
        public void SetSessionsHideSleeping(bool value) { SaveOrRestore(store => store.SessionsHideSleeping, (store, x) => store.SessionsHideSleeping = x, value); }

        public bool GetSessionsShowOnlyBlocked() { lock (_lock) return _settings.SessionsShowOnlyBlocked; }
        public void SetSessionsShowOnlyBlocked(bool value) { SaveOrRestore(store => store.SessionsShowOnlyBlocked, (store, x) => store.SessionsShowOnlyBlocked = x, value); }

        public bool GetSessionsHideLowIO() { lock (_lock) return _settings.SessionsHideLowIO; }
        public void SetSessionsHideLowIO(bool value) { SaveOrRestore(store => store.SessionsHideLowIO, (store, x) => store.SessionsHideLowIO = x, value); }

        public string GetSessionsSearchText() { lock (_lock) return _settings.SessionsSearchText; }
        public void SetSessionsSearchText(string text) { SaveOrRestore(store => store.SessionsSearchText, (store, x) => store.SessionsSearchText = x, text); }

        public int GetSessionsMaxDisplay() { lock (_lock) return _settings.SessionsMaxDisplay; }
        public void SetSessionsMaxDisplay(int count) { SaveOrRestore(store => store.SessionsMaxDisplay, (store, x) => store.SessionsMaxDisplay = x, count); }

        // The getters below clamp as well as their setters. A hand-edited or older
        // user-settings.json otherwise feeds these values straight into SemaphoreSlim and
        // Take() calls, where 0 or a negative throws at DI/construction time.
        public int GetChartDataPointCap() { lock (_lock) return Math.Clamp(_settings.ChartDataPointCap, 500, 10000); }
        public void SetChartDataPointCap(int cap) { SaveOrRestore(store => store.ChartDataPointCap, (store, x) => store.ChartDataPointCap = x, Math.Clamp(cap, 500, 10000)); }

        public bool GetShowRemediationCost() { lock (_lock) return _settings.ShowRemediationCost; }
        public void SetShowRemediationCost(bool enabled) { SaveOrRestore(store => store.ShowRemediationCost, (store, x) => store.ShowRemediationCost = x, enabled); }

        public bool GetHasSeenWelcomeTour() { lock (_lock) return _settings.HasSeenWelcomeTour; }
        public void SetHasSeenWelcomeTour(bool seen) { SaveOrRestore(store => store.HasSeenWelcomeTour, (store, x) => store.HasSeenWelcomeTour = x, seen); }

        public double GetRemediationHourlyRate() { lock (_lock) return _settings.RemediationHourlyRate; }
        public void SetRemediationHourlyRate(double rate) { SaveOrRestore(store => store.RemediationHourlyRate, (store, x) => store.RemediationHourlyRate = x, Math.Clamp(rate, 50.0, 1000.0)); }

        public string GetComplianceTier() { lock (_lock) return _settings.ComplianceTier; }
        public void SetComplianceTier(string tier) { SaveOrRestore(store => store.ComplianceTier, (store, x) => store.ComplianceTier = x, string.IsNullOrWhiteSpace(tier) ? "None" : tier); }

        public string GetConsultancyName() { lock (_lock) return _settings.ConsultancyName; }
        public void SetConsultancyName(string name) { SaveOrRestore(store => store.ConsultancyName, (store, x) => store.ConsultancyName = x, name ?? ""); }

        public string GetEngagementDuration() { lock (_lock) return _settings.EngagementDuration; }
        public void SetEngagementDuration(string duration) { SaveOrRestore(store => store.EngagementDuration, (store, x) => store.EngagementDuration = x, duration ?? ""); }

        public double GetMonthlyOpexPerServerNZD() { lock (_lock) return _settings.MonthlyOpexPerServerNZD; }
        public void SetMonthlyOpexPerServerNZD(double opex) { SaveOrRestore(store => store.MonthlyOpexPerServerNZD, (store, x) => store.MonthlyOpexPerServerNZD = x, Math.Clamp(opex, 0, 10000)); }

        public int GetMaxHeavyConcurrent() { lock (_lock) return Math.Clamp(_settings.MaxHeavyConcurrent, 1, 30); }
        public StoreWriteOutcome SetMaxHeavyConcurrent(int limit) { return SaveOrRestore(store => store.MaxHeavyConcurrent, (store, x) => store.MaxHeavyConcurrent = x, Math.Clamp(limit, 1, 30)); }

        public int GetMaxLightConcurrent() { lock (_lock) return Math.Clamp(_settings.MaxLightConcurrent, 2, 50); }
        public StoreWriteOutcome SetMaxLightConcurrent(int limit) { return SaveOrRestore(store => store.MaxLightConcurrent, (store, x) => store.MaxLightConcurrent = x, Math.Clamp(limit, 2, 50)); }

        public int GetMaxConcurrentPerServer() { lock (_lock) return Math.Clamp(_settings.MaxConcurrentPerServer, 1, 10); }
        public void SetMaxConcurrentPerServer(int limit) { SaveOrRestore(store => store.MaxConcurrentPerServer, (store, x) => store.MaxConcurrentPerServer = x, Math.Clamp(limit, 1, 10)); }

        /// <summary>
        /// Audit concurrency (queries per instance). The getter clamps as well as the setter so a
        /// hand-edited or older user-settings.json cannot push the throttle outside the supported
        /// range.
        /// </summary>
        public int GetAuditMaxConcurrentPerInstance()
        {
            lock (_lock) return Math.Clamp(_settings.AuditMaxConcurrentPerInstance, AuditConcurrencyMin, AuditConcurrencyMax);
        }
        public StoreWriteOutcome SetAuditMaxConcurrentPerInstance(int limit)
        {
            return SaveOrRestore(store => store.AuditMaxConcurrentPerInstance, (store, x) => store.AuditMaxConcurrentPerInstance = x, Math.Clamp(limit, AuditConcurrencyMin, AuditConcurrencyMax));
        }

        public bool GetEnableBurstMode() { lock (_lock) return _settings.EnableBurstMode; }
        public void SetEnableBurstMode(bool enabled) { SaveOrRestore(store => store.EnableBurstMode, (store, x) => store.EnableBurstMode = x, enabled); }

        public double GetBurstConcurrencyMultiplier() { lock (_lock) return Math.Clamp(_settings.BurstConcurrencyMultiplier, 1.0, 5.0); }
        public void SetBurstConcurrencyMultiplier(double mult) { SaveOrRestore(store => store.BurstConcurrencyMultiplier, (store, x) => store.BurstConcurrencyMultiplier = x, Math.Clamp(mult, 1.0, 5.0)); }

        public int GetBurstDurationSec() { lock (_lock) return Math.Clamp(_settings.BurstDurationSec, 10, 300); }
        public void SetBurstDurationSec(int sec) { SaveOrRestore(store => store.BurstDurationSec, (store, x) => store.BurstDurationSec = x, Math.Clamp(sec, 10, 300)); }

        public string? GetUpdateProxyUrl() { lock (_lock) return _settings.UpdateProxyUrl; }
        public StoreWriteOutcome SetUpdateProxyUrl(string? url) { return SaveOrRestore(store => store.UpdateProxyUrl, (store, x) => store.UpdateProxyUrl = x, string.IsNullOrWhiteSpace(url) ? null : url.Trim()); }

        // ── Threshold-Based Highlighting ──
        public bool GetThresholdsEnabled() { lock (_lock) return _settings.ThresholdsEnabled; }
        public StoreWriteOutcome SetThresholdsEnabled(bool enabled) { return SaveOrRestore(store => store.ThresholdsEnabled, (store, x) => store.ThresholdsEnabled = x, enabled); }

        public int GetThresholdCpuMs() { lock (_lock) return _settings.ThresholdCpuMs; }
        public StoreWriteOutcome SetThresholdCpuMs(int ms) { return SaveOrRestore(store => store.ThresholdCpuMs, (store, x) => store.ThresholdCpuMs = x, Math.Max(0, ms)); }

        public int GetThresholdWaitTimeMs() { lock (_lock) return _settings.ThresholdWaitTimeMs; }
        public StoreWriteOutcome SetThresholdWaitTimeMs(int ms) { return SaveOrRestore(store => store.ThresholdWaitTimeMs, (store, x) => store.ThresholdWaitTimeMs = x, Math.Max(0, ms)); }

        public int GetThresholdMemoryMb() { lock (_lock) return _settings.ThresholdMemoryMb; }
        public StoreWriteOutcome SetThresholdMemoryMb(int mb) { return SaveOrRestore(store => store.ThresholdMemoryMb, (store, x) => store.ThresholdMemoryMb = x, Math.Max(0, mb)); }

        public int GetThresholdReadsKb() { lock (_lock) return _settings.ThresholdReadsKb; }
        public StoreWriteOutcome SetThresholdReadsKb(int kb) { return SaveOrRestore(store => store.ThresholdReadsKb, (store, x) => store.ThresholdReadsKb = x, Math.Max(0, kb)); }

        public int GetThresholdWritesKb() { lock (_lock) return _settings.ThresholdWritesKb; }
        public StoreWriteOutcome SetThresholdWritesKb(int kb) { return SaveOrRestore(store => store.ThresholdWritesKb, (store, x) => store.ThresholdWritesKb = x, Math.Max(0, kb)); }

        public int GetThresholdDurationMs() { lock (_lock) return _settings.ThresholdDurationMs; }
        public StoreWriteOutcome SetThresholdDurationMs(int ms) { return SaveOrRestore(store => store.ThresholdDurationMs, (store, x) => store.ThresholdDurationMs = x, Math.Max(0, ms)); }

        // ── Auto-Export Accessors ──
        public UserSettings GetSettings() { lock (_lock) return _settings; }

        public void UpdateAutoExportSettings(
            bool auditCsv, bool auditJson, bool auditPdf,
            bool quickCheckCsv, bool quickCheckPdf,
            bool vaCsv, bool vaPdf)
        {
            SaveOrRestore(
                store => (store.AutoExportAuditCsv, store.AutoExportAuditJson, store.AutoExportAuditPdf,
                          store.AutoExportQuickCheckCsv, store.AutoExportQuickCheckPdf,
                          store.AutoExportVulnerabilityAssessmentCsv, store.AutoExportVulnerabilityAssessmentPdf),
                (store, x) =>
                {
                    store.AutoExportAuditCsv = x.Item1;
                    store.AutoExportAuditJson = x.Item2;
                    store.AutoExportAuditPdf = x.Item3;
                    store.AutoExportQuickCheckCsv = x.Item4;
                    store.AutoExportQuickCheckPdf = x.Item5;
                    store.AutoExportVulnerabilityAssessmentCsv = x.Item6;
                    store.AutoExportVulnerabilityAssessmentPdf = x.Item7;
                },
                (auditCsv, auditJson, auditPdf, quickCheckCsv, quickCheckPdf, vaCsv, vaPdf));
        }

        // ── VA Scheduled PDF ──
        public UserSettings.VaScheduleSnapshot GetVaSchedule()
        {
            lock (_lock) return new UserSettings.VaScheduleSnapshot(_settings);
        }

        public void SaveVaSchedule(bool enabled, string type, string time, int dayOfWeek, int dayOfMonth)
        {
            SaveOrRestore(
                store => (store.VaScheduledPdfEnabled, store.VaScheduledPdfType, store.VaScheduledPdfTime,
                          store.VaScheduledPdfDayOfWeek, store.VaScheduledPdfDayOfMonth),
                (store, x) =>
                {
                    store.VaScheduledPdfEnabled = x.Item1;
                    store.VaScheduledPdfType = x.Item2;
                    store.VaScheduledPdfTime = x.Item3;
                    store.VaScheduledPdfDayOfWeek = x.Item4;
                    store.VaScheduledPdfDayOfMonth = x.Item5;
                },
                (enabled, type, time, dayOfWeek, dayOfMonth));
        }

        public void UpdateVaScheduleLastRun(DateTime utcNow)
        {
            SaveOrRestore(store => store.VaScheduledPdfLastRun, (store, x) => store.VaScheduledPdfLastRun = x, utcNow);
        }

        // ── Roadmap Scheduled PDF ──
        public UserSettings.RoadmapScheduleSnapshot GetRoadmapSchedule()
        {
            lock (_lock) return new UserSettings.RoadmapScheduleSnapshot(_settings);
        }

        public void SaveRoadmapSchedule(bool enabled, string type, string time, int dayOfWeek, int dayOfMonth, bool splitByDomain)
        {
            SaveOrRestore(
                store => (store.RoadmapScheduledPdfEnabled, store.RoadmapScheduledPdfType, store.RoadmapScheduledPdfTime,
                          store.RoadmapScheduledPdfDayOfWeek, store.RoadmapScheduledPdfDayOfMonth, store.RoadmapScheduledPdfSplitByDomain),
                (store, x) =>
                {
                    store.RoadmapScheduledPdfEnabled = x.Item1;
                    store.RoadmapScheduledPdfType = x.Item2;
                    store.RoadmapScheduledPdfTime = x.Item3;
                    store.RoadmapScheduledPdfDayOfWeek = x.Item4;
                    store.RoadmapScheduledPdfDayOfMonth = x.Item5;
                    store.RoadmapScheduledPdfSplitByDomain = x.Item6;
                },
                (enabled, type, time, dayOfWeek, dayOfMonth, splitByDomain));
        }

        public void UpdateRoadmapScheduleLastRun(DateTime utcNow)
        {
            SaveOrRestore(store => store.RoadmapScheduledPdfLastRun, (store, x) => store.RoadmapScheduledPdfLastRun = x, utcNow);
        }
    }
}
