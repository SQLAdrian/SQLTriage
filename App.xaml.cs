/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Windows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Radzen;
using Serilog;
using Serilog.Core;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Scheduling;
using SQLTriage.Data.Services;

#pragma warning disable CA1416 // Windows-only API — project targets net8.0-windows

namespace SQLTriage
{
    public partial class App : Application
    {
        public static IServiceProvider? Services { get; private set; }
        public static WebView2Helper? WebView2Helper { get; private set; }
        public static bool WebView2Available { get; private set; } = true;
        public static string? WebView2ErrorMessage { get; private set; }

        /// <summary>Runtime-switchable Serilog minimum level. Toggle via Settings → Enable Debug Logging.</summary>
        public static readonly LoggingLevelSwitch LogLevelSwitch = new(Serilog.Events.LogEventLevel.Information);

        /// <summary>Cancelled by <see cref="OnExit"/> so the background start block in OnStartupAsync stops between
        /// statements (S-INV-6, lane boot-splash-real-progress; DesktopStartBlockCensusTests).</summary>
        private readonly CancellationTokenSource _startBlockCts = new();
        /// <summary>The background start block, which OnExit waits for (bounded) before it stops the services.</summary>
        private Task? _startBlockTask;

        protected override void OnStartup(StartupEventArgs e)
        {
            // Configure Serilog EARLY so we get logs even if startup fails. Same file, same
            // template and same enrichers as the config-driven logger built in OnStartupAsync,
            // so the bootstrap lines are not a differently-shaped island at the top of the file
            // (they previously carried a time with no date and no Machine property).
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.ControlledBy(LogLevelSwitch)
                .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Application", "SQLTriage")
                .Enrich.WithProperty("User", Environment.UserName)
                .Enrich.WithProperty("Machine", Environment.MachineName)
                .WriteTo.File(
                    path: System.IO.Path.Combine(AppContext.BaseDirectory, "logs", "app-.log"),
                    rollingInterval: RollingInterval.Day,
                    fileSizeLimitBytes: 50L * 1024 * 1024,
                    rollOnFileSizeLimit: true,
                    retainedFileCountLimit: 30,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();

            Log.Information("Application starting...");

            // Keep the process from consuming all CPU if a background loop misbehaves.
            // BelowNormal means the OS scheduler favours all other normal-priority processes.
            System.Diagnostics.Process.GetCurrentProcess().PriorityClass =
                System.Diagnostics.ProcessPriorityClass.BelowNormal;
            Log.Information("[STARTUP] Process priority set to BelowNormal (CPU runaway guard)");

            base.OnStartup(e);
            _ = OnStartupAsync(e);
        }

        /// <summary>
        /// The desktop's start-up dialog for a missing or corrupt config/appsettings.json, shown just before
        /// Environment.Exit(1). INV-RA (lane handled-exception-text-in-results-and-api, build round 2): the full exception
        /// text is shown here ON PURPOSE and only here. It is a WPF MessageBox on the interactive desktop of the process
        /// that failed to start: no Blazor host, page, API, store or export exists yet, so no other caller can read it.
        /// DataExceptionTextCensusTests allow-lists THIS method alone (not OnStartupAsync) with that proof.
        /// </summary>
        private static void ShowConfigurationErrorDialog(string cfgPath, Exception cfgEx)
            => System.Windows.MessageBox.Show(
                $"SQLTriage configuration file is missing or corrupt.\n\nPath: {cfgPath}\n\nPlease reinstall or restore the file.\n\nDetail: {cfgEx.Message}",
                "SQLTriage - Configuration Error",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);

        private async Task OnStartupAsync(StartupEventArgs e)
        {
            // Set up global exception handling
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            // NOTE: Serilog is deliberately NOT rebuilt here. This spot used to install a second
            // logger with the same file path while the bootstrap logger from OnStartup still held
            // that file open, and the config-driven logger below made it a third. Serilog's file
            // sink cannot reopen a path another live sink holds, so it falls back to app-<date>_001,
            // _002 … and one session ended up split across three files. The bootstrap logger already
            // carries the same enrichers and template; the only reconfiguration left is the one
            // below, which needs values that only exist once appsettings.json has loaded.

            // ===== STARTUP PHASE 1: WebView2 Check =====
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var webView2Helper = new WebView2Helper();
            var webView2Status = await webView2Helper.CheckWebView2StatusAsync();
            sw.Stop();
            Log.Information("[STARTUP] WebView2 check completed in {ElapsedMs}ms - Version: {Version}, IsCompatible: {Compatible}",
                sw.ElapsedMilliseconds, webView2Status.Version, webView2Status.IsCompatible);

            WebView2Helper = webView2Helper;

            if (!webView2Status.IsInstalled || !webView2Status.IsCompatible)
            {
                WebView2Available = false;
                WebView2ErrorMessage = webView2Status.ErrorMessage ?? "WebView2 runtime is not available";

                Log.Warning("WebView2 runtime check failed: {ErrorMessage}. Windows Version: {WindowsVersion}. " +
                            "Application will attempt to start but may fail.",
                        WebView2ErrorMessage, WebView2Helper.GetWindowsVersion());

                // Don't block startup - let the MainWindow handle the error display
                // This allows users on servers with WebView2 to still run the app
            }
            else
            {
                Log.Information("WebView2 runtime verified. Version: {Version}", webView2Status.Version);
            }

            // ===== STARTUP PHASE 2: Configuration Loading =====
            sw.Restart();
            IConfiguration configuration;
            try
            {
                configuration = new ConfigurationBuilder()
                    .SetBasePath(AppDomain.CurrentDomain.BaseDirectory)
                    .AddJsonFile("config/appsettings.json", optional: false, reloadOnChange: true)
                    // governance-weights.json removed from IConfiguration (Phase 2).
                    // Weights are now served by GovernanceWeightsProvider (lazy load / safe fallback).
                    // Phase 3 will serve them from the encrypted license bundle via IBundleAccessor.
                    .Build();
            }
            catch (Exception cfgEx) when (cfgEx is FileNotFoundException
                                       || cfgEx is System.Text.Json.JsonException
                                       || cfgEx is InvalidOperationException)
            {
                var cfgPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config", "appsettings.json");
                Log.Fatal(cfgEx, "[STARTUP] Configuration file missing or corrupt: {Path}", cfgPath);
                ShowConfigurationErrorDialog(cfgPath, cfgEx);
                Environment.Exit(1);
                return; // unreachable — satisfies compiler flow analysis
            }
            sw.Stop();
            Log.Information("[STARTUP] Configuration loaded in {ElapsedMs}ms", sw.ElapsedMilliseconds);

            // Reconfigure Serilog with config-driven file-sink bounds (Serilog:FileSink:* keys).
            // Caps log storage to ~1.5 GB (50 MB × 30 files) by default.
            {
                var fileSinkCfg = configuration.GetSection("Serilog:FileSink");
                var fileSizeMb = fileSinkCfg.GetValue<int>("FileSizeLimitMb", 50);
                var retainCount = fileSinkCfg.GetValue<int>("RetainedFileCount", 30);
                // Release the bootstrap logger's handle on app-<date>.log BEFORE building the
                // replacement. Without this the new file sink finds the path still held and
                // silently rolls to app-<date>_001.log, splitting one session across files.
                Log.CloseAndFlush();
                Log.Logger = new LoggerConfiguration()
                    .MinimumLevel.ControlledBy(LogLevelSwitch)
                    .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
                    .Enrich.FromLogContext()
                    .Enrich.WithProperty("Application", "SQLTriage")
                    .Enrich.WithProperty("User", Environment.UserName)
                    .Enrich.WithProperty("Machine", Environment.MachineName)
                    .WriteTo.File(
                        path: System.IO.Path.Combine(AppContext.BaseDirectory, "logs", "app-.log"),
                        rollingInterval: RollingInterval.Day,
                        fileSizeLimitBytes: (long)fileSizeMb * 1024 * 1024,
                        rollOnFileSizeLimit: true,
                        retainedFileCountLimit: retainCount,
                        buffered: false,
                        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                    .CreateLogger();
                Log.Information("[STARTUP] Serilog reconfigured: {SizeMb}MB per file, {Count} files retained (max ~{TotalMb}MB)",
                    fileSizeMb, retainCount, fileSizeMb * retainCount);
            }

            // QuestPDF runs under the Community licence (free for our usage). Must be set once,
            // before any document is generated.
            QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

            // ===== STARTUP PHASE 2.5: store file format (lane bundle-history-stores-honest, D2') =====
            // Adrian's ruling A1 (2026-11-15, "At first start, before writers"): any store file not yet auto_vacuum
            // INCREMENTAL is rewritten once HERE, before the container below exists, so no store service has been
            // constructed and nothing writes during the rewrite. Awaited on a pool thread so the window stays
            // responsive; the start does not go on until it ends. Never throws. Order pinned by
            // StoreFormatStartOrderCensusTests (row S1).
            // Rows S8/S9 (fix round 1, F4): the step first READS this install's host engine lease. When a live service of
            // this install holds it, its writers may be running, so the step rewrites nothing (one pragma read per store)
            // and the service rewrites the stores at its own start. Only this lease READ is early; the defer DECISION
            // (HostRole.Status / Decide) stays where it was, after the container below.
            await Task.Run(() => SqliteCipherHelper.ConvertStoresAtStart(AppDomain.CurrentDomain.BaseDirectory, Log.Logger,
                HostRole.HostOfThisInstallIsLiveAtStart()));

            // ===== STARTUP PHASE 3: Service Registration =====
            sw.Restart();
            var services = new ServiceCollection();

            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging(builder =>
            {
                builder.ClearProviders();
                builder.AddSerilog(dispose: true);
            });
            services.AddWpfBlazorWebView();
            services.AddRadzenComponents();

            // Register WebView2 helper for runtime detection
            services.AddSingleton<WebView2Helper>();

            // Register ServerConnectionManager first - it will be used by SqlServerConnectionFactory
            services.AddSharedServices(configuration); /* BM: shared services registered via AddSharedServices — see Data/ServiceCollectionExtensions.cs */
            // PerformanceInspectorService + PanelMetricsService moved INTO AddSharedServices so the
            // headless host gets them too (was a WPF-only registration → headless 500 on every page).

            // DevBridge — only registered when --devbridge is on the command line.
            // See Data/Services/DevBridgeService.cs and DEVBRIDGE.md for the
            // security posture and usage. Off by default; never auto-on in release.
            // !SQLT_NO_DEVTOOLS: DevBridge sources (and the BlazorHybridBridge sibling
            // ProjectReference) are compiled out of community builds entirely.
#if DEBUG && !SQLT_NO_DEVTOOLS
            var devBridgeArg = e.Args?.FirstOrDefault(a => a.StartsWith("--devbridge", StringComparison.OrdinalIgnoreCase));
            if (devBridgeArg != null)
            {
                services.AddSingleton<Data.Services.DevBridgeService>();
                Data.BuildMode.MarkDevBridgeActive();  // drives the title suffix + window accent
            }
#endif

            Services = services.BuildServiceProvider();
            sw.Stop();
            Log.Information("[STARTUP] DI container built in {ElapsedMs}ms", sw.ElapsedMilliseconds);

            // ===== STARTUP PHASE 3.5: License initialisation =====
            // Must run after DI builds and BEFORE any service that depends on IBundleAccessor.
            // Failure is non-fatal — accessor resets to unlocked=false and the app boots in
            // a degraded state ("Bundle missing — reinstall" shown in Audit Assessment).
            sw.Restart();
            try
            {
                var licence = Services.GetRequiredService<Data.Services.Licensing.LicenseService>();
                licence.Initialize();
                // INV-L7: the hourly lease recheck, started by the two long-running hosts only (census:
                // LeaseRecheckTimerTests.Only_the_long_running_hosts_start_the_recheck).
                licence.StartLeaseRecheck();
            }
            catch (Exception licEx)
            {
                Log.Error(licEx, "[STARTUP] LicenseService.Initialize threw unexpectedly — app will boot in unlicensed state.");
            }
            sw.Stop();
            Log.Information("[STARTUP] LicenseService.Initialize completed in {ElapsedMs}ms", sw.ElapsedMilliseconds);

            // ===== STARTUP PHASE 3.6: Feature gate registration — NOT HERE ANY MORE =====
            //
            // This phase used to call FeatureRegistrar.RegisterAll(Services) from this file, and this
            // file only. WindowsServiceHost — the headless host behind BOTH --server and --service,
            // i.e. the installed live service — never called it, so on that host every hard gate was
            // absent, IFeatureGate.IsLicensed answered false for every feature, and the nav rendered
            // four sections with zero dashboard links while dashboard-config.json held 27 dashboards
            // and each /dashboard/{id} route still rendered by URL. Same licence, different host,
            // different application (GATE-02, 2026-08-07).
            //
            // Registration now travels with the DI registration of IFeatureGate in AddSharedServices
            // and runs on the gate's first read, so it happens on every host that can RESOLVE the
            // gate. Ordering is preserved: the earliest read is a render, which is after
            // LicenseService.Initialize above on every lane.
            //
            // ⚠ The comment that stood here claimed a fault would "fall back to ungated nav". It never
            // did, and the opposite is true by design: an unregistered feature reads NOT licensed and
            // its surface stays HIDDEN. That is the fail-closed posture the licensing model requires
            // (a missing registration must not open a paid surface), so the sentence was corrected
            // rather than the behaviour — see FeatureGate.IsLicensed and .EnsureRegistered, which
            // logs the fault and leaves the gate empty.

            // Apply saved proxy to AutoUpdateService (before background check starts)
            var savedProxy = Services.GetService<UserSettingsService>()?.GetUpdateProxyUrl();
            if (!string.IsNullOrWhiteSpace(savedProxy))
                Services.GetService<AutoUpdateService>()?.SetManualProxyUrl(savedProxy);

            // Start DevBridge if requested via --devbridge[=PORT]. The service was
            // only registered above when the flag was present, so a missing service
            // here means the flag was absent and the bridge is intentionally off.
#if DEBUG && !SQLT_NO_DEVTOOLS
            if (devBridgeArg != null)
            {
                int port = 5179;
                var eq = devBridgeArg.IndexOf('=');
                if (eq > 0 && int.TryParse(devBridgeArg.AsSpan(eq + 1), out var p) && p > 0 && p < 65536)
                    port = p;

                var devBridge = Services.GetService<Data.Services.DevBridgeService>();
                devBridge?.SetServiceProvider(Services);
                devBridge?.Start(port);
            }
#endif

            // Debug-logging toggle, server-name anonymisation, audit-diag housekeeping and the
            // build identity line. Shared with the headless host (WindowsServiceHost.RunServer)
            // so both lanes honour the same Settings toggles — this used to be WPF-only.
            Data.Services.WindowsServiceHost.InitializeHostDiagnostics(
                Services, configuration, LogLevelSwitch, "desktop");

            // Validate configuration
            var configValidator = Services.GetService<ConfigurationValidator>();
            var (isValid, errors) = configValidator?.Validate() ?? (true, new List<string>());
            if (!isValid)
            {
                Log.Warning("Configuration validation failed: {Errors}", string.Join(", ", errors));
            }

            // Apply persisted perf inspector toggle so it's active before any dashboard loads. It stays on the UI
            // dashboard injects the inspector and its switch defaults off.
            var perfInspector = Services.GetService<PerformanceInspectorService>();
            perfInspector?.SetEnabled(Services.GetService<UserSettingsService>()?.GetEnablePerfInspector() ?? true);

            // ===== STARTUP PHASE 4: background services, OFF the UI thread =====
            // This block used to run right here on the UI thread, so WPF could not create MainWindow until every
            // service below had started (one saved log: 33.85 s with nothing on screen). It now runs as ONE lambda
            // handed to Task.Run and awaited: this method yields, the window and the start screen appear, and the
            // services start meanwhile. Same calls, same order. A throw is logged at once, rethrown, and still skips
            // the rest of the block and the session pre-warm after it, as before; the app does not crash. OnExit
            // cancels the block (startToken is checked between statements) and waits for it before it stops the
            // services. Keep it a LAMBDA inside this method, never a named method: the U3 censuses
            // (CommunityBackgroundQueryCensusTests, NotifyPolicyCensusTests) fold lambdas to OnStartupAsync, and
            // DesktopStartBlockCensusTests reads this lambda from the IL (S-INV-1, S-INV-2, S-INV-6).
            var startToken = _startBlockCts.Token;
            var startBlock = Task.Run(() =>
            {
                var blockSw = System.Diagnostics.Stopwatch.StartNew();
                var stepSw = System.Diagnostics.Stopwatch.StartNew();
                long Lap() { var ms = stepSw.ElapsedMilliseconds; stepSw.Restart(); return ms; }
                try
                {
                    // Start log cleanup (runs now + every 24 hours)
                    startToken.ThrowIfCancellationRequested();
                    Log.Information("[STARTUP] Starting background services (off the UI thread)...");
                    Services.GetService<LogCleanupService>()?.Start();
                    Log.Information("[STARTUP] LogCleanupService started in {ElapsedMs}ms", Lap());

                    // Start memory monitoring + wire to cache hot-tier compaction.
                    // When working set exceeds 80% of available memory, compact 25% of the cache.
                    startToken.ThrowIfCancellationRequested();
                    var memMon = Services.GetService<MemoryMonitorService>();
                    var hotTier = Services.GetService<Data.Caching.ICacheHotTier>();
                    if (memMon != null && hotTier != null)
                    {
                        memMon.MemoryPressureChanged += (_, args) =>
                        {
                            if (args.IsUnderPressure)
                            {
                                // Shed 25% of the in-memory hot-tier cache and let the GC reclaim the dropped
                                // refs on its own schedule. We deliberately do NOT force a GC / LOH compaction:
                                // forced collects freeze the UI and prematurely promote to Gen2 (see the note in
                                // FullAuditStateService), and the dominant footprint here is WebView2 (Chromium
                                // child processes), which the managed GC cannot reclaim regardless.
                                hotTier.Compact(0.25);
                            }
                        };
                    }
                    Log.Information("[STARTUP] MemoryMonitorService started (compact-on-pressure wired) in {ElapsedMs}ms", Lap());

                    // Start cache eviction timer (runs every 5 minutes)
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<CacheEvictionService>()?.Start();
                    Log.Information("[STARTUP] CacheEvictionService started in {ElapsedMs}ms", Lap());

                    // Start liveQueries maintenance timer (VACUUM + optimize, default every 4 hours)
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<liveQueriesMaintenanceService>()?.Start();
                    Log.Information("[STARTUP] liveQueriesMaintenanceService started in {ElapsedMs}ms", Lap());

                    // Retained metric history — the UI-independent writer + pruner. Host parity with
                    // WindowsServiceHost.cs; see MetricHistoryCollectorService for why both hosts start it.
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<Data.Services.MetricHistoryCollectorService>()?.Start();
                    Log.Information("[STARTUP] MetricHistoryCollectorService started in {ElapsedMs}ms", Lap());

                    // Start alert baseline service (aggressive seeding for first 5 min, then hourly recompute)
                    startToken.ThrowIfCancellationRequested();
                    Log.Information("[STARTUP] AlertBaselineService starting async...");
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var baseline = Services.GetService<Data.Services.AlertBaselineService>();
                            if (baseline != null) await baseline.StartAsync();
                            Log.Information("[STARTUP] AlertBaselineService completed");
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "[STARTUP] AlertBaselineService failed");
                        }
                    });
                    Lap();

                    // Start unified query orchestrator
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<IQueryOrchestrator>()?.Start();
                    Log.Information("[STARTUP] QueryOrchestrator started in {ElapsedMs}ms", Lap());
                    // Start alert evaluation engine
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<Data.Services.AlertEvaluationService>()?.Start();
                    Log.Information("[STARTUP] AlertEvaluationService started in {ElapsedMs}ms", Lap());

                    // Start blocking/deadlock forensics collector (captures across enabled instances)
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<Data.Services.BlockingForensicsService>()?.Start();
                    Log.Information("[STARTUP] BlockingForensicsService started in {ElapsedMs}ms", Lap());

                    // Start live per-server health metrics collector (#57 — CPU/memory/blocked/deadlocks/
                    // top-wait for the DBA dashboard's Per-Server Health cards)
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<Data.Services.HealthMetricsCollectorService>()?.Start();
                    Log.Information("[STARTUP] HealthMetricsCollectorService started in {ElapsedMs}ms", Lap());

                    // CPU history (lane resource-history-capture): SQL Server's own per-minute CPU records, read hourly
                    // into governance-history.db. Gated like the collector above (DesktopStartBlockCensusTests.BaseBlock).
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<Data.Services.ResourceHistoryCollectorService>()?.Start();
                    Log.Information("[STARTUP] ResourceHistoryCollectorService started in {ElapsedMs}ms", Lap());

                    // Own impact (lane service-heavy-collectors-cadence-and-history-size, Part G): a floor of SQLTriage's own
                    // share of each server's CPU, hourly into governance-history.db. Gated like the collector above
                    // (DesktopStartBlockCensusTests.BaseBlock).
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<Data.Services.OwnImpactCollectorService>()?.Start();
                    Log.Information("[STARTUP] OwnImpactCollectorService started in {ElapsedMs}ms", Lap());

                    // Start scheduled task engine
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<Data.Services.ScheduledTaskEngine>()?.Start();
                    Log.Information("[STARTUP] ScheduledTaskEngine started in {ElapsedMs}ms", Lap());

                    // Start connection health monitor (30s ping per enabled server)
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<Data.Services.ConnectionHealthService>()?.Start();
                    Log.Information("[STARTUP] ConnectionHealthService started in {ElapsedMs}ms", Lap());

                    // Start wait-stats background snapshot loop (30s cadence per server)
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<Data.Services.WaitStatsService>()?.StartBackgroundLoop();
                    Log.Information("[STARTUP] WaitStatsService background loop started in {ElapsedMs}ms", Lap());

                    // Eagerly resolve HistoricalPerformanceService so its hourly rollup timer
                    // starts at boot (not only when Performance Trends is first opened), and
                    // kick an immediate rollup so the hourly/daily tables populate from any
                    // already-collected raw snapshots — otherwise Performance Trends shows
                    // "no data" until an hour after the page is first viewed. The pass catches up
                    // from the data's own watermark, one UTC day per transaction (INV-2, 2026-10-09);
                    // there is no "everything" flag any more.
                    startToken.ThrowIfCancellationRequested();
                    var histPerf = Services.GetService<Data.Services.HistoricalPerformanceService>();
                    if (histPerf != null)
                    {
                        _ = Task.Run(async () =>
                        {
                            try { await histPerf.RunRollupAsync(System.Threading.CancellationToken.None); }
                            catch (Exception ex) { Log.Warning(ex, "[STARTUP] initial wait-stats rollup failed"); }
                        });
                        Log.Information("[STARTUP] HistoricalPerformanceService rollup started (initial pass kicked) in {ElapsedMs}ms", Lap());
                    }

                    // Start CodeHotspots snapshot loop (5min cadence per enabled server) for /code-hotspots Delta view
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<Data.Services.CodeHotspotsCacheService>()?.Start();
                    Log.Information("[STARTUP] CodeHotspotsCacheService snapshot loop started in {ElapsedMs}ms", Lap());

                    // F6: start the accepted-findings expiry-prune loop (hourly) so expired acceptances re-surface.
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<Data.Services.AcceptedFindingsService>()?.Start();
                    Log.Information("[STARTUP] AcceptedFindingsService prune loop started in {ElapsedMs}ms", Lap());

                    // #88: change-item follow-up. When a scan completes, flag any HandedToVendor item
                    // whose check still fails past its due date as StillFailing. Wired to the neutral
                    // scan-completion seam (ScheduledTaskEngine.AssessmentRunCompleted); evaluation runs
                    // off-thread and is fully isolated so it can neither block nor fault the run.
                    // The token check sits OUTSIDE this try: its catch would swallow the cancellation.
                    startToken.ThrowIfCancellationRequested();
                    try
                    {
                        var changeEngine   = Services.GetService<Data.Services.ScheduledTaskEngine>();
                        var changeItems    = Services.GetService<Data.Services.ChangeItemService>();
                        var changeExecutor = Services.GetService<Data.CheckExecutionService>();
                        if (changeEngine != null && changeItems != null && changeExecutor != null)
                        {
                            changeEngine.AssessmentRunCompleted += (_, e) =>
                            {
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        var results = changeExecutor.GetResults(e.ServerName, int.MaxValue);
                                        await changeItems.EvaluateFollowUpsAsync(e.ServerName, results);
                                    }
                                    catch (Exception ex)
                                    {
                                        Log.Warning(ex, "[STARTUP] change-item follow-up evaluation failed for {Server}", e.ServerName);
                                    }
                                });
                            };
                            Log.Information("[STARTUP] Change-item follow-up wired to scan-completion seam in {ElapsedMs}ms", Lap());
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "[STARTUP] Change-item follow-up wiring failed");
                    }

