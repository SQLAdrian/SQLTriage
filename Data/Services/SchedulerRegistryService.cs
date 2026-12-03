/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Scheduling;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// The rows of the Scheduler Health page's Service Registry card.
    /// <para><b>THE INVARIANT (lane ll-schedhealth-interval):</b> every interval, count and status the Scheduler Health page
    /// shows is read from the running service when this registry can reach that service, or is flagged
    /// <see cref="SchedulerServiceInfo.IsConfiguredValue"/> so the page labels it a configured/default value that was not
    /// read from the service. A status of "running" is never shown for a service this registry did not see running. The
    /// five background rows are made in ONE place, <see cref="DescribeServices"/>, through <see cref="Observed"/> and
    /// <see cref="NotObserved"/>, and the QueryScheduler row by <see cref="QuerySchedulerRow"/>; guarded by
    /// SchedulerRegistryHonestRowsTests. That scheduler is this registry's own constructor dependency and starts its
    /// processor in its constructor, but it exposes no running or stopped state, so its row is "not monitored", never
    /// "running"; its multiplier and counts are read from it live.</para>
    /// <para>No host registers this service in DI (it depends on the legacy <see cref="QueryScheduler"/>, which would
    /// start a second query processor), so the page resolves it optionally and shows its "unavailable" card instead. The
    /// invariant binds the day a host registers it.</para>
    /// </summary>
    public class SchedulerRegistryService : IDisposable
    {
        public const string StatusRunning = "running";
        public const string StatusStopped = "stopped";
        public const string StatusNotMonitored = "not monitored";

        /// <summary>The page's label beside a value this registry did not read from the service.</summary>
        public const string ConfiguredValueLabel = "default, not read from the service";

        private readonly ILogger<SchedulerRegistryService> _logger;
        private readonly QueryRegistry _queryRegistry;
        private readonly QueryScheduler _queryScheduler;
        private readonly AutoRefreshService? _autoRefresh;
        private readonly ScheduledTaskEngine? _taskEngine;
        private readonly AlertEvaluationService? _alertEngine;
        private readonly List<SchedulerServiceInfo> _services = new();
        private Timer _updateTimer;

        /// <summary>The three live services are OPTIONAL: a row whose service is not supplied is flagged, never
        /// shown as running. All three are DI singletons in every host that registers them, so capturing them here
        /// captures nothing created per circuit.</summary>
        public SchedulerRegistryService(
            ILogger<SchedulerRegistryService> logger,
            IConfiguration configuration,
            QueryRegistry queryRegistry,
            QueryScheduler queryScheduler,
            AutoRefreshService? autoRefresh = null,
            ScheduledTaskEngine? taskEngine = null,
            AlertEvaluationService? alertEngine = null)
        {
            _logger = logger;
            _queryRegistry = queryRegistry;
            _queryScheduler = queryScheduler;
            _autoRefresh = autoRefresh;
            _taskEngine = taskEngine;
            _alertEngine = alertEngine;

            DiscoverServices();
            _updateTimer = new Timer(UpdateMetrics, null, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        }

        private void DiscoverServices()
        {
            AddService(QuerySchedulerRow(_queryScheduler.GetGlobalMultiplier(), DateTime.UtcNow));

            foreach (var row in DescribeServices(_autoRefresh, _taskEngine, _alertEngine, DateTime.UtcNow))
                AddService(row);
        }

        /// <summary>The QueryScheduler row. The scheduler exposes no running or stopped state, so the status is not
        /// observed and the row never says "running". The multiplier is read from it (and re-read with the counts by
        /// UpdateMetrics); the row has no interval of its own.</summary>
        internal static SchedulerServiceInfo QuerySchedulerRow(double globalMultiplier, DateTime nowUtc) =>
            new()
            {
                Name = "QueryScheduler",
                Type = "query_scheduler",
                Status = StatusNotMonitored,   // QuerySchedulerRow: no running state to read
                Enabled = true,
                GlobalMultiplier = globalMultiplier,
                IntervalSeconds = null,
                IsConfiguredValue = false,
                LastUpdated = nowUtc
            };

        /// <summary>
        /// The five background rows, in page order. A service that is supplied is READ (its own IsRunning and interval);
        /// one that is not, or that exposes nothing to read, is a <see cref="NotObserved"/> row.
        /// </summary>
        internal static IReadOnlyList<SchedulerServiceInfo> DescribeServices(
            AutoRefreshService? autoRefresh,
            ScheduledTaskEngine? taskEngine,
            AlertEvaluationService? alertEngine,
            DateTime nowUtc)
        {
            return new[]
            {
                autoRefresh is null
                    ? NotObserved("AutoRefreshService", "timer", UserSettingsService.UserSettings.DefaultRefreshIntervalSeconds, nowUtc)
                    : Observed("AutoRefreshService", "timer", autoRefresh.IsRunning, autoRefresh.IntervalSeconds, nowUtc),

                // The engine exposes no task count, so the row shows none (it showed a fixed 12 until this lane).
                taskEngine is null
                    ? NotObserved("ScheduledTaskEngine", "cron", null, nowUtc)
                    : Observed("ScheduledTaskEngine", "cron", taskEngine.IsRunning, (int)taskEngine.LiveTickInterval.TotalSeconds, nowUtc),

                // 30: AlertEvaluationService's default AlertEvaluation:BaseTickSeconds (its constructor).
                alertEngine is null
                    ? NotObserved("AlertEvaluationService", "polling", 30, nowUtc)
                    : Observed("AlertEvaluationService", "polling", alertEngine.IsRunning, (int)alertEngine.LiveTickInterval.TotalSeconds, nowUtc),

                // 300: CacheEvictionService's fixed 5-minute loop (its constructor). It exposes no state to read.
                NotObserved("CacheEvictionService", "background", 300, nowUtc),

                // No interval: HealthCheckService has no timer of its own (the 60 s this row showed had no source).
                NotObserved("HealthCheckService", "background", null, nowUtc),
            };
        }

        /// <summary>A row read from the running service: its status is what the service says, never assumed.</summary>
        internal static SchedulerServiceInfo Observed(string name, string type, bool isRunning, int? intervalSeconds, DateTime nowUtc) =>
            new()
            {
                Name = name,
                Type = type,
                Status = isRunning ? StatusRunning : StatusStopped,
                Enabled = true,
                IntervalSeconds = intervalSeconds,
                IsConfiguredValue = false,
                LastUpdated = nowUtc
            };

        /// <summary>A row this registry could not read: flagged, so the page labels the value and shows no "running".</summary>
        internal static SchedulerServiceInfo NotObserved(string name, string type, int? configuredIntervalSeconds, DateTime nowUtc) =>
            new()
            {
                Name = name,
                Type = type,
                Status = StatusNotMonitored,
                Enabled = true,
                IntervalSeconds = configuredIntervalSeconds,
                IsConfiguredValue = true,
                LastUpdated = nowUtc
            };

        /// <summary>The page's badge class for a status: green only for an observed "running".</summary>
        internal static string BadgeClass(string status) => status switch
        {
            StatusRunning => "status-ok",
            StatusNotMonitored => "status-neutral",
            _ => "status-warn",
        };

        private void AddService(SchedulerServiceInfo info)
        {
            lock (_services)
            {
                var i = _services.FindIndex(s => s.Name == info.Name);
                if (i >= 0) _services[i] = info;
                else _services.Add(info);
            }
        }

        /// <summary>Re-reads the observed rows, so a page render shows the service's state now, not at discovery.</summary>
        private void RefreshObservedRows()
        {
            foreach (var row in DescribeServices(_autoRefresh, _taskEngine, _alertEngine, DateTime.UtcNow))
                if (!row.IsConfiguredValue) AddService(row);
        }

        private void UpdateMetrics(object? state)
        {
            try
            {
                var queryCount = _queryRegistry.GetAllQueries().Count;
                var groupCount = _queryRegistry.GetAllGroups().Count;
                var multiplier = _queryScheduler.GetGlobalMultiplier();
                var concurrencyLimit = _queryScheduler.GetCurrentConcurrencyLimit();

                lock (_services)
                {
                    var qs = _services.FirstOrDefault(s => s.Name == "QueryScheduler");
                    if (qs != null)
                    {
                        qs.QueryCount = queryCount;
                        qs.ActiveGroups = groupCount;
                        qs.GlobalMultiplier = multiplier;
                        qs.ConcurrencyLimit = concurrencyLimit;
                        qs.LastUpdated = DateTime.UtcNow;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to update scheduler metrics");
            }
        }

        public IReadOnlyList<SchedulerServiceInfo> GetAllServices()
        {
            RefreshObservedRows();
            lock (_services) { return _services.ToList().AsReadOnly(); }
        }

        public SchedulerServiceInfo? GetService(string name)
        {
            RefreshObservedRows();
            lock (_services) { return _services.FirstOrDefault(s => s.Name == name); }
        }

        public void Dispose() => _updateTimer?.Dispose();
    }

    public class SchedulerServiceInfo
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        /// <summary>Defaults to not monitored: a row nobody read must never say "running" (SchedulerRegistryService's invariant).</summary>
        [JsonPropertyName("status")] public string Status { get; set; } = SchedulerRegistryService.StatusNotMonitored;
        [JsonPropertyName("enabled")] public bool Enabled { get; set; }
        [JsonPropertyName("intervalSeconds")] public int? IntervalSeconds { get; set; }
        /// <summary>True when <see cref="IntervalSeconds"/> and <see cref="Status"/> were NOT read from the service: the page labels it.</summary>
        [JsonPropertyName("isConfiguredValue")] public bool IsConfiguredValue { get; set; }
        [JsonPropertyName("taskCount")] public int? TaskCount { get; set; }
        [JsonPropertyName("queryCount")] public int QueryCount { get; set; }
        [JsonPropertyName("activeGroups")] public int ActiveGroups { get; set; }
        [JsonPropertyName("globalMultiplier")] public double? GlobalMultiplier { get; set; }
        [JsonPropertyName("concurrencyLimit")] public int ConcurrencyLimit { get; set; }
        [JsonPropertyName("lastUpdated")] public DateTime LastUpdated { get; set; }
    }
}
