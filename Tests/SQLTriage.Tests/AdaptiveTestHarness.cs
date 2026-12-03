/* In the name of God, the Merciful, the Compassionate */

// ── L1 (lane service-first-U2, 2026-09-29): the shared harness of the adaptive-bounds tests ─────────
//
// Used by AdaptiveBoundsPropertyTests, AdaptiveFloorsCensusTests and BaselineSpanTests. It builds a
// REAL AlertBaselineService over a copy of the SHIPPED alert definitions, with its cache store
// repointed at a database of the test's own (never the SQLTriage-cache.db beside the test assembly),
// and drives the REAL evaluator (ObserveAndApplyAsync, the standard path). Nothing here decides
// anything: every decision under test is product code.
//
// HARNESS: the shapes are copied from AlertFiredLineNamesItsBasisTests (NewBaselineService, SeedStats,
// Repoint, FirstFireAsync), which copied them from AlertBaselineFenceDirectionTests.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

internal sealed class AdaptiveTestHarness : IDisposable
{
    internal const string Server = ".\\NEW2022";

    private readonly string _dir;
    private readonly List<liveQueriesCacheStore> _caches = new();

    internal AdaptiveTestHarness()
    {
        _dir = Path.Combine(Path.GetTempPath(), "adaptive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        foreach (var c in _caches) { try { c.Dispose(); } catch { /* best effort */ } }
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    internal static readonly List<(string AlertId, string ServerName, double Value, DateTime SampledAt)> NoTrend = new();

    /// <summary>The cache store the last <see cref="NewBaseline"/> built, repointed at this test's own file.</summary>
    internal liveQueriesCacheStore? BaselineCache { get; private set; }

    /// <summary>A real AlertBaselineService over a copy of the SHIPPED definitions, learning on.</summary>
    internal AlertBaselineService NewBaseline(out AlertDefinitionService definitions, bool perServer = true, bool enabled = true)
    {
        var local = Path.Combine(_dir, "alert-definitions-" + Guid.NewGuid().ToString("N") + ".json");
        File.Copy(ShippedConfig.Path("alert-definitions.json"), local);
        definitions = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, local);

        var settings = new UserSettingsService(Path.Combine(_dir, "user-settings-" + Guid.NewGuid().ToString("N") + ".json"));
        settings.SetAlertBaselineEnabled(enabled);
        settings.SetAlertBaselinePerServer(perServer);

        BaselineCache = NewCache();
        return new AlertBaselineService(
            NullLogger<AlertBaselineService>.Instance,
            definitions,
            new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
            BaselineCache,
            settings);
    }

    /// <summary>A cache store of this test's own, never the one beside the test assembly.</summary>
    internal liveQueriesCacheStore NewCache()
    {
        var cache = new liveQueriesCacheStore();
        Repoint(cache, Path.Combine(_dir, "cache-" + Guid.NewGuid().ToString("N") + ".db"));
        _caches.Add(cache);
        return cache;
    }

    /// <summary>Writes a stats row straight into the service's in-memory cache, with the service's OWN key function.</summary>
    internal static void SeedStats(AlertBaselineService svc, string alertId, string server, BaselineStats stats)
    {
        var key = (string)typeof(AlertBaselineService)
            .GetMethod("Key", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { alertId, server })!;
        var dict = (ConcurrentDictionary<string, BaselineStats>)typeof(AlertBaselineService)
            .GetField("_stats", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(svc)!;
        dict[key] = stats;
    }

    /// <summary>
    /// Runs ONE observation through the real standard path and returns the state it built for this alert,
    /// or null when it did not fire. Dry run unless the caller says otherwise; a caller that turns dry run
    /// off owns the history rows it writes (use a unique server name and resolve it in finally).
    /// </summary>
    internal async Task<AlertState?> ObserveAsync(AlertDefinition alert, AlertDefinitionService definitions,
        AlertBaselineService? baseline, string server, double value, bool dryRun = true,
        ILogger<AlertEvaluationService>? logger = null, AlertHistoryService? history = null)
    {
        using var svc = new AlertEvaluationService(
            logger ?? NullLogger<AlertEvaluationService>.Instance,
            definitions,
            history ?? new AlertHistoryService(NullLogger<AlertHistoryService>.Instance),
            new AlertingService(NullLogger<AlertingService>.Instance),
            new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance),
            new ToastBroadcast(),
            new NotificationChannelService(NullLogger<NotificationChannelService>.Instance,
                new AlertTemplateService(NullLogger<AlertTemplateService>.Instance)),
            NewCache(),
            null!,
            baseline,
            evalFailureStorePath: Path.Combine(_dir, "eval-failures-" + Guid.NewGuid().ToString("N") + ".json"))
        { DryRun = dryRun };

        await svc.ObserveAndApplyAsync(alert, server, value, DateTime.UtcNow);
        return svc.ActiveAlerts.FirstOrDefault(s => s.AlertId == alert.Id);
    }

    /// <summary>A stats row that would fire a learned fence for a greater_than alert at any value past
    /// <paramref name="warnFence"/>: 40 samples, spread, a strict band, and an 8-day span.</summary>
    internal static BaselineStats UpperFenceRow(string alertId, double warnFence, double spanHours = 192) => new()
    {
        AlertId = alertId, ServerName = Server, SampleCount = 40,
        P25 = warnFence - 10, P50 = warnFence - 5, P75 = warnFence - 3, Iqr = 7,
        ThresholdWarn = warnFence, ThresholdCrit = warnFence + 10,
        ThresholdWarnLower = warnFence - 30, ThresholdCritLower = warnFence - 40,
        SpanHours = spanHours, LastComputed = DateTime.UtcNow,
    };

    /// <summary>One alert as the EMBEDDED shipped catalogue carries it (the bytes that install), as JSON.</summary>
    internal static System.Text.Json.Nodes.JsonObject ShippedAlertJson(string id)
    {
        var json = AlertDefinitionMigrator.ReadShippedDefaults();
        Assert.False(string.IsNullOrEmpty(json), "HARNESS: the embedded shipped catalogue did not load");
        var node = System.Text.Json.Nodes.JsonNode.Parse(json!)!["alerts"]!.AsArray()
            .Select(n => n!.AsObject())
            .SingleOrDefault(o => string.Equals(o["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase));
        Assert.True(node != null, $"HARNESS: the embedded catalogue has no alert {id}");
        return node!;
    }

    /// <summary>One alert as the EMBEDDED shipped catalogue carries it, through the product's own model.</summary>
    internal static AlertDefinition ShippedAlert(string id)
        => System.Text.Json.JsonSerializer.Deserialize<AlertDefinition>(ShippedAlertJson(id).ToJsonString(),
               new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static void Repoint(liveQueriesCacheStore cache, string dbPath)
    {
        typeof(liveQueriesCacheStore).GetField("_connectionString", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(cache, "Data Source=" + dbPath + ";Mode=ReadWriteCreate;");
        typeof(liveQueriesCacheStore).GetMethod("InitializeSchema", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(cache, null);
    }
}