                    // Eagerly resolve the consolidation telemetry collector so its timer (daily by
                    // default, Consolidation:CadenceMinutes) starts at boot. Opt-in + Premium-gated: it stays dormant until an operator
                    // Starts it and the licensed model is present.
                    startToken.ThrowIfCancellationRequested();
                    Services.GetService<Data.Services.Capacity.ConsolidationCollector>()?.EnsureStarted();
                    Log.Information("[STARTUP] ConsolidationCollector resolved (opt-in, Premium-gated) in {ElapsedMs}ms", Lap());
                    Services.GetService<Data.Services.MissingIndexSnapshotCollector>()?.EnsureStarted();
                    Log.Information("[STARTUP] MissingIndexSnapshotCollector resolved (reads only with the Remediation licence) in {ElapsedMs}ms", Lap());

                    // Log application start for audit trail
                    startToken.ThrowIfCancellationRequested();
                    var auditLog = Services.GetService<AuditLogService>();
                    auditLog?.LogApplicationStart();
                    Log.Information("[STARTUP] AuditLogService application start recorded in {ElapsedMs}ms", Lap());

                    // L4: CM-3 — config baseline drift check (informational; never blocks startup)
                    startToken.ThrowIfCancellationRequested();
                    _ = Task.Run(() =>
                    {
                        try { Services.GetService<Data.Services.ConfigBaselineService>()?.RunStartupCheck(); }
                        catch (Exception ex) { Log.Error(ex, "[STARTUP] fire-and-forget task failed: {Context}", "ConfigBaselineService.RunStartupCheck"); }
                    });

