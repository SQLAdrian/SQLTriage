/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Scheduling;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// An engine built the way <c>EscalationChannelRoutingTests.BuildEngine</c> builds one, copied here (as the other
/// engine-level test classes do) for the lane service-first-U3 classes. Everything is its own: a temp folder, a
/// definitions file with the given global defaults, a history database repointed into the folder, and a channel
/// service whose HttpClient is a capturing handler, so nothing leaves the box. Toasts are captured from
/// <see cref="ToastBroadcast.OnShow"/> (the engine's toasts are broadcasts since lane toast-broadcast-to-every-circuit).
/// </summary>
internal sealed class U3EngineHarness : IDisposable
{
    internal const string Server = @"U3-HARNESS\SQL1";

    internal readonly string Dir = Path.Combine(Path.GetTempPath(), "u3-engine-" + Guid.NewGuid().ToString("N"));
    internal readonly U3CapturingHandler Handler = new();
    internal readonly U3CapturingLogger<AlertEvaluationService> Log = new();
    internal readonly List<ToastNotification> Toasts = new();
    internal NotificationChannelService Channels { get; }
    internal AlertDefinitionService Definitions { get; }
    internal AlertHistoryService History { get; }
    internal ToastBroadcast Toast { get; } = new();
    internal AlertEvaluationService Engine { get; }
    internal string HistoryConnectionString { get; }
    private readonly liveQueriesCacheStore _cache = new();

    internal ServerConnectionManager Connections { get; }

