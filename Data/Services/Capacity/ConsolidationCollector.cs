/* In the name of God, the Merciful, the Compassionate */
/*
 * ConsolidationCollector — scheduled, opt-in telemetry sampler for the Premium
 * consolidation engine. Runs in BOTH the WPF app and the headless Windows service
 * (registered via AddSharedServices), so data accrues 24/7 once installed.
 *
 * Security umbrella (same as the rest of the app):
 *   - PREMIUM-GATED: collects only when the licensed consolidation model is present.
 *   - Persists to the SQLCipher-encrypted consolidation-history.db (DPAPI-wrapped key).
 *   - Reuses ServerConnectionManager connections + the metadata-ONLY probe (no query
 *     text / no plan XML ever read).
 *   - Start/stop and per-server toggles are AUDIT-LOGGED as security events.
 *   - Opt-in: ships OFF; an operator must explicitly Start it.
 */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Data.Services.Capacity;

/// <summary>What the collector knows about its own switch (K7b, W7-05, lane antigravity-waves-1-7-land). Unknown is NOT
/// Stopped: the settings read failed, so nobody knows whether collection is on.
/// Guard: ConsolidationCollectorConfigUnreadTests.</summary>
public enum ConsolidationCollectorState { Stopped, Running, Unknown }

[CollectorCadence("Consolidation telemetry sample", CostClass.Unmeasured, "Consolidation:CadenceMinutes", DefaultCadenceMinutes, CadenceUnit.Minutes,
    MeasureItem = "queue/collector-cadence-unmeasured-collectors.md",
    EffectiveMember = nameof(CadenceInterval),
    ConfiguredReader = nameof(ConfiguredCadenceInterval),
    Note = "Opt-in and Premium-licensed. A cadence saved on its page (consolidation-history.db) wins over the key. A sample reads CPU from the scheduler ring buffer (about the last 4 h) and cumulative plan-cache, Query Store (60 days) and file I/O figures, so a daily sample leaves most hours of CPU unseen.")]
public sealed class ConsolidationCollector : IDisposable, IDeferrableEngine
{
    private const string KeyGlobal = "global_enabled";
    private const string KeyCadence = "cadence_minutes";

    /// <summary>C3 (Adrian 2026-11-17, "Stricter"; CC1): the sampling cadence's default, daily (was hourly). Order: the
    /// cadence a user saved on the page (store key cadence_minutes, written only by <see cref="SetCadence"/>, which has no
    /// caller at 18fe9a50, so none exists in practice), then Consolidation:CadenceMinutes, then this. The key is clamped
    /// to <see cref="MinCadenceMinutes"/>..<see cref="MaxCadenceMinutes"/>; not a number reads as this.</summary>
    internal const int DefaultCadenceMinutes = 1440;
    internal const int MinCadenceMinutes = 5;
    internal const int MaxCadenceMinutes = 1440;
    private const int RetentionDays = 400;

    private readonly ILogger<ConsolidationCollector> _logger;
    private readonly ConsolidationAnalysisService _probe;
    private readonly ConsolidationHistoryStore _store;
    private readonly IConsolidationModelProvider _model;
    private readonly AuditLogService? _audit;

    private readonly System.Timers.Timer _timer;
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private DateTime _lastPurgeUtc = DateTime.MinValue;