                    // App logo, invariant I6 (lane alt-logo-swap): shortcuts converge to the setting. A Setup
                    // re-run lays its [Icons] down again and a shortcut pinned after the choice starts at the
                    // exe's icon, so re-apply the chosen mark once, off the UI thread. The in-app updater does
                    // not run Setup and leaves shortcuts alone. For a user who never chose a mark this writes
                    // nothing: an empty or exe icon already counts as standard (ShortcutIconRewriter).
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            var report = Services.GetService<Data.Services.ShortcutIconService>()?.ApplyCurrent();
                            if (report != null) Log.Information("[STARTUP] App logo shortcuts: {Summary}", report.Summary());
                        }
                        catch (Exception ex) { Log.Error(ex, "[STARTUP] fire-and-forget task failed: {Context}", "ShortcutIconService.ApplyCurrent"); }
                    });

                    // L2: A1.2 — resolve UptimeTrackerService singleton so it writes session_start immediately
                    startToken.ThrowIfCancellationRequested();
                    _ = Services.GetService<Data.Services.UptimeTrackerService>();
                    Log.Information("[STARTUP] UptimeTrackerService resolved in {ElapsedMs}ms", Lap());

                    Log.Information("Application started successfully");
                    Log.Information("[STARTUP] Start block finished in {ElapsedMs}ms: all background services started (off the UI thread)",
                        blockSw.ElapsedMilliseconds);
                }
                // K5 (CancelledReadLoggedAsFailureCensusTests): with the exit token cancelled, whatever the block threw is
                // the stop, never a failed start. A real failure that coincided with the stop is named at Debug.
                catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, startToken))
                {
                    CancellationClassifier.LogCoincident(null, cancelEx);
                    Log.Information("[STARTUP] App is exiting: start block stopped after {ElapsedMs}ms; the services after this point did not start",
                        blockSw.ElapsedMilliseconds);
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "[STARTUP] start block failed; the services after this point did not start");
                    throw;
                }
            }, startToken);
            _startBlockTask = startBlock;
            await startBlock;

            // Pre-warm Live Monitor session data so the page loads instantly
            // Fires on startup (if connections exist) and whenever connections change
            var sessionSvc = Services.GetService<SessionDataService>();
            var connManager = Services.GetService<ServerConnectionManager>();
            if (sessionSvc != null && connManager != null)
            {
                void TriggerPrefetch()
                {
                    // INV-N1 (lane service-first-U3): no background session prefetch until "Watch my servers" is on.
                    // A page read (SessionDataService.GetLiveSessionsAsync) stays ungated. Guards:
                    // CommunityBackgroundQueryCensusTests and NotifyPolicyCensusTests (item 7).
                    if (!AlertEngineGate.MayRun(sessionSvc, BuildModules.Community, Services.GetService<Data.Services.AlertDefinitionService>())) return;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(2000); // brief delay — let connection pool warm up first
                            await sessionSvc.PrefetchAsync();
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "[STARTUP] fire-and-forget task failed: {Context}", "SessionDataService.PrefetchAsync");
                        }
                    });
                }

                connManager.OnConnectionChanged += TriggerPrefetch;

                // Prefetch now if we already have connections
                if (connManager.GetConnections().Any())
                    TriggerPrefetch();
            }

            // 2026-09-05: the startup pass that provisioned a local table per dashboard panel was
            // deleted with the service behind it (liveQueriesTableService, Data/SQLiteTableService.cs).
            // It was a WRITE surface into an encrypted local store whose table and column identifiers
            // came from the audited SQL Server, and the product is a read-only assessment with write
            // surfaces opt-in. Nothing read the tables it built. Do not reintroduce a startup pass
            // that builds local DDL out of a monitored server's result-set metadata.
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // S-INV-6 (lane boot-splash-real-progress): the window can now close while the background start block
            // in OnStartupAsync is still starting services. Cancel it (it checks between statements) and wait for it,
            // bounded, before anything below stops a service: a service started after its Stop keeps its timer, which
            // can keep the process alive (see StopBackgroundServices). Guard:
            // DesktopStartBlockCensusTests.OnExitSettlesTheStartBlockBeforeStoppingServices.
            Log.Information("[STARTUP] Exit requested: cancelling the start block if it is still running");
            _startBlockCts.Cancel();
            var startBlock = _startBlockTask;
            if (startBlock != null && !startBlock.IsCompleted)
            {
                try
                {
                    if (!startBlock.Wait(TimeSpan.FromSeconds(5)))
                        Log.Warning("[STARTUP] Start block still running 5 s after exit was requested; stopping services anyway");
                }
                catch (AggregateException) { /* cancelled or failed: the block logged it */ }
            }

            // Apply staged update if one was downloaded
            try
            {
                var updateService = Services?.GetService<AutoUpdateService>();
                if (updateService?.HasStagedUpdate == true)
                {
                    Log.Information("Applying staged update on exit...");
                    updateService.ApplyUpdateOnExit();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to apply update on exit");
            }

            // â”€â”€ Flush SQLite WAL to prevent corruption on abrupt shutdown â”€â”€
            try
            {
                var cacheStore = Services?.GetService<Data.Caching.liveQueriesCacheStore>();
                if (cacheStore != null)
                {
                    using var conn = cacheStore.CreateExternalConnection();
                    conn.Open();
                    using var wal = conn.CreateCommand();
                    wal.CommandText = "PRAGMA wal_checkpoint(FULL);";
                    wal.ExecuteNonQuery();
                    Log.Debug("SQLite WAL checkpoint completed on exit");
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "SQLite WAL checkpoint failed on exit");
            }

            // â”€â”€ Explicitly stop all background services before DI dispose â”€â”€
            // This prevents deadlocks from IAsyncDisposable services waiting
            // on active timer callbacks or Kestrel connections.
            StopBackgroundServices();

            // Dispose the DI container with a timeout to prevent hanging.
            // We run the async dispose on a thread-pool task and wait on the Task
            // directly — no GetAwaiter().GetResult() on the continuation, which
            // avoids the UI-thread deadlock risk if a disposable's continuation
            // captures SynchronizationContext.
            try
            {
                var disposeTask = Task.Run(async () =>
                {
                    if (Services is IAsyncDisposable asyncDisposable)
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    else if (Services is IDisposable disposable)
                        disposable.Dispose();
                });

                if (!disposeTask.Wait(TimeSpan.FromSeconds(5)))
                    Log.Warning("Service provider dispose timed out after 5 seconds");
            }
            catch (Exception disposeEx)
            {
                Log.Warning(disposeEx, "Error disposing service provider");
            }

            Log.Information("Application exiting...");
            Log.CloseAndFlush();
            base.OnExit(e);
        }

        /// <summary>
        /// Explicitly stops all timer-based and background services so they release
        /// their threads before the DI container is disposed. Without this, services
        /// with active timer callbacks can keep the process alive indefinitely.
        /// </summary>
        private static void StopBackgroundServices()
        {
            try
            {
                // Stop server mode (Kestrel) — may already be stopped by MainWindow
                var serverMode = Services?.GetService<Data.Services.ServerModeService>();
                if (serverMode?.IsRunning == true)
                {
                    try
                    {
                        // K6 (W1-10): a stop that timed out leaves a trace.
                        if (!Task.Run(() => serverMode.StopAsync()).Wait(TimeSpan.FromSeconds(5)))
                            Log.Warning("Server mode did not stop within 5 seconds on exit");
                    }
                    catch (Exception stopEx)
                    {
                        Log.Warning(stopEx, "Error stopping server mode on exit");
                    }
                }

                // Stop timer-based services
                Services?.GetService<Data.Services.AlertEvaluationService>()?.Stop();
                Services?.GetService<Data.Services.BlockingForensicsService>()?.Stop();
                Services?.GetService<Data.Services.HealthMetricsCollectorService>()?.Stop();
                Services?.GetService<Data.Services.ResourceHistoryCollectorService>()?.Stop();
                Services?.GetService<Data.Services.OwnImpactCollectorService>()?.Stop();
                Services?.GetService<Data.Services.ScheduledTaskEngine>()?.Stop();
                Services?.GetService<CacheEvictionService>()?.Stop();
                Services?.GetService<liveQueriesMaintenanceService>()?.Stop();
                Services?.GetService<Data.Services.MetricHistoryCollectorService>()?.Stop();
                Services?.GetService<MemoryMonitorService>()?.Dispose();
                Services?.GetService<LogCleanupService>()?.Dispose();
                Services?.GetService<AutoRefreshService>()?.Dispose();
#if DEBUG && !SQLT_NO_DEVTOOLS
                Services?.GetService<Data.Services.DevBridgeService>()?.Stop();
#endif
                // R-L2: explicitly stop connection health + wait stats (cancel their CTS)
                Services?.GetService<Data.Services.ConnectionHealthService>()?.Dispose();
                Services?.GetService<Data.Services.CodeHotspotsCacheService>()?.Stop();
                Services?.GetService<Data.Services.AcceptedFindingsService>()?.Stop();
                Services?.GetService<Data.Services.WaitStatsService>()?.Dispose();

                Log.Information("Background services stopped");
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Error stopping background services");
            }
        }

        private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            var ex = e.ExceptionObject as Exception;
            Log.Fatal(ex, "Unhandled exception occurred. IsTerminating: {IsTerminating}", e.IsTerminating);
        }

        private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            Log.Error(e.Exception, "Unhandled dispatcher exception occurred");

            // If WebView2 is missing, the BlazorWebView throws asynchronously through the
            // dispatcher as TargetInvocationException → WebView2RuntimeNotFoundException.
            // Catch it here and trigger server mode fallback on the main window.
            if (IsWebView2Exception(e.Exception))
            {
                Log.Warning("WebView2 runtime exception caught — triggering server mode fallback");
                var mainWindow = MainWindow as MainWindow;
                mainWindow?.FallbackToServerMode();
            }

            e.Handled = true; // Prevent application crash
        }

        private static bool IsWebView2Exception(Exception? ex)
        {
            while (ex != null)
            {
                if (ex.GetType().Name.Contains("WebView2Runtime", StringComparison.OrdinalIgnoreCase))
                    return true;
                ex = ex.InnerException;
            }
            return false;
        }

        private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            Log.Error(e.Exception, "Unobserved task exception occurred");
            e.SetObserved(); // Prevent application crash
        }
    }
}



