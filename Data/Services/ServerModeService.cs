/* In the name of God, the Merciful, the Compassionate */

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.MicrosoftAccount;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Radzen;
using Serilog;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Scheduling;

namespace SQLTriage.Data.Services
{
    // BM:ServerModeService.Class — manages a Blazor Server (Kestrel) host for browser access
    /// <summary>
    /// Manages a Blazor Server (Kestrel) host that serves the same UI via browser.
    /// Toggle on/off at runtime — shares all singleton services with the WPF host.
    /// </summary>
    public class ServerModeService : IAsyncDisposable
    {
        private readonly ILogger<ServerModeService> _logger;
        private readonly System.Threading.SemaphoreSlim _lifecycleLock = new(1, 1);
        private WebApplication? _webApp;

        public bool IsRunning => _webApp != null;

        /// <summary>
        /// The address to open ON THIS MACHINE, and the one the toggle's "Open in browser" uses.
        ///
        /// <para><b>It is loopback, and that is a correctness property rather than a preference.</b>
        /// This used to be <c>http://{Dns.GetHostName()}:{Port}</c>. A hostname resolves to the
        /// box's LAN address, so the browser arrived on a NON-loopback socket, and
        /// <see cref="InteractiveAppAdmission"/> refuses an unauthenticated non-loopback caller the
        /// interactive application outright — 302 to <c>/auth/login?error=signin_required</c>.
        /// On an install with no RBAC users and no sign-in method configured, which is what every
        /// fresh install is, that login page has nothing to offer: the operator cannot sign in, so
        /// they cannot reach Settings, so they cannot create the first admin. The app was handing
        /// its own owner the one address at which it locks them out. MEASURED 2026-08-25 against
        /// <c>--server</c> on this box: <c>GET http://MSI:5150/</c> answered
        /// <c>302 /auth/login?error=signin_required</c> with <c>X-SQLTriage-Admission:
        /// sign-in-required</c>, while <c>GET http://localhost:5150/settings</c> answered 200.</para>
        ///
        /// <para>The boundary is not being weakened to fix this — nothing about who is admitted
        /// changes. The app simply stops advertising an address it will not serve. The LAN address
        /// is still published, as <see cref="LanUrl"/>, labelled for what it is.</para>
        /// </summary>
        public string? Url { get; private set; }

        /// <summary>HTTPS form of <see cref="Url"/>, or null when no HTTPS listener is bound.</summary>
        public string? HttpsUrl { get; private set; }

        /// <summary>
        /// The address for someone on ANOTHER machine. Reachable, but not anonymously: the
        /// admission boundary sends an unauthenticated caller from here to
        /// <c>/auth/login</c> and nowhere else, so a sign-in method has to be configured first.
        /// Kept separate from <see cref="Url"/> so the two can be labelled differently rather than
        /// one string having to mean both.
        /// </summary>
        public string? LanUrl { get; private set; }

        /// <summary>HTTPS form of <see cref="LanUrl"/>, or null when no HTTPS listener is bound.</summary>
        public string? LanHttpsUrl { get; private set; }

        public int Port { get; set; } = 5150;
        public int HttpsPort { get; set; } = 5151;
        public bool EnableHttps { get; set; } = true;
        public event Action? OnStateChanged;
        private X509Certificate2? _selfSignedCert;