    internal U3EngineHarness(AlertGlobalDefaults defaults, NotificationChannelConfig? channels = null, string? hostKind = null,
                             string? evalDir = null, AlertDefinition[]? alerts = null,
                             SQLTriage.Data.Services.Licensing.ILicenceLeaseStatus? leaseStatus = null)
    {
        Directory.CreateDirectory(Dir);
        var defsPath = Path.Combine(Dir, "alert-definitions.json");
        U3DefinitionsFiles.Write(defsPath, defaults, alerts ?? Array.Empty<AlertDefinition>());
        Connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null, Path.Combine(Dir, "connections.json"));
        Definitions = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, defsPath);

        var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance, Path.Combine(Dir, "alert-templates.json"));
        Channels = new NotificationChannelService(NullLogger<NotificationChannelService>.Instance, templates);
        Repoint(Channels, "_configFilePath", Path.Combine(Dir, "notification-channels.json"));
        typeof(NotificationChannelService).GetMethod("LoadConfig", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Channels, null);
        Repoint(Channels, "_httpClient", new HttpClient(Handler));
        if (channels != null) Assert.Equal(StoreWriteOutcome.Saved, Channels.UpdateConfig(channels));

        HistoryConnectionString = HistoryConnectionStringIn(Dir);
        History = HistoryOver(HistoryConnectionString);

        typeof(liveQueriesCacheStore).GetField("_connectionString", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_cache, "Data Source=" + Path.Combine(Dir, "cache.db") + ";Mode=ReadWriteCreate;");
        typeof(liveQueriesCacheStore).GetMethod("InitializeSchema", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_cache, null);

        Toast.OnShow += t => { lock (Toasts) Toasts.Add(t); };

        var eval = evalDir ?? Dir;
        Directory.CreateDirectory(eval);
        Engine = new AlertEvaluationService(
            Log, Definitions, History,
            new AlertingService(NullLogger<AlertingService>.Instance, Path.Combine(Dir, "alert-thresholds.json")),
            Connections,
            Toast, Channels, _cache, new U3InlineOrchestrator(),
            evalFailureStorePath: Path.Combine(eval, "eval-failures.json"), leaseStatus: leaseStatus)
        {
            DryRun = false,
            CommunityBuildForTests = false,
            HostKindForTests = hostKind ?? "test",
        };
    }

    /// <summary>One channel on (Webhook, at info), so one dispatch is one request on the handler.</summary>
    internal static NotificationChannelConfig WebhookOnly() => new()
    {
        Webhook = new WebhookChannelConfig { Enabled = true, Url = "https://u3-webhook.example.invalid/hook", MinimumSeverity = "info" },
    };

    /// <summary>Webhook and SMTP (OAuth2, so the send is HTTP and lands on the handler) on, at info.</summary>
    internal static NotificationChannelConfig WebhookAndSmtp()
    {
        var c = WebhookOnly();
        c.Smtp = new SmtpChannelConfig
        {
            Enabled = true, UseOAuth2 = true, TenantId = "contoso.example",
            ClientId = "00000000-0000-0000-0000-000000000001", ClientSecret = "not-a-real-secret",
            FromAddress = "alerts@example.invalid", ToAddresses = new List<string> { "dba@example.invalid" },
            MinimumSeverity = "info",
        };
        return c;
    }

    /// <summary>No channel switched on.</summary>
    internal static NotificationChannelConfig NoChannels() => new();

    /// <summary>A standard (query) alert, no hold, Warning 10 and Critical 20. A catalogue id makes it a cause
    /// or a symptom (ProductSignalKinds); any other id has no kind.</summary>
    internal static AlertDefinition Standard(string id, double? critical = 20) => new()
    {
        Id = id,
        Name = "U3 subject " + id,
        Enabled = true,
        Severity = "Warning",
        Thresholds = new AlertThresholds { Warning = 10, Critical = critical },
        Operator = "greater_than",
        Unit = "percent",
        FrequencySeconds = 60,
        Query = "SELECT 1 AS value",
    };

    /// <summary>A special-path (connectivity) alert that fires Warning on every cycle it is driven.</summary>
    internal static AlertDefinition Special(string id) => new()
    {
        Id = id,
        Name = "U3 special " + id,
        QueryMode = "connectivity_check",
        Operator = "greater_than",
        Thresholds = new AlertThresholds { Warning = 0 },
        Severity = "Warning",
    };

    /// <summary>One standard-path firing cycle with this reading; waits for the dispatch the cycle started.</summary>
    internal async Task CycleAsync(AlertDefinition alert, double value, string server = Server)
    {
        var before = Engine.LastFiringDispatch;
        await Engine.ObserveAndApplyAsync(alert, server, value, DateTime.UtcNow);
        var after = Engine.LastFiringDispatch;
        if (!ReferenceEquals(before, after)) await after;
        await Engine.LastEscalationDispatch;
    }

    /// <summary>One special-path cycle against a dead endpoint (refused at once), so the connectivity alert fires.</summary>
    internal async Task SpecialCycleAsync(AlertDefinition alert)
    {
        const string dead = "127.0.0.1,1";
        var before = Engine.LastFiringDispatch;
        await Engine.EvaluateSpecialAlertAsync(alert, new ServerConnection
        {
            Id = Guid.NewGuid().ToString(), ServerNames = dead, UseWindowsAuthentication = true, ConnectionTimeout = 2, IsEnabled = true,
        }, dead, new AlertGlobalDefaults());
        var after = Engine.LastFiringDispatch;
        if (!ReferenceEquals(before, after)) await after;
    }

    /// <summary>Requests that reached the webhook URL: one per dispatch that included the webhook.</summary>
    internal int WebhookPosts => Handler.Urls.Count(u => u.Contains("u3-webhook", StringComparison.Ordinal));

    internal int AlertToasts(string alertName) { lock (Toasts) return Toasts.Count(t => t.Title.StartsWith(alertName, StringComparison.Ordinal)); }

    internal List<string> LinesStarting(string prefix) => Log.All().Where(l => l.StartsWith(prefix, StringComparison.Ordinal)).ToList();

    /// <summary>Clears the engine's cooldown stamp for one alert on one server, as if the cooldown had elapsed.</summary>
    internal void ExpireCooldown(string alertId, string server = Server)
    {
        var f = typeof(AlertEvaluationService).GetField("_lastNotified", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var dict = (System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)f.GetValue(Engine)!;
        foreach (var k in dict.Keys.ToList())
            if (k.StartsWith(alertId, StringComparison.OrdinalIgnoreCase) || k.Contains(alertId, StringComparison.OrdinalIgnoreCase))
                dict[k] = DateTime.UtcNow.AddDays(-1);
    }

    /// <summary>
    /// lane alert-restart-refire: a SECOND engine over THIS harness's history store, definitions, channels, toasts and
    /// cache - the in-process model of "the service restarted". It gets its own logger and its own connection store
    /// (<paramref name="connections"/>), because <c>EvaluateAllAsync</c> needs enabled servers and this harness's own
    /// connection store is empty. A NEW AlertHistoryService instance over the same connection string, so nothing in
    /// memory is shared with <see cref="Engine"/> except what the store carries. <paramref name="breaker"/> and
    /// <paramref name="orchestrator"/> (lane instance-unreachable-starved-by-breaker) let a test drive a whole cycle with
    /// a circuit breaker and record which evaluations it attempted; both default to the harness's old behaviour.
    /// <paramref name="pool"/> and <paramref name="definitions"/> (lane bundle-alert-round-trips) let a test drive a cycle
    /// through the product's connection pool and over a definitions file of its own (the round-trip measurement and the
    /// batch tests); both default to the old behaviour (no pool, this harness's definitions).
    /// </summary>
    internal AlertEvaluationService NewEngineOverThisStore(ServerConnectionManager connections, U3CapturingLogger<AlertEvaluationService> log,
                                                         AlertHistoryService? history = null,
                                                         ServerCircuitBreakerService? breaker = null,
                                                         IQueryOrchestrator? orchestrator = null,
                                                         SqlConnectionPoolService? pool = null,
                                                         AlertDefinitionService? definitions = null,
                                                         Microsoft.Extensions.Configuration.IConfiguration? configuration = null,
                                                         OwnImpactGovernor? ownImpact = null)
        => new(log, definitions ?? Definitions, history ?? HistoryOver(HistoryConnectionString),
               new AlertingService(NullLogger<AlertingService>.Instance, Path.Combine(Dir, "alert-thresholds-" + Guid.NewGuid().ToString("N") + ".json")),
               connections, Toast, Channels, _cache, orchestrator ?? new U3InlineOrchestrator(),
               breaker: breaker,
               pool: pool,
               configuration: configuration,
               evalFailureStorePath: Path.Combine(Dir, "eval-failures-" + Guid.NewGuid().ToString("N") + ".json"),
               ownImpact: ownImpact)
        {
            DryRun = false,
            CommunityBuildForTests = false,
            HostKindForTests = "test",
        };

    /// <summary>A connection store in this harness's folder holding one enabled connection per server name.</summary>
    internal ServerConnectionManager ConnectionsFor(params string[] servers)
    {
        var list = servers.Select(s => new ServerConnection
        {
            Id = Guid.NewGuid().ToString(), ServerNames = s, UseWindowsAuthentication = true, ConnectionTimeout = 2, IsEnabled = true,
        }).ToList();
        var path = Path.Combine(Dir, Guid.NewGuid().ToString("N") + "-server-connections.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(list));
        return new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null, connectionsFilePath: path);
    }

    /// <summary>The connection string of an alert-history store in <paramref name="dir"/>.</summary>
    internal static string HistoryConnectionStringIn(string dir)
        => $"Data Source={Path.Combine(dir, "alert-history.db")};Mode=ReadWriteCreate;Cache=Shared";

    /// <summary>
    /// A NEW <see cref="AlertHistoryService"/> over the store at <paramref name="connectionString"/>, schema and
    /// migration applied. THE ONLY SEAM for a temp history store: AlertHistoryService has no path parameter, so this
    /// repoints its connection string by reflection (its constructor still initialises the shared store beside the
    /// test assembly, and writes no row there).
    /// <para><b>Why every engine test that drives <c>EvaluateAllAsync</c> must use one (lane alert-restart-refire, H2,
    /// 2026-10-07).</b> The first cycle of an engine now RELOADS every open row of the shared store whose key is in its
    /// live set. A test on the shared store would load other tests' rows (and earlier runs' rows) into its engine.
    /// Two engines over ONE connection string is also how AlertRestartRefireTests models a restart.</para>
    /// </summary>
    internal static AlertHistoryService HistoryOver(string connectionString)
    {
        var history = new AlertHistoryService(NullLogger<AlertHistoryService>.Instance);
        Repoint(history, "_connectionString", connectionString);
        typeof(AlertHistoryService).GetMethod("InitializeSchema", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(history, null);
        typeof(AlertHistoryService).GetMethod("MigrateIncidentColumns", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(history, null);
        return history;
    }

    /// <summary>A NEW <see cref="AlertHistoryService"/> over a store in <paramref name="dir"/> (created if absent).</summary>
    internal static AlertHistoryService IsolatedHistory(string dir)
    {
        Directory.CreateDirectory(dir);
        return HistoryOver(HistoryConnectionStringIn(dir));
    }

    internal static void Repoint(object target, string field, object value)
    {
        var f = target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(f);
        f!.SetValue(target, value);
    }

    public void Dispose()
    {
        try { Engine.Dispose(); } catch { /* best effort */ }
        try { _cache.Dispose(); } catch { /* best effort */ }
        try { Directory.Delete(Dir, recursive: true); } catch { /* best effort: SQLite may still hold a handle */ }
    }
}

/// <summary>Answers every request 200 and records the URL. Nothing reaches the network.</summary>
internal sealed class U3CapturingHandler : HttpMessageHandler
{
    private readonly List<string> _urls = new();
    private readonly List<(string Url, string Body)> _requests = new();
    internal List<string> Urls { get { lock (_urls) return _urls.ToList(); } }

    /// <summary>Every request's URL and body, in order (lane alert-cadence-tiers: what each channel was sent).</summary>
    internal List<(string Url, string Body)> Requests { get { lock (_urls) return _requests.ToList(); } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
        lock (_urls) { _urls.Add(request.RequestUri?.ToString() ?? string.Empty); _requests.Add((request.RequestUri?.ToString() ?? string.Empty, body)); }
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"access_token\":\"t\",\"expires_in\":3600,\"result\":{\"sys_id\":\"1\",\"number\":\"INC1\"},\"messages\":[{\"id\":\"m\"}]}",
                System.Text.Encoding.UTF8, "application/json")
        };
    }
}

/// <summary>Runs the work inline, exactly as the real orchestrator does on the happy path.</summary>
internal sealed class U3InlineOrchestrator : IQueryOrchestrator
{
    public async Task<QueryResult> EnqueueAsync(QueryRequest request, QueryPriority priority, CancellationToken cancellationToken = default)
    {
        try { await request.Work(cancellationToken); return new QueryResult { QueryId = request.QueryId, Success = true }; }
        catch (Exception ex) { return new QueryResult { QueryId = request.QueryId, Success = false, Exception = ex }; }
    }
    public Task<OrchestratorHealth> GetHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult(new OrchestratorHealth());
    public Task<OrchestratorMetrics> GetMetricsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new OrchestratorMetrics());
    public void UpdateLimits(int globalConcurrency, int perServerConcurrency) { }
    public void Start() { }
    public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