    public bool IsEnabled { get; private set; }
    public int CadenceMinutes { get; private set; } = DefaultCadenceMinutes;
    public DateTime? LastRunUtc { get; private set; }
    public int LastSampleCount { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>The words of the failed settings read (K7b, W7-05). A page shows <see cref="StateNote"/>.</summary>
    public const string ConfigUnreadText = "could not read the consolidation settings";

    /// <summary>The sentence a page shows in place of "Stopped" while <see cref="ConfigCouldNotRead"/> holds.</summary>
    public const string ConfigUnreadNote =
        "SQLTriage " + ConfigUnreadText + ", so whether collection is on is unknown. It reads them again at the next sample.";

    /// <summary>
    /// INVARIANT (K7b, W7-05): a settings read that FAILED is never shown as "Stopped". True while the last read of the
    /// collector's own settings (store keys global_enabled and cadence_minutes) failed: <see cref="IsEnabled"/> is then
    /// false because it is unknown, not because an operator stopped it. Every tick reads them again
    /// (<see cref="RetryConfigRead"/>); Start and Stop clear it, because the operator has then said which it is.
    /// Guard: ConsolidationCollectorConfigUnreadTests.
    /// </summary>
    public bool ConfigCouldNotRead { get; private set; }

    /// <summary>Running, Stopped, or Unknown when the settings could not be read. A page shows this, never IsEnabled alone.</summary>
    public ConsolidationCollectorState State =>
        ConfigCouldNotRead ? ConsolidationCollectorState.Unknown
        : IsEnabled ? ConsolidationCollectorState.Running
        : ConsolidationCollectorState.Stopped;

    /// <summary><see cref="ConfigUnreadNote"/> while the state is Unknown; <see cref="ServerFlagsUnreadNote"/> while the
    /// last tick could not read the per-server switches; else null.</summary>
    public string? StateNote => ConfigCouldNotRead ? ConfigUnreadNote
        : ServerFlagsCouldNotRead ? ServerFlagsUnreadNote
        : null;

    /// <summary>The words of a failed read of the per-server switches (ruling T3-R3). The tick logs them.</summary>
    public const string ServerFlagsUnreadText = "could not read which servers are switched on";

    /// <summary>The sentence a page shows (through <see cref="StateNote"/>) while <see cref="ServerFlagsCouldNotRead"/> holds.</summary>
    public const string ServerFlagsUnreadNote =
        "At the last sample SQLTriage " + ServerFlagsUnreadText + ", so it sampled no server. It reads them again at the next sample.";

    /// <summary>True while the newest tick that got as far as the per-server switches could not read them: that tick
    /// sampled no server (T3-R3). The next tick reads them again and clears it; so does a Retry on the page whose read
    /// of the switches works (<see cref="RetryConfigRead"/>, T3-R11). <see cref="Stop"/> clears it too (A3 gate MUT-07):
    /// a stopped collector reads no switches, so the note of an old failed read must not stand on it; Start's immediate
    /// tick reads them again. Guard: ConsolidationCollectorConfigUnreadTests.</summary>
    public bool ServerFlagsCouldNotRead { get; private set; }

    /// <summary>
    /// INVARIANT (K7b, W7-05, ruling T3-R3, lane antigravity-waves-1-7-land): <b>an unreadable switch store is never
    /// read as "on".</b> THE ONE rule for a server's switch, called by the tick and by <see cref="IsServerEnabled"/>:
    /// read and listed gives its flag; read and not listed gives true (the default is on); a read that FAILED gives
    /// false, so the server is skipped until the switches can be read. Guard: A2Tail3SiteTests.
    /// </summary>
    internal static bool ServerIsOn(HistoryRead<Dictionary<string, bool>> flags, string serverName) =>
        !flags.CouldNotRead && (!flags.Value.TryGetValue(serverName, out var enabled) || enabled);

    /// <summary>Premium gate — the collector is dormant unless the licensed model is present.</summary>
    public bool IsLicensed => _model.IsUnlocked;

    public event EventHandler? StateChanged;

    public ConsolidationCollector(
        ILogger<ConsolidationCollector> logger,
        ConsolidationAnalysisService probe,
        ConsolidationHistoryStore store,
        IConsolidationModelProvider model,
        AuditLogService? audit = null,
        AlertDefinitionService? alertDefinitions = null,
        IConfiguration? configuration = null)
    {
        _logger = logger;
        _alertDefinitions = alertDefinitions;
        _probe = probe;
        _store = store;
        _model = model;
        _audit = audit;
        _configuration = configuration;

        // W7-05: a failed read leaves the state Unknown (never Stopped) and the cadence at the configured one.
        CadenceMinutes = ConfiguredCadenceMinutes(configuration);
        ReadConfig();

        _timer = new System.Timers.Timer(TimeSpan.FromMinutes(CadenceMinutes).TotalMilliseconds);
        _timer.Elapsed += (_, _) => _ = TickAsync(CancellationToken.None);
        _timer.AutoReset = true;
        _timer.Start();

        if (ConfigCouldNotRead)
            _logger.LogWarning("[Consolidation] collector {Problem}: its state is unknown until the next sample reads them (cadence={Cadence}m).", ConfigUnreadText, CadenceMinutes);
        _logger.LogInformation("[Consolidation] collector ready (enabled={Enabled}, cadence={Cadence}m).", IsEnabled, CadenceMinutes);
        // If it was left enabled across restarts, take a sample shortly after boot.
        if (IsEnabled) _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(20)); await TickAsync(CancellationToken.None); });
    }

    private readonly IConfiguration? _configuration;

    /// <summary>Reads the collector's own settings from the store. A failed read of either key changes nothing but the
    /// flag (W7-05): false is returned and <see cref="ConfigCouldNotRead"/> is set.</summary>
    private bool ReadConfig()
    {
        var global = _store.GetConfig(KeyGlobal);
        var cadence = _store.GetConfig(KeyCadence);
        if (global.CouldNotRead || cadence.CouldNotRead)
        {
            ConfigCouldNotRead = true;
            return false;
        }
        IsEnabled = global.Value == "1";
        CadenceMinutes = int.TryParse(cadence.Value, out var c) && c > 0 ? c : ConfiguredCadenceMinutes(_configuration);
        ConfigCouldNotRead = false;
        return true;
    }

    /// <summary>W7-05: reads the settings again when the last read failed, and returns the state after it. A tick calls
    /// it while the settings are unread; the page's Retry button calls it. Ruling T3-R11: it also reads the per-server
    /// switches again while <see cref="ServerFlagsCouldNotRead"/> holds, and clears that flag when the read works, so
    /// Retry answers both sentences of <see cref="StateNote"/>. Nothing happens while both are known.
    /// Guards: ConsolidationCollectorConfigUnreadTests, A2Tail3SiteTests.</summary>
    public ConsolidationCollectorState RetryConfigRead()
    {
        var changed = false;
        if (ConfigCouldNotRead && ReadConfig())
        {
            _timer.Interval = TimeSpan.FromMinutes(CadenceMinutes).TotalMilliseconds;
            _logger.LogInformation("[Consolidation] settings read again (enabled={Enabled}, cadence={Cadence}m).", IsEnabled, CadenceMinutes);
            changed = true;
        }
        if (ServerFlagsCouldNotRead && !_store.GetServerCollectionFlags().CouldNotRead)
        {
            ServerFlagsCouldNotRead = false;
            changed = true;
        }
        if (changed) Raise();
        return State;
    }

    // ── Control surface (audit-logged) ───────────────────────────────────────

    public void Start(string actor)
    {
        ConfigCouldNotRead = false;   // the operator has said which it is
        IsEnabled = true;
        _store.SetConfig(KeyGlobal, "1");
        Audit($"Consolidation telemetry collection STARTED by {actor}", AuditSeverity.Info, actor, "Start");
        _logger.LogInformation("[Consolidation] collection started by {Actor}.", actor);
        Raise();
        _ = TickAsync(CancellationToken.None); // immediate first sample
    }

    public void Stop(string actor)
    {
        ConfigCouldNotRead = false;   // the operator has said which it is
        ServerFlagsCouldNotRead = false;   // a stopped collector reads no switches
        IsEnabled = false;
        _store.SetConfig(KeyGlobal, "0");
        Audit($"Consolidation telemetry collection STOPPED by {actor}", AuditSeverity.Warning, actor, "Stop");
        _logger.LogInformation("[Consolidation] collection stopped by {Actor}.", actor);
        Raise();
    }

    /// <summary>CC1: Consolidation:CadenceMinutes, clamped to 5..1440; absent or not a number reads as the default.</summary>
    internal static int ConfiguredCadenceMinutes(IConfiguration? configuration) =>
        Math.Clamp(ConfigInt.Read(configuration, "Consolidation:CadenceMinutes", DefaultCadenceMinutes), MinCadenceMinutes, MaxCadenceMinutes);

    /// <summary>Consolidation:CadenceMinutes as a TimeSpan, clamped (the collection report's static reader, gate G-3). A
    /// cadence saved on the page wins over it in a running collector; the command line cannot see that one.</summary>
    internal static TimeSpan ConfiguredCadenceInterval(IConfiguration? configuration) =>
        TimeSpan.FromMinutes(ConfiguredCadenceMinutes(configuration));

    /// <summary>The running cadence as a TimeSpan (the collection report's effective value).</summary>
    public TimeSpan CadenceInterval => TimeSpan.FromMinutes(CadenceMinutes);

    /// <summary>The cadence as a person reads it: "daily", "every 6 h", "every 45 min". The page and the service list show it.</summary>
    public static string DescribeCadence(int minutes) =>
        minutes == 1440 ? "daily"
        : minutes % 60 == 0 ? $"every {minutes / 60} h"
        : $"every {minutes} min";

    /// <summary><see cref="DescribeCadence"/> of the running cadence.</summary>
    public string CadenceText => DescribeCadence(CadenceMinutes);

    public void SetCadence(int minutes, string actor)
    {
        CadenceMinutes = Math.Clamp(minutes, MinCadenceMinutes, MaxCadenceMinutes);
        _store.SetConfig(KeyCadence, CadenceMinutes.ToString());
        _timer.Interval = TimeSpan.FromMinutes(CadenceMinutes).TotalMilliseconds;
        Audit($"Consolidation collection cadence set to {CadenceMinutes}m by {actor}", AuditSeverity.Info, actor, "SetCadence");
        Raise();
    }

    /// <summary>One server's switch through <see cref="ServerIsOn"/>: on by default, and OFF when the switches could not
    /// be read (T3-R3; it used to answer "on" for a store it could not read).</summary>
    public bool IsServerEnabled(string serverName)
        => ServerIsOn(_store.GetServerCollectionFlags(), serverName);

    /// <summary>The per-server switches in ONE read, with the could-not-read flag (K7b, W7-05): a page that lists the
    /// servers reads this once and shows <c>NoteText</c> when the read failed, so "off" from
    /// <see cref="IsServerEnabled"/> is never shown as an operator's choice.</summary>
    public HistoryRead<Dictionary<string, bool>> GetServerFlags() => _store.GetServerCollectionFlags();

    public void SetServerEnabled(string serverName, bool enabled, string actor)
    {
        _store.SetServerCollection(serverName, enabled);
        Audit($"Consolidation collection for '{serverName}' {(enabled ? "ENABLED" : "DISABLED")} by {actor}",
            AuditSeverity.Info, actor, enabled ? "EnableServer" : "DisableServer");
        Raise();
    }

    public HistoryRead<List<ServerSampleSummary>> GetSummaries() => _store.GetServerSummaries();

    public Task RunOnceAsync(CancellationToken ct = default) => TickAsync(ct);

    /// <summary>No-op accessor used at startup to force singleton instantiation (timer start).</summary>
    // INV-N1 (lane service-first-U3): off in a community build until "Watch my servers and pop up alerts" is on.
    // Read on every tick, so the switch takes effect without a restart. Guards: CommunityCollectorsOffTests,
    // NotifyPolicyCensusTests (item 7) and CommunityBackgroundQueryCensusTests.
    private readonly AlertDefinitionService? _alertDefinitions;

    /// <summary>Test seam (the house pattern): production never sets it.</summary>
    internal bool? CommunityBuildForTests { get; set; }
    private bool IsCommunity => CommunityBuildForTests ?? BuildModules.Community;

    /// <summary>The gate this service's tick consults first (AlertEngineGate.MayRun), re-read every time.</summary>
    internal bool MayRunNow => AlertEngineGate.MayRun(this, IsCommunity, _alertDefinitions);

    /// <summary>Lane desktop-defers-to-service (F5), called by AlertEngineGate when this window's decision flips. Nothing to do: it keeps no per-run memory that goes stale while it stands by (its samples go to the shared consolidation-history.db).
    /// Guard: DesktopDefersCensusTests.EveryTwinType_implementsIDeferrableEngine.</summary>
    public void OnDeferred() { /* nothing to do */ }

    /// <inheritdoc cref="OnDeferred"/>
    public void OnResumed() { /* nothing to do */ }

    /// <summary>S2-1: this engine's own base tick (IDeferrableEngine.LiveTickInterval).</summary>
    public TimeSpan LiveTickInterval => TimeSpan.FromMinutes(CadenceMinutes);

    private void AnnounceGateIfClosed()
    {
        AlertEngineGate.AnnounceIfClosed(_logger, "Consolidation collector", AlertEngineGate.Gate(this, IsCommunity, _alertDefinitions));   // F6: the line names the reason
    }

    public void EnsureStarted() => AnnounceGateIfClosed();

    // ── The tick ─────────────────────────────────────────────────────────────

    private async Task TickAsync(CancellationToken ct)
    {
        if (!MayRunNow) return;   // INV-N1: off until "Watch my servers" is on
        if (ConfigCouldNotRead) RetryConfigRead();   // W7-05: an unread switch is read again on every tick (a local store read)
        if (!IsEnabled) return;
        if (!_model.IsUnlocked)
        {
            _logger.LogDebug("[Consolidation] tick skipped — Premium model not licensed.");
            return;
        }
        HostRole.StampLiveTick(this);   // S2-1: this twin is live in this process (DesktopDefersCensusTests.EveryTwinType_stampsItsLiveTickAfterItsGate)
        if (!await _tickGate.WaitAsync(0, ct)) return; // a previous tick is still running

        try
        {
            // T3-R3: the switches are read ONCE per tick. A read that failed samples no server this tick (an unreadable
            // switch is never "on"), logs ONE Warning for the tick, and sets the note the page shows (StateNote).
            var flagsRead = _store.GetServerCollectionFlags();
            ServerFlagsCouldNotRead = flagsRead.CouldNotRead;
            if (flagsRead.CouldNotRead)
            {
                _logger.LogWarning("[Consolidation] collector {Problem}: no server is sampled this tick; the next tick reads them again.", ServerFlagsUnreadText);
                return;
            }
            var servers = await _probe.ProbeEstateAsync(ct);
            var now = DateTime.UtcNow;

            var samples = servers
                .Where(s => ServerIsOn(flagsRead, s.ServerName)) // per-server default ON; never on for an unread store
                .Select(s => new ConsolidationSample
                {
                    ServerName = s.ServerName,
                    RecordedUtc = now,
                    Cores = s.Cores,
                    SnapCpuPct = s.AvgCpuPercent,
                    QsCpuCoresMean = s.QsCpuCoresMean,
                    QsCpuCoresP95 = s.QsCpuCoresP95,
                    QsWindowHours = s.QsWindowHours,
                    WorkerCpuCores = s.PlanCacheWorkerCores,
                    LogicalReadsPerSec = s.LogicalReadsPerSec,
                    PhysicalReadsPerSec = s.PhysicalReadsPerSec,
                    DailyIops = s.DailyTotalIops,
                })
                .ToList();

            if (samples.Count > 0)
                await _store.SaveSamplesAsync(samples, ct);

            // Daily retention sweep.
            if ((now - _lastPurgeUtc).TotalHours >= 24)
            {
                _store.PurgeOlderThan(RetentionDays);
                _lastPurgeUtc = now;
            }

            LastRunUtc = now;
            LastSampleCount = samples.Count;
            LastError = null;
            _logger.LogInformation("[Consolidation] sampled {Count} server(s).", samples.Count);
        }
        // K5: a cancelled tick is not a failed one. LastError keeps what it held; the next tick samples again.
        catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); }
        catch (Exception ex)
        {
            LastError = SafeErrorText.ForSharedStore(ex, _logger);
            _logger.LogWarning(ex, "[Consolidation] collection tick failed");
        }
        finally
        {
            _tickGate.Release();
            Raise();
        }
    }

    private void Audit(string message, AuditSeverity sev, string actor, string action)
    {
        try
        {
            _audit?.LogSecurityEvent(message, sev, new Dictionary<string, string>
            {
                ["User"] = actor,
                ["Action"] = action,
                ["Feature"] = "ConsolidationCollector",
            });
        }
        catch (Exception ex) { _logger.LogDebug(ex, "[Consolidation] audit log failed"); }
    }

    private void Raise() => StateChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        _timer.Stop();
        _timer.Dispose();
        _tickGate.Dispose();
    }
}