        public ServerModeService(ILogger<ServerModeService> logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// The address published for use ON THIS MACHINE. Split out from <see cref="StartAsync"/>
        /// for the same reason <c>WindowsServiceHost.StartedLineTemplate</c> is: a rule that can
        /// only be checked by starting a Kestrel host is a rule nobody checks, and this one is a
        /// security-relevant rule — <c>LocalBrowserAdminAccessTests</c> drives the host component
        /// of what this returns against the real admission boundary over a real socket.
        ///
        /// <para>Internal for test visibility (InternalsVisibleTo SQLTriage.Tests).</para>
        /// </summary>
        internal static string ComposeLocalUrl(string scheme, int port) => $"{scheme}://localhost:{port}";

        /// <summary>
        /// <see cref="HttpsUrl"/> and <see cref="LanHttpsUrl"/>, from the MEASURED state (U8 4b, SC-11): both null
        /// unless HTTPS is Live, so no screen offers an HTTPS address that did not complete a handshake. Twin of
        /// the visible half in <c>ServerModeToggle.razor</c>. Guard: <c>HttpsListenerStateTests</c>.
        /// </summary>
        internal static (string? Local, string? Lan) ComposeHttpsUrls(WebListenerInfo info, string hostName)
            => info.IsHttpsLive && info.HttpsPort is int port
                ? (ComposeLocalUrl("https", port), ComposeLanUrl("https", hostName, port))
                : (null, null);

        /// <summary>
        /// The address published for use from ANOTHER machine. Reachable, and refused to an
        /// unauthenticated caller by <see cref="InteractiveAppAdmission"/> — which is correct and
        /// is why it is a separate property from <see cref="ComposeLocalUrl"/> rather than the
        /// single "the URL" this service used to publish.
        /// </summary>
        internal static string ComposeLanUrl(string scheme, string hostName, int port) =>
            $"{scheme}://{hostName}:{port}";

        public async Task StartAsync()
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                if (_webApp != null) return;

                // Find an available port
                Port = FindAvailablePort(Port);

                // Resolve the wwwroot to serve. Shared with the headless host so dev / published /
                // copied-output all behave the same (prefers a folder that actually exists on disk).
                var webRoot = WindowsServiceHost.ResolveWebRoot();

                _logger.LogInformation("Server mode config: WebRoot={WebRoot}, Exists={Exists}, Port={Port}",
                    webRoot, Directory.Exists(webRoot), Port);

                // RBAC config is needed BEFORE ConfigureKestrel: Windows auth forces the HTTPS
                // listener to HTTP/1.1, and that is a listener option, not a middleware option.
                var rbacConfig = App.Services?.GetService<RbacService>()?.Config ?? RbacService.PeekConfig();

                var builder = WebApplication.CreateBuilder();
                builder.Environment.WebRootPath = webRoot;
                builder.Environment.ContentRootPath = AppContext.BaseDirectory;

                // Serve NuGet package static assets (_content/Radzen.Blazor/*, etc.)
                builder.WebHost.UseStaticWebAssets();

                // The ports this host really binds (INV-8f). HttpsPort is set only where HTTPS binds.
                // INV-8n (U8 4b): with HTTPS off the state is Absent before Build(); otherwise Unknown until the
                // probe after StartAsync below measures it.
                // RequireHttpsFromOtherMachines (Adrian 2026-10-14, default OFF): read ONCE here, from the desktop's own
                // configuration (config\appsettings.json, the file the service host reads it from too).
                var listenerInfo = new WebListenerInfo
                {
                    HttpPort = Port,
                    HttpsState = EnableHttps ? HttpsListenerState.Unknown : HttpsListenerState.Absent,
                    RequireHttpsFromOtherMachines = LanTransportPolicy.ReadRequireHttpsFromOtherMachines(
                        App.Services?.GetService<Microsoft.Extensions.Configuration.IConfiguration>()
                        ?? new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()),
                };
                _logger.LogInformation("[HTTPS] Require HTTPS from other machines: {Setting}.",
                    listenerInfo.RequireHttpsFromOtherMachines ? "On" : "Off");
                builder.Services.AddSingleton(listenerInfo);

                // Configure Kestrel directly — UseUrls can get overridden by env vars
                builder.WebHost.ConfigureKestrel(kestrel =>
                {
                    kestrel.ListenAnyIP(Port);
                    _logger.LogInformation("Kestrel configured to listen on HTTP port {Port}", Port);

                    // HTTPS, but only once a real handshake has proven the certificate can serve
                    // it. The old shape generated a certificate, bound the listener and logged
                    // "Kestrel configured to listen on HTTPS port {Port} with ephemeral self-signed
                    // certificate" on the strength of the certificate having been CONSTRUCTED. Its
                    // flags were MachineKeySet | EphemeralKeySet, which SChannel cannot build
                    // server credentials from, so the endpoint never completed a handshake and the
                    // line asserted otherwise — on this host and, identically, on the installed
                    // service. See SelfSignedTlsCertificate for the measurement and the flags.
                    if (EnableHttps)
                    {
                        // Saved across restarts (U8 4b, B2): its own file name, so one folder can run both hosts (SC-06).
                        _selfSignedCert = HttpsCertificateStore.LoadOrCreateVerified(
                            "SQLTriage", HttpsCertificateStore.PathFor(HttpsCertificateStore.ServerModeFileName), out var certDetail);
                        if (_selfSignedCert == null)
                        {
                            // No listener bound, and HttpsUrl below stays null, so the Settings
                            // page does not offer an address that cannot be reached either.
                            _logger.LogWarning(
                                "[HTTPS] The generated certificate could not complete a TLS handshake ({Detail}). "
                                + "No HTTPS listener is bound — server mode is HTTP only, on port {Port}.",
                                certDetail, Port);
                            listenerInfo.HttpsState = HttpsListenerState.Absent;
                        }
                        else
                        {
                            HttpsPort = FindAvailablePort(HttpsPort);
                            kestrel.ListenAnyIP(HttpsPort, listenOptions =>
                            {
                                listenOptions.UseHttps(_selfSignedCert);
                                SqlTriageAuth.ApplyNegotiateProtocolConstraint(listenOptions, rbacConfig, loopbackAdminProof: true);
                            });
                            listenerInfo.HttpsPort = HttpsPort;
                            _logger.LogInformation(
                                "[HTTPS] Self-signed certificate verified ({Detail}); binding an HTTPS listener on port {HttpsPort}.",
                                certDetail, HttpsPort);
                        }
                    }
                });

                // Add Blazor Server services
                // DetailedErrors stated false, not left to the default (INV-8e): it is what keeps a
                // circuit's exception text out of the browser. ExceptionDisclosureCensusTests asserts it.
                builder.Services.AddRazorComponents()
                    .AddInteractiveServerComponents(o => o.DetailedErrors = false);
                builder.Services.AddRadzenComponents();
                builder.Services.AddScoped<Radzen.DialogService>();

                // Logging — reuse Serilog
                builder.Services.AddLogging(lb =>
                {
                    lb.ClearProviders();
                    lb.AddSerilog(dispose: false);
                });

                // Share all singleton services from the WPF container
                var wpf = App.Services!;
                RegisterSharedSingletons(builder.Services, wpf);

                // Authentication. Registered UNCONDITIONALLY — see AddSqlTriageAuth for why
                // gating it on rbac.Enabled is what left the other host with no auth at all.
                var rbac = wpf.GetService<RbacService>();
                // The proof cookie and Negotiate are registered for the local-administrator proof
                // (INV-8h); cookie names carry "Srv.{port}" so this host and the service on the same
                // machine never read each other's cookies (SB-29).
                builder.Services.AddSqlTriageAuth(rbac?.Config ?? rbacConfig, loopbackAdminProof: true, cookieTag: "Srv." + Port);

                var app = builder.Build();

                // FIRST in the pipeline (INV-8e): an unhandled exception answers 500 with a reference
                // and no exception text, and is logged here. This replaced UseDeveloperExceptionPage,
                // which sent the message and stack trace to every caller, LAN included.
                // Guards: WebHostErrorHandlingTests, ExceptionDisclosureCensusTests.
                app.UseSqlTriageErrorHandling(_logger);

                // Diagnostic: log every incoming request with duration
                app.Use(async (context, next) =>
                {
                    var stopwatch = Stopwatch.StartNew();
                    // No query string (INV-8e): it can carry a value the caller typed.
                    _logger.LogInformation("Server mode request: {Method} {Path}",
                        context.Request.Method, context.Request.Path);
                    try
                    {
                        await next();
                        stopwatch.Stop();
                        _logger.LogInformation("Server mode response: {StatusCode} for {Path} in {ElapsedMs}ms",
                            context.Response.StatusCode, context.Request.Path, stopwatch.ElapsedMilliseconds);
                    }
                    catch (Exception ex)
                    {
                        stopwatch.Stop();
                        _logger.LogError(ex, "Server mode error processing {Path} after {ElapsedMs}ms", context.Request.Path, stopwatch.ElapsedMilliseconds);
                        throw;
                    }
                });

                // Health check endpoint — verifies Kestrel is responding.
                // UNAUTHENTICATED on purpose (monitoring depends on it), so it says only that this
                // listener is alive. It used to return webRoot, contentRoot and whether the web
                // root existed: absolute filesystem paths handed to any unauthenticated caller on
                // the LAN, naming the install directory and, through it, the account it runs as.
                // A liveness probe needs none of that.
                app.MapGet("/_server/health", () => Results.Ok(new { status = "ok" }));

                // Diagnostic HTML page — verifies rendering without Blazor
                app.MapGet("/_server/diag", () => Results.Content(@"<!DOCTYPE html>
<html><head><title>Server Mode Diagnostic</title></head>
<body style='background:#1a1a2e;color:#0f8;font-family:Consolas;padding:40px'>
<h1>Server Mode is Working</h1>
<p>Kestrel is serving pages. If you see this but the main page is blank, the issue is with Blazor rendering.</p>
<ul>
<li><a href='/_server/health' style='color:#4af'>Health Check (JSON)</a></li>
<li><a href='/' style='color:#4af'>Main App (Blazor)</a></li>
</ul>
</body></html>", "text/html"));

                // THE FRONT DOOR: the interactive-application boundary, then static files, then
                // routing — the same three, in the same order, as the headless host, decided once
                // in InteractiveAppAdmission rather than reproduced by hand here.
                //
                // An unauthenticated caller from a non-loopback origin receives the sign-in path
                // and nothing else — no document, no static asset, no /_blazor circuit — so there
                // is no interactive application to smuggle a control into. This is the lane where
                // round 6's Experimental-toggle exploit was driven from 192.10.10.32 and where
                // round 7's alias probe was; both are unreachable from here now, and so is the
                // shape nobody has thought of yet.
                //
                // Everything already built stays in force BEHIND this — the per-surface
                // IsAuthorized gates, ShellGate on the always-rendered shell, ApiAuthorization on
                // /api, store-backed revocation. They are the second layer now, not the boundary.
                //
                // (The request log above is deliberately AHEAD of the gate, so a refusal still
                // shows up in the trace an operator reads.)
                app.UseSqlTriageFrontDoor(rbac ?? app.Services.GetRequiredService<RbacService>());

                // API key authentication for /api/* routes. /api is on the gate's allow-list — it
                // is not an interactive application, it carries a real machine credential, and
                // ApiAuthorization is its boundary. See InteractiveAppAdmission.AlwaysReachablePrefixes.
                //
                // This middleware is NOT that boundary and never was: with no ApiKey configured
                // (the default) it degrades to a same-origin CSRF heuristic that passes every GET.
                // That is why the eleven ungated GET reads below it answered 200 to an anonymous
                // LAN caller until 2026-08-03. Every route in ApiEndpoints now carries a
                // RequirePermission, which is the precondition the allow-list entry rests on.
                app.UseApiKeyAuth();

                // Browser authentication + the loopback claim. Unconditional: even with RBAC
                // dormant the circuit has to learn whether it is on loopback, or the console
                // user cannot reach Settings to configure RBAC in the first place.
                app.UseSqlTriageAuth(rbac ?? app.Services.GetRequiredService<RbacService>());

                app.UseAntiforgery();

                // REST API with structured error handling
                app.Use(ApiEndpoints.ExceptionHandler);
                app.MapApiEndpoints();

                app.MapRazorComponents<Components.ServerApp>()
                    .AddInteractiveServerRenderMode();

                await app.StartAsync();
                _webApp = app;

                // no-server-idle ruling: if the estate is empty at startup, announce the idle posture
                // exactly once. Collectors also call AnnounceOnce on their first idle tick (host-agnostic
                // safety net); the shared latch keeps it to a single line whichever fires first.
                try
                {
                    if (app.Services.GetService<IDbConnectionFactory>() is SqlServerConnectionFactory idleFactory
                        && idleFactory.IsUnconfigured)
                    {
                        SQLTriage.Data.NoServerIdleNotice.AnnounceOnce(_logger);
                    }
                }
                catch { /* the idle notice must never break startup */ }

                // Self-test: verify Kestrel is actually responding
                try
                {
                    using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                    var testUrl = $"http://localhost:{Port}/_server/health";
                    var response = await httpClient.GetAsync(testUrl);
                    var body = await response.Content.ReadAsStringAsync();
                    _logger.LogInformation("Server mode self-test: {StatusCode} from {Url} — {Body}",
                        (int)response.StatusCode, testUrl, body);
                }
                catch (Exception selfTestEx)
                {
                    _logger.LogError(selfTestEx, "Server mode self-test FAILED on port {Port}", Port);
                }

                // INV-8n (U8 4b, SC-09): measure HTTPS against the BOUND listener, OFF the WPF dispatcher (the probe
                // blocks up to its 15 s handshake timeout). Server mode binds every interface, so loopback is dialled.
                // MeasureHttps is the one writer of Live. Guard: HttpsListenerStateTests.
                var boundCert = _selfSignedCert;
                var (httpsLive, httpsProbe) = await Task.Run(() =>
                {
                    var live = SelfSignedTlsCertificate.MeasureHttps(listenerInfo, IPAddress.Loopback, boundCert, out var detail);
                    return (live, detail);
                });
                if (boundCert != null)
                {
                    if (httpsLive)
                        _logger.LogInformation("[HTTPS] Bound endpoint verified: {Probe}", httpsProbe);
                    else
                        _logger.LogWarning(
                            "[HTTPS] A certificate was verified and an HTTPS listener was configured on port {HttpsPort}, "
                            + "but that endpoint did NOT serve TLS when probed ({Probe}). Treat server mode as HTTP only "
                            + "on port {Port}.", HttpsPort, httpsProbe, Port);
                }
                HttpsRequirementNotice.LogAtStartIfNeeded(listenerInfo);   // I4: the setting is on and HTTPS is not Live
                SqlTriageAuth.WarnIfOAuthNeedsHttpsCallback(rbac?.Config ?? rbacConfig, listenerInfo);

                var hostName = Dns.GetHostName();
                Url = ComposeLocalUrl("http", Port);
                LanUrl = ComposeLanUrl("http", hostName, Port);
                (HttpsUrl, LanHttpsUrl) = ComposeHttpsUrls(listenerInfo, hostName);
                // INV-8h (2026-10-12): a browser on this machine is NOT admitted for being local; the
                // scope sentence is the posture's own for this host. The SQLTriage window is unchanged.
                _logger.LogInformation(
                    "Server mode started at {Url} (this machine) and {LanUrl} (other machines). {Scope} "
                    + "The SQLTriage window keeps full control. From another machine a configured sign-in "
                    + "method is required.",
                    Url, LanUrl, RbacService.BootstrapAdminScopeLocalAdmins);

                OnStateChanged?.Invoke();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to start server mode");
                _webApp = null;
                Url = null;
                HttpsUrl = null;
                LanUrl = null;
                LanHttpsUrl = null;
                throw;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task StopAsync()
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                if (_webApp == null) return;

                try
                {
                    await _webApp.StopAsync();
                    await _webApp.DisposeAsync();
                    _logger.LogInformation("Server mode stopped");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error stopping server mode");
                }
                finally
                {
                    _webApp = null;
                    Url = null;
                    HttpsUrl = null;
                    LanUrl = null;
                    LanHttpsUrl = null;
                    _selfSignedCert?.Dispose();
                    _selfSignedCert = null;
                    OnStateChanged?.Invoke();
                }
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
        }

        // Internal (not private) for test visibility (InternalsVisibleTo SQLTriage.Tests) —
        // see CompositionParityTests, which asserts the forwarded instances win over the
        // fresh ones AddSharedServices registers.
        internal static void RegisterSharedSingletons(IServiceCollection services, IServiceProvider wpf)
        {
            // Robust base: register the FULL shared service set first, so server-mode circuits can
            // resolve ANY service the shared shell / pages inject. This method previously hand-listed
            // registrations and 500'd whenever a component injected an unlisted one (WelcomeTourService,
            // IServerConnectionManager, PowerEstimateService, …). The TryAdd<> overrides below then
            // replace the stateful + background singletons with the RUNNING WPF app's instances, so the
            // browser and the desktop share one corpus / connection set / cache / scan state. Safe:
            // AddSharedServices registers no hosted services, so nothing double-starts.
            var sharedConfig = wpf.GetService<Microsoft.Extensions.Configuration.IConfiguration>()
                               ?? new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
            SQLTriage.Data.ServiceCollectionExtensions.AddSharedServices(services, sharedConfig);

            // This container serves BROWSERS, so its circuits are subject to RBAC. Registered
            // after AddSharedServices so it overrides the Desktop default — and deliberately NOT
            // forwarded from the WPF container, which is the whole point: one process, two
            // containers, two different answers.
            //
            // DesktopServerMode (INV-8h, 2026-10-12): a browser on this machine needs a proved member
            // of BUILTIN\Administrators for the loopback hatch; the WPF window (Desktop) is unchanged.
            // HostFlagCensusTests pins this registration.
            services.AddSingleton(HostEnvironmentInfo.DesktopServerMode);

            // Forward all known singletons by resolved instance
            TryAdd<Microsoft.Extensions.Configuration.IConfiguration>(services, wpf);
            TryAdd<ServerConnectionManager>(services, wpf);
            TryAdd<GlobalInstanceSelector>(services, wpf);
            TryAdd<WebView2Helper>(services, wpf);
            TryAdd<AutoUpdateService>(services, wpf);
            TryAdd<UserSettingsService>(services, wpf);
            // KeyboardShortcutService is deliberately NOT forwarded. TryAdd<T> registers the
            // WPF container's RESOLVED INSTANCE as a singleton, which would hand every browser
            // circuit the desktop's shortcut bus and re-create the exact cross-circuit multicast
            // the scoped lifetime exists to remove. AddSharedServices already registers it
            // AddScoped for this container. DiLifetimeCensusTests fails if it comes back.
            TryAdd<ConnectionHealthService>(services, wpf);
            TryAdd<AlertingService>(services, wpf);
            TryAdd<AlertDefinitionService>(services, wpf);
            TryAdd<AlertHistoryService>(services, wpf);
            TryAdd<AlertEvaluationService>(services, wpf);
            TryAdd<ScheduledTaskDefinitionService>(services, wpf);
            TryAdd<ScheduledTaskHistoryService>(services, wpf);
            TryAdd<ScheduledTaskEngine>(services, wpf);
            TryAdd<MemoryMonitorService>(services, wpf);
            TryAdd<ConfigurationValidator>(services, wpf);
            TryAdd<LogCleanupService>(services, wpf);
            TryAdd<AuditLogService>(services, wpf);
            // Ruling R1 (2026-09-01): the DDL journal writes both registers. Forwarded from the
            // WPF container like every other service here, so the server-mode UI journals through
            // the same instance the desktop host does.
            TryAdd<DdlJournal>(services, wpf);
            // CredentialProtector is static — no need to register
            TryAdd<IDbConnectionFactory>(services, wpf);
            TryAdd<SqlServerConnectionFactory>(services, wpf);
            TryAdd<DatabaseAvailabilityService>(services, wpf);
            TryAdd<DashboardConfigService>(services, wpf);
            TryAdd<QueryExecutor>(services, wpf);
            TryAdd<ResilienceService>(services, wpf);
            TryAdd<QueryRegistry>(services, wpf);
            TryAdd<IQueryOrchestrator, QueryOrchestrator>(services, wpf);
            TryAdd<IMemoryCache, MemoryCache>(services, wpf);
            TryAdd<ICacheHotTier, CacheHotTier>(services, wpf);
            TryAdd<CheckRepositoryService>(services, wpf);
            TryAdd<CheckExecutionService>(services, wpf);
            TryAdd<DiagnosticScriptRunner>(services, wpf);
            TryAdd<FullAuditStateService>(services, wpf);
            // ToastService is deliberately NOT forwarded (lane toast-broadcast-to-every-circuit, 2026-10-27; the
            // KeyboardShortcutService precedent above). Forwarding its INSTANCE painted one browser's toasts in the desktop
            // window and every other browser. AddSharedServices registers it AddScoped for this container. What IS shared
            // is the engine bus: the WPF container's ToastBroadcast INSTANCE, because the forwarded engines above raise
            // their toasts on it, so a browser circuit hears exactly the engine toasts the desktop window hears.
            // ToastRoutingHostDiTests and DiLifetimeCensusTests fail if ToastService comes back here.
            TryAdd<ToastBroadcast>(services, wpf);
            // INV-LE: from here LAN circuits read the WPF container's process-shared stores (QuickCheckStateService,
            // ReportBundleService, ...). No mark is set: text in those stores never carries full text, whenever and
            // whoever wrote it (SafeErrorText.ForSharedStore(ex, log); lane bundle-operator-error-text M5 deleted the
            // one-way mark, which left text written before this point in full). Guard: SharedStoreBeforeMarkTests.
            TryAdd<PrintService>(services, wpf);
            TryAdd<SqlAssessmentService>(services, wpf);

            TryAdd<ReportPageConfigService>(services, wpf);
            TryAdd<XEventService>(services, wpf);
            TryAdd<InstallProvenanceService>(services, wpf);
            TryAdd<AdminAuthService>(services, wpf);
            TryAdd<QuickCheckStateService>(services, wpf);
            TryAdd<VulnerabilityAssessmentStateService>(services, wpf);
            TryAdd<ThemeService>(services, wpf);
            TryAdd<ServerModeService>(services, wpf);
            TryAdd<DataProtectionService>(services, wpf);
            TryAdd<NotificationChannelService>(services, wpf);
            TryAdd<AzureBlobExportService>(services, wpf);
            TryAdd<ProcessGuard>(services, wpf);
            TryAdd<ProductionReadinessGate>(services, wpf);
            TryAdd<RbacService>(services, wpf);
            TryAdd<IRbacEnforcementPostureAccessor>(services, wpf);   // security-8: the shell's narrow posture handle, forwarded from the WPF RbacService singleton
            TryAdd<AutoRefreshService>(services, wpf);
            TryAdd<HealthCheckService>(services, wpf);
            TryAdd<BPScriptService>(services, wpf);
            TryAdd<SessionDataService>(services, wpf);
            TryAdd<LiveSessionSampler>(services, wpf);   // lane live-session-sampler, S2: one sampler per server across the desktop and its browser lane
            TryAdd<SessionManager>(services, wpf);
            TryAdd<LocalLogService>(services, wpf);
            TryAdd<PowerShellService>(services, wpf);
            TryAdd<Caching.liveQueriesCacheStore>(services, wpf);
            TryAdd<Caching.CacheStateTracker>(services, wpf);
            TryAdd<Caching.CachingQueryExecutor>(services, wpf);
            TryAdd<Caching.CacheEvictionService>(services, wpf);
            TryAdd<Caching.liveQueriesMaintenanceService>(services, wpf);

            // App-wide singletons the shared shell (MainLayout / NavMenu) injects. Shared from the
            // WPF container so server-mode circuits see the same bundle / feature / licensing state.
            // If you add an @inject of an app-wide singleton to a shared layout/component, register
            // it here too — otherwise server mode 500s on "no registered service" at render.
            TryAdd<SQLTriage.Data.Services.Licensing.IBundleAccessor>(services, wpf);
            TryAdd<SQLTriage.Data.Services.Capacity.IConsolidationModelProvider>(services, wpf);
            // Added 2026-08-05: Pages/QuickCheck.razor ships in EVERY profile and now asks this
            // before it offers a one-click fix, so a server-mode circuit rendering the results grid
            // needs it forwarded or the page 500s on "no registered service" — exactly what the
            // comment above warns about. The three /remediation-family pages already injected it
            // and were therefore already unrenderable in server mode; forwarding it here fixes
            // those as a side effect. Same instance as the desktop container, so the licence
            // reading cannot differ between the two lanes.
#if !SQLT_NO_PREMIUM   // the fix engine is Compile-Removed from community (lane service-first-u5c); no community page injects it
            TryAdd<SQLTriage.Data.Services.Remediation.IRemediationCapability>(services, wpf);
#endif
            TryAdd<IFeatureGate>(services, wpf);
            TryAdd<PanelMetricsService>(services, wpf);

            // Licensing: the CONCRETE BundleAccessor must be forwarded alongside the interface.
            // AddSharedServices registers BundleAccessor as a concrete singleton and maps
            // IBundleAccessor onto it; forwarding only the interface left this container with a
            // second, empty BundleAccessor — and LicenseService takes the CONCRETE type, so a
            // browser-lane activation called Replace() on that orphan while every consumer kept
            // reading the desktop instance. Activating from the browser appeared to succeed and
            // changed nothing.
            TryAdd<SQLTriage.Data.Services.Licensing.BundleAccessor>(services, wpf);
            TryAdd<SQLTriage.Data.Services.Licensing.LicenseService>(services, wpf);

            // Seat claims and the demo-run ledger are per-process state that gates real runs.
            // A second instance here would let the browser lane claim seats / demo runs the
            // desktop lane cannot see, so the two lanes would disagree about the same licence.
            TryAdd<SQLTriage.Data.Services.Licensing.ISeatRegister>(services, wpf);
            TryAdd<SQLTriage.Data.Services.Editions.IContentEntitlements>(services, wpf);
            TryAdd<SQLTriage.Data.Services.Licensing.IDemoRunLedger>(services, wpf);

            // Services the WPF host explicitly STARTS at boot (see App.xaml.cs OnStartupAsync).
            // AddSharedServices would hand this container a fresh, never-started copy whose
            // in-memory buffers are empty, so the same page renders data on the desktop and
            // "no data" in the browser. Forward the running instances instead.
            TryAdd<AlertBaselineService>(services, wpf);
            TryAdd<BlockingForensicsService>(services, wpf);
            TryAdd<HealthMetricsCollectorService>(services, wpf);
            TryAdd<HistoricalPerformanceService>(services, wpf);
            TryAdd<CodeHotspotsCacheService>(services, wpf);
            TryAdd<WaitStatsService>(services, wpf);
            // Not started at boot: forwarded so the desktop and the browser share one per-server previous
            // sample, and a desktop tab and a browser tab never double-sample (lane live-pain-now, R-M1).
            TryAdd<PainNowService>(services, wpf);
            TryAdd<UptimeTrackerService>(services, wpf);
            TryAdd<PerformanceInspectorService>(services, wpf);
            TryAdd<AcceptedFindingsService>(services, wpf);
            TryAdd<ChangeItemService>(services, wpf);
            TryAdd<SQLTriage.Data.Services.Capacity.ConsolidationCollector>(services, wpf);
            TryAdd<SQLTriage.Data.Services.MissingIndexSnapshotCollector>(services, wpf);

            // Interface forwards to shared concrete singletons (mirror AddSharedServices). The
            // concretes above are shared from the WPF container; map the interfaces some shell
            // services depend on (e.g. ServerContextService → IServerConnectionManager).
            services.AddSingleton<IServerConnectionManager>(sp => sp.GetRequiredService<ServerConnectionManager>());
            TryAdd<SqlWatchInstanceDiscovery>(services, wpf);

            // Scoped services — each browser tab/circuit gets its own instance. Mirror the
            // AddScoped set in ServiceCollectionExtensions for services the shared shell injects.
            services.AddScoped<DashboardDataService>();
            services.AddScoped<AppUserState>();
            services.AddScoped<CorrelationIdAccessor>();
            services.AddScoped<WelcomeTourService>();
            services.AddScoped<IServerContextService, ServerContextService>();

            // Circuit handler — monitors Blazor Server circuit lifecycle
            services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler, AppCircuitHandler>();
        }

        private static void TryAdd<T>(IServiceCollection services, IServiceProvider provider) where T : class
        {
            try
            {
                var instance = provider.GetService<T>();
                if (instance != null)
                {
                    services.AddSingleton(instance);
                    Log.Debug("ServerMode: registered {Service}", typeof(T).Name);
                }
                else
                {
                    Log.Warning("ServerMode: {Service} not found in WPF container", typeof(T).Name);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "ServerMode: failed to register {Service}", typeof(T).Name);
            }
        }

        private static void TryAdd<TService, TImplementation>(IServiceCollection services, IServiceProvider provider)
            where TService : class
            where TImplementation : class, TService
        {
            try
            {
                var instance = provider.GetService<TService>();
                if (instance != null)
                {
                    services.AddSingleton<TService>(instance);
                    Log.Debug("ServerMode: registered {Service}", typeof(TService).Name);
                }
                else
                {
                    Log.Warning("ServerMode: {Service} not found in WPF container", typeof(TService).Name);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "ServerMode: failed to register {Service}", typeof(TService).Name);
            }
        }

        // Authentication (cookie + OAuth + Negotiate) and the /auth/* endpoints used to live
        // here as two private methods. They now live in SqlTriageAuth so the headless host and
        // the installed Windows service run the SAME pipeline — see AddSqlTriageAuth for the
        // live evidence that the other host had no authentication at all.

        private static int FindAvailablePort(int preferred)
        {
            for (int port = preferred; port < preferred + 20; port++)
            {
                try
                {
                    // Probe EXACTLY the way Kestrel binds, or the probe is blind.
                    //
                    // This used to open TcpListener(IPAddress.Any) with the comment "Kestrel binds
                    // 0.0.0.0" — which is wrong. ConfigureKestrel calls ListenAnyIP, and that binds
                    // [::] in DUAL-STACK mode. An IPv4-only probe is therefore strictly narrower
                    // than the real bind, so it can SUCCEED on a port the server then fails to take.
                    // Proven 2026-07-20: an IPv4 probe bound an occupied 5150 while a dual-stack
                    // bind on the same port threw; the same IPv4 probe on a free 5199 also bound,
                    // so it was blind, not merely erroring. The consequence was ugly — the service
                    // starts, fails to bind, dies, and the restart/60000 recovery policy loops it.
                    using var listener = Socket.OSSupportsIPv6
                        ? new TcpListener(IPAddress.IPv6Any, port) { Server = { DualMode = true } }
                        : new TcpListener(IPAddress.Any, port);
                    listener.Start();
                    listener.Stop();
                    return port;
                }
                catch { /* port in use, try next */ }
            }
            // Last resort: let OS pick
            using var tmp = new TcpListener(IPAddress.Loopback, 0);
            tmp.Start();
            int p = ((IPEndPoint)tmp.LocalEndpoint).Port;
            tmp.Stop();
            return p;
        }
    }
}
