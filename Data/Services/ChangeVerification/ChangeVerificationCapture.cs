/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLTriage.Data.Services.GuardedCapture;
using SQLTriage.Data.Services.QueryContext;

namespace SQLTriage.Data.Services.ChangeVerification;

/// <summary>What one capture's window gave the metrics: two PainNow samples, the counters every interval, and the stored
/// SERVER times every server-side window is bounded by (I5). <see cref="AppliedServerUtc"/> is null for a Before capture;
/// <see cref="AppliedAppUtc"/> (the DBA's time on the app clock) is carried for the report only and bounds nothing.</summary>
public sealed record CaptureContext(
    StoredPlan Plan, CaptureKind Kind, CaptureMetrics? Baseline, DateTime? BaselineSqlServerStart, DateTime? AppliedServerUtc, DateTime? AppliedAppUtc,
    SQLTriage.Data.Services.PainNowSnapshot First, SQLTriage.Data.Services.PainNowSnapshot Last, IReadOnlyList<CounterRead> Counters,
    IChangeVerificationSource Source)
{
    /// <summary>Lane change-plan-4 (R4): the saved connection's two opt-ins, read by the runner from the connection
    /// <c>ChangePlanService.ConnectionFor</c> returns. Carried for the metrics; the guarded readers check the connection
    /// itself at their own entry (I1), so these flags are not the gate.</summary>
    public bool ProfileData { get; init; }
    public bool XeCapture { get; init; }

    /// <summary>Lane change-plan-4 stage B1b: the opt-in data profiler of this check (null = none wired, e.g. a test), reached
    /// ONLY through the <see cref="IDataProfiler"/> seam by <see cref="ProfilingMetric"/>. It checks the opt-in itself.</summary>
    public IDataProfiler? Profiler { get; init; }

    public DateTime ServerStart => First.SampledUtc;
    public DateTime ServerEnd => Last.SampledUtc;

    /// <summary>R4: the window Query Store is read over. Before = the 24 h before it; a check = from the change (server
    /// time) to the end of this capture. Both ends are STORED SERVER times, never the app clock (mutation m7).</summary>
    public (DateTime From, DateTime To) QueryStoreWindow => Kind == CaptureKind.Before
        ? (ServerStart.AddHours(-24), ServerStart)
        : (AppliedServerUtc!.Value, ServerEnd);

    /// <summary>R12: the window event counts (autogrowth) are taken over: this capture's OWN sampling window, the Before
    /// capture included, in stored server time (mutation m8).</summary>
    public (DateTime From, DateTime To) EventWindow => (ServerStart, ServerEnd);

    /// <summary>Stage B3: the window backups are read over. Backups are rare, so NOT the two-minute event window: Before =
    /// every backup that finished before this capture started (no lower bound); a check = from the change (server time) to
    /// the end of this capture. Stored server times only.</summary>
    public (DateTime? From, DateTime To) BackupWindow => Kind == CaptureKind.Before
        ? (From: null, To: ServerStart)
        : (From: AppliedServerUtc!.Value, To: ServerEnd);
}

/// <summary>THE METRIC SEAM (brief R11): one metric group. Stage 4 adds a group to <see cref="ChangeVerificationCapture.Metrics"/>
/// without editing the runner. ONE exception (lane change-plan-4, H1): a capture that must LIVE inside the window (the guarded
/// Extended Events session) cannot be a metric, because metrics run after the window; it is the optional
/// <see cref="IWindowedCapture"/> hook of <see cref="ChangeVerificationCapture.RunAsync"/>.</summary>
public interface IChangeVerificationMetric
{
    Task MeasureAsync(CaptureContext ctx, CaptureMetrics into, CancellationToken ct);
}

/// <summary>
/// One capture (brief R4): a <see cref="WindowSeconds"/> window. PainNowSampler.SampleForChangeCheckAsync (server UTC,
/// start time, waits and tempdb waiters only; no input buffer, census ChangeCheckSampleNoTextCensusTests) at its start and
/// end; the counters reader every <see cref="IntervalSeconds"/>; then each metric group. Nothing here writes to the server.
/// </summary>
public static class ChangeVerificationCapture
{
    public const int WindowSeconds = 120;
    public const int IntervalSeconds = 10;

    public static readonly IReadOnlyList<IChangeVerificationMetric> Metrics = new IChangeVerificationMetric[]
    {
        new WaitsMetric(), new TempdbMetric(), new CountersMetric(), new QueryStoreMetric(), new AutogrowthMetric(),
        new BackupMetric(), new DiskHeadroomMetric(), new ProfilingMetric(),
    };

    public sealed record Result(CaptureMetrics Metrics, DateTime ServerStart, DateTime ServerEnd, DateTime? SqlServerStartTime);

    /// <summary>One capture. <paramref name="windowed"/> (lane change-plan-4, H1) is the optional windowed capture: started
    /// after the first PainNow sample, told of every counters interval after the first (the guard's re-read rides this
    /// loop), measured after the last sample (it reads, then stops, then drops, in its own finally), and disposed in this
    /// method's finally whatever happened, so a failed or cancelled window still removes what it created.</summary>
    public static async Task<Result> RunAsync(IChangeVerificationSource source, StoredPlan plan, CaptureKind kind, CaptureRow? baseline,
        DateTime? appliedServerUtc, DateTime? appliedAppUtc, CancellationToken ct, int windowSeconds = WindowSeconds, int intervalSeconds = IntervalSeconds,
        IWindowedCapture? windowed = null, bool profileData = false, bool xeCapture = false, IDataProfiler? profiler = null)
    {
        try
        {
            var first = await source.SampleAsync(ct).ConfigureAwait(false);
            if (windowed is not null) await windowed.StartAsync(plan, kind, baseline?.Metrics, ct).ConfigureAwait(false);
            var counters = new List<CounterRead>();
            var steps = Math.Max(1, windowSeconds / Math.Max(1, intervalSeconds));
            for (int i = 0; i <= steps; i++)
            {
                counters.Add(await source.ReadCountersAsync(ct).ConfigureAwait(false));
                if (i > 0 && windowed is not null) await windowed.IntervalAsync(ct).ConfigureAwait(false);
                if (i < steps) await source.DelayAsync(TimeSpan.FromSeconds(intervalSeconds), ct).ConfigureAwait(false);
            }
            var last = await source.SampleAsync(ct).ConfigureAwait(false);
            var ctx = new CaptureContext(plan, kind, baseline?.Metrics, baseline?.SqlServerStartTime, appliedServerUtc, appliedAppUtc, first, last, counters, source)
            {
                ProfileData = profileData, XeCapture = xeCapture, Profiler = profiler,
            };
            var (qsFrom, qsTo) = ctx.QueryStoreWindow;
            var (evFrom, evTo) = ctx.EventWindow;
            var (bkFrom, bkTo) = ctx.BackupWindow;
            var metrics = new CaptureMetrics
            {
                QueryStoreFromServerUtc = qsFrom, QueryStoreToServerUtc = qsTo, EventFromServerUtc = evFrom, EventToServerUtc = evTo,
                BackupFromServerUtc = bkFrom, BackupToServerUtc = bkTo,
            };
            if (windowed is not null) await windowed.StopAndMeasureAsync(metrics, ct).ConfigureAwait(false);
            foreach (var m in Metrics) await m.MeasureAsync(ctx, metrics, ct).ConfigureAwait(false);
            return new Result(metrics, ctx.ServerStart, ctx.ServerEnd, first.SqlServerStartTime);
        }
        finally
        {
            if (windowed is not null) await windowed.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>True when the server restarted between the baseline and this capture: cache-based metrics are then "not
    /// comparable" (R4).</summary>
    internal static bool Restarted(CaptureContext ctx, DateTime? baselineStart) =>
        ctx.Kind != CaptureKind.Before && baselineStart is { } b && ctx.First.SqlServerStartTime is { } s && b != s;
}

/// <summary>
/// Lane change-plan-4 stage B1b (R6, critic H1): opt-in data profiling, a metric group like the rest, so it runs AFTER the
/// window with its own budget. It only forwards to the <see cref="IDataProfiler"/> seam (in GuardedCapture, outside this
/// read-only namespace), which checks the ProfileData opt-in, the load guard and the caps at its own entry. No profiler wired
/// = no reading at all, so the report shows "not measured: this check did not read it", never 0.
/// </summary>
internal sealed class ProfilingMetric : IChangeVerificationMetric
{
    public Task MeasureAsync(CaptureContext ctx, CaptureMetrics into, CancellationToken ct) =>
        ctx.Profiler is { } p ? p.MeasureAsync(ctx.Plan, ctx.Kind, ctx.Baseline, into, ct) : Task.CompletedTask;
}

/// <summary>Wait time per wait type, ms per second over the window, benign waits excluded (WaitCategoryClassifier). The
/// Before capture freezes its top 10; every check reads those same types.</summary>
internal sealed class WaitsMetric : IChangeVerificationMetric
{
    public const int Top = 10;

    public Task MeasureAsync(CaptureContext ctx, CaptureMetrics into, CancellationToken ct)
    {
        if (!ctx.First.Has(SQLTriage.Data.Services.PainNowSampler.Sections.Waits) || !ctx.Last.Has(SQLTriage.Data.Services.PainNowSampler.Sections.Waits))
        {
            into.Readings.Add(MetricReading.Missing(MetricFamily.WaitMsPerSec, ChangeVerificationText.SectionUnavailable));
            into.Readings.Add(MetricReading.Missing(MetricFamily.PagelatchMsPerSec, ChangeVerificationText.SectionUnavailable));
            return Task.CompletedTask;
        }
        var seconds = (ctx.ServerEnd - ctx.ServerStart).TotalSeconds;
        var a = ctx.First.Waits.ToDictionary(w => w.WaitType, w => w.WaitMs, StringComparer.OrdinalIgnoreCase);
        var deltas = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in ctx.Last.Waits)
            deltas[w.WaitType] = w.WaitMs - (a.TryGetValue(w.WaitType, out var v) ? v : 0);
        if (seconds <= 0 || deltas.Values.Any(d => d < 0))
        {
            into.Readings.Add(MetricReading.Missing(MetricFamily.WaitMsPerSec, ChangeVerificationText.ReadFailed));
            into.Readings.Add(MetricReading.Missing(MetricFamily.PagelatchMsPerSec, ChangeVerificationText.ReadFailed));
            return Task.CompletedTask;
        }
        double Rate(string type) => deltas.TryGetValue(type, out var d) ? d / seconds : 0;

        var types = ctx.Kind == CaptureKind.Before
            ? deltas.Where(kv => !WaitCategoryClassifier.BenignWaitTypes.Contains(kv.Key) && kv.Value > 0)
                    .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(Top).Select(kv => kv.Key).ToList()
            : ctx.Baseline?.FrozenWaitTypes ?? new List<string>();
        if (ctx.Kind == CaptureKind.Before) into.FrozenWaitTypes.AddRange(types);
        foreach (var t in types) into.Readings.Add(MetricReading.Of(MetricFamily.WaitMsPerSec, Rate(t), obj: t));
        into.Readings.Add(MetricReading.Of(MetricFamily.PagelatchMsPerSec,
            deltas.Where(kv => kv.Key.StartsWith("PAGELATCH_", StringComparison.OrdinalIgnoreCase)).Sum(kv => kv.Value) / seconds));
        return Task.CompletedTask;
    }
}

/// <summary>tempdb PAGELATCH waiting tasks on database 2: the two point samples, average and highest.</summary>
internal sealed class TempdbMetric : IChangeVerificationMetric
{
    public Task MeasureAsync(CaptureContext ctx, CaptureMetrics into, CancellationToken ct)
    {
        if (ctx.First.Tempdb is not { } a || ctx.Last.Tempdb is not { } b)
        {
            into.Readings.Add(MetricReading.Missing(MetricFamily.TempdbWaitersAvg, ChangeVerificationText.SectionUnavailable));
            into.Readings.Add(MetricReading.Missing(MetricFamily.TempdbWaitersMax, ChangeVerificationText.SectionUnavailable));
            return Task.CompletedTask;
        }
        into.Readings.Add(MetricReading.Of(MetricFamily.TempdbWaitersAvg, (a.Tasks + b.Tasks) / 2.0));
        into.Readings.Add(MetricReading.Of(MetricFamily.TempdbWaitersMax, Math.Max(a.Tasks, b.Tasks)));
        return Task.CompletedTask;
    }
}

/// <summary>The counters reader's values, averaged over the window's reads. PLE and the plan cache are "not comparable"
/// across a SQL Server restart (R4).</summary>
internal sealed class CountersMetric : IChangeVerificationMetric
{
    private static readonly (MetricFamily Family, Func<CounterRead, double?> Get)[] Columns =
    {
        (MetricFamily.PageLifeExpectancy, c => c.PleSeconds),
        (MetricFamily.AvailableOsMemoryMb, c => c.AvailableOsMemoryMb),
        (MetricFamily.MemoryGrantsPending, c => c.GrantsPending),
        (MetricFamily.PlanCacheMb, c => c.PlanCacheMb),
        (MetricFamily.SingleUsePlans, c => c.SingleUsePlans),
        (MetricFamily.SingleUsePlansMb, c => c.SingleUsePlansMb),
        (MetricFamily.VersionStoreMb, c => c.VersionStoreMb),
    };

    public Task MeasureAsync(CaptureContext ctx, CaptureMetrics into, CancellationToken ct)
    {
        var ok = ctx.Counters.Where(c => c.State is null).ToList();
        var failure = ctx.Counters.FirstOrDefault(c => c.State is not null)?.State ?? ChangeVerificationText.ReadFailed;
        var restarted = ChangeVerificationCapture.Restarted(ctx, ctx.BaselineSqlServerStart);
        foreach (var (family, get) in Columns)
        {
            var values = ok.Select(get).Where(v => v.HasValue).Select(v => v!.Value).ToList();
            if (values.Count == 0) into.Readings.Add(MetricReading.Missing(family, failure));
            else if (restarted && ChangeVerificationRules.For(family).CacheBased) into.Readings.Add(MetricReading.Missing(family, ChangeVerificationText.Restarted));
            else into.Readings.Add(MetricReading.Of(family, values.Average()));
        }
        return Task.CompletedTask;
    }
}

/// <summary>
/// Query Store per frozen hash (R5, C8, C9). The Before capture reads each step database's top 20 statements by total
/// elapsed time from the plan cache ONCE and freezes them; numbers come ONLY from QueryStoreRuntimeStatsReader.ReadAsync,
/// read once per database for all hashes. Before = the 24 h before it; a check uses ONLY intervals whose start_time is at
/// or after the change (server time).
/// </summary>
internal sealed class QueryStoreMetric : IChangeVerificationMetric
{
    public async Task MeasureAsync(CaptureContext ctx, CaptureMetrics into, CancellationToken ct)
    {
        List<FrozenQuery> frozen;
        if (ctx.Kind == CaptureKind.Before)
        {
            frozen = new List<FrozenQuery>();
            var dbs = ctx.Plan.Steps.Select(s => s.Database).Where(d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (dbs.Count == 0) return;
            var ids = await ctx.Source.ReadDatabaseIdsAsync(ct).ConfigureAwait(false);
            foreach (var db in dbs)
            {
                if (ids.State is { } idState) { AddMissing(into, db!, null, idState); continue; }
                if (!ids.Ids.TryGetValue(db!, out var id)) { AddMissing(into, db!, null, ChangeVerificationText.DatabaseNotFound); continue; }
                var hashes = await ctx.Source.ReadTopHashesAsync(id, ct).ConfigureAwait(false);
                if (hashes.State is { } hs) { AddMissing(into, db!, null, hs); continue; }
                frozen.AddRange(FreezeHashes(hashes.Hashes).Select(h => new FrozenQuery(db!, id, h)));
            }
            into.FrozenQueries.AddRange(frozen);
        }
        else frozen = ctx.Baseline?.FrozenQueries ?? new List<FrozenQuery>();
        if (frozen.Count == 0) return;

        var (from, to) = ctx.QueryStoreWindow;
        var window = new QueryStoreTrendWindow(new DateTimeOffset(from, TimeSpan.Zero), new DateTimeOffset(to, TimeSpan.Zero));
        var result = await ctx.Source.ReadQueryStoreAsync(window, frozen.Select(q => (q.DbId, q.QueryHash)).ToList(), ct).ConfigureAwait(false);
        foreach (var byDb in frozen.GroupBy(q => q.DbId))
        {
            var dbTrend = result.Databases.FirstOrDefault(d => d.DbId == byDb.Key);
            var name = byDb.First().Database;
            if (dbTrend is null || !dbTrend.IsRead)
            {
                var state = dbTrend is null ? ChangeVerificationText.ReadFailed : ChangeVerificationText.QueryStoreState(dbTrend.State);
                foreach (var q in byDb) AddMissing(into, name, q.QueryHash, state);
                continue;
            }
            // C9: only intervals wholly after the change; none at all in this database yet = the named state with the
            // interval length, so a 60-minute interval at the 1-hour check reads as "not yet", never as zero.
            bool Counts(QueryStoreInterval i) => ctx.Kind == CaptureKind.Before || i.StartUtc.UtcDateTime >= from;
            var anyAfter = dbTrend.Queries.Values.Any(t => t.Intervals.Any(Counts));
            foreach (var q in byDb)
            {
                var iv = dbTrend.Queries.TryGetValue(q.QueryHash, out var t) ? t.Intervals.Where(Counts).ToList() : new List<QueryStoreInterval>();
                long execs = iv.Sum(i => i.Executions);
                if (execs == 0)
                {
                    AddMissing(into, name, q.QueryHash, ctx.Kind != CaptureKind.Before && !anyAfter
                        ? ChangeVerificationText.NoIntervalYet(dbTrend.IntervalMinutes)
                        : ChangeVerificationText.QueryNotInStore);
                    continue;
                }
                into.Readings.Add(MetricReading.Of(MetricFamily.QsAvgDurationMs, iv.Sum(i => i.TotalDurationMs) / execs, name, q.QueryHash, execs));
                into.Readings.Add(MetricReading.Of(MetricFamily.QsAvgCpuMs, iv.Sum(i => i.TotalCpuMs) / execs, name, q.QueryHash, execs));
            }
        }
    }

    /// <summary>F2: the hashes a Before capture freezes: distinct, at most <see cref="SqlChangeVerificationSource.TopHashes"/>,
    /// never NULL, empty or all zeros (0x0000000000000000 was frozen on OLD2017 2026-10-20: it is no statement).</summary>
    public static IReadOnlyList<string> FreezeHashes(IEnumerable<string?> hashes) =>
        hashes.Where(h => !string.IsNullOrWhiteSpace(h)
                          && (h!.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? h[2..] : h).Trim('0').Length > 0)
              .Select(h => h!).Distinct(StringComparer.OrdinalIgnoreCase).Take(SqlChangeVerificationSource.TopHashes).ToList();

    private static void AddMissing(CaptureMetrics into, string db, string? hash, string state)
    {
        into.Readings.Add(MetricReading.Missing(MetricFamily.QsAvgDurationMs, state, db, hash));
        into.Readings.Add(MetricReading.Missing(MetricFamily.QsAvgCpuMs, state, db, hash));
    }
}

/// <summary>
/// Autogrowth events per hour, per database and file, from the default trace over the capture's own window (R12, R5).
/// When the oldest event the trace still holds is later than the window's start, the whole metric is the named state
/// "the default trace no longer covers this window" (C7), never a smaller count.
/// </summary>
internal sealed class AutogrowthMetric : IChangeVerificationMetric
{
    public async Task MeasureAsync(CaptureContext ctx, CaptureMetrics into, CancellationToken ct)
    {
        var (from, to) = ctx.EventWindow;
        var read = await ctx.Source.ReadAutogrowthAsync(from, to, ct).ConfigureAwait(false);
        if (read.State is { } s) { into.Readings.Add(MetricReading.Missing(MetricFamily.AutogrowthPerHour, s)); return; }
        if (read.OldestServerUtc is { } oldest && oldest > from)
        {
            into.Readings.Add(MetricReading.Missing(MetricFamily.AutogrowthPerHour, ChangeVerificationText.TraceNoLongerCovers(oldest)));
            return;
        }
        var hours = (to - from).TotalHours;
        if (hours <= 0) { into.Readings.Add(MetricReading.Missing(MetricFamily.AutogrowthPerHour, ChangeVerificationText.ReadFailed)); return; }
        // The covered marker (no database): its value is the total rate, and its presence says a missing file means 0 events.
        into.Readings.Add(MetricReading.Of(MetricFamily.AutogrowthPerHour, read.Counts.Sum(c => c.Events) / hours));
        foreach (var c in read.Counts)
            into.Readings.Add(MetricReading.Of(MetricFamily.AutogrowthPerHour, c.Events / hours, c.Database, c.File, isLog: c.IsLog));
    }
}

/// <summary>
/// Stage B3: the last FULL and the last LOG backup per database in the capture's <see cref="CaptureContext.BackupWindow"/>:
/// duration (finish - start), size, compressed size, checksums (1 or 0). Object = "FULL" or "LOG". A check gives every
/// database and type its baseline measured and its own window lacks the named state "no backup in the window"; a capture
/// that read no backup at all gives one all-databases row with its named state, so the report says why no row is there.
/// </summary>
internal sealed class BackupMetric : IChangeVerificationMetric
{
    internal static readonly MetricFamily[] Families =
        { MetricFamily.BackupDurationS, MetricFamily.BackupSizeMb, MetricFamily.BackupCompressedMb, MetricFamily.BackupChecksum };

    public async Task MeasureAsync(CaptureContext ctx, CaptureMetrics into, CancellationToken ct)
    {
        var (from, to) = ctx.BackupWindow;
        var read = await ctx.Source.ReadBackupsAsync(from, to, ct).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in read.Rows)
        {
            if (!seen.Add(b.Database + "|" + b.Type)) continue;
            into.Readings.Add(MetricReading.Of(MetricFamily.BackupDurationS, Math.Max(0, (b.FinishUtc - b.StartUtc).TotalSeconds), b.Database, b.Type));
            into.Readings.Add(MetricReading.Of(MetricFamily.BackupSizeMb, b.SizeMb, b.Database, b.Type));
            into.Readings.Add(b.CompressedMb is { } c
                ? MetricReading.Of(MetricFamily.BackupCompressedMb, c, b.Database, b.Type)
                : MetricReading.Missing(MetricFamily.BackupCompressedMb, ChangeVerificationText.NotRecorded, b.Database, b.Type));
            into.Readings.Add(b.HasChecksums is { } k
                ? MetricReading.Of(MetricFamily.BackupChecksum, k ? 1 : 0, b.Database, b.Type)
                : MetricReading.Missing(MetricFamily.BackupChecksum, ChangeVerificationText.NotRecorded, b.Database, b.Type));
        }
        var none = read.State ?? (ctx.Kind == CaptureKind.Before ? ChangeVerificationText.NoBackupBeforeBaseline : ChangeVerificationText.NoBackupInWindow);
        var baseline = ctx.Kind == CaptureKind.Before ? new List<MetricReading>() : ctx.Baseline?.Readings ?? new List<MetricReading>();
        foreach (var key in baseline.Where(r => r.Family == MetricFamily.BackupDurationS && r.Database is not null)
                     .Select(r => (Db: r.Database!, Type: r.Object ?? "")).Distinct())
        {
            if (seen.Contains(key.Db + "|" + key.Type)) continue;
            foreach (var f in Families) into.Readings.Add(MetricReading.Missing(f, none, key.Db, key.Type));
        }
        var baselineMarker = baseline.Any(r => r.Family == MetricFamily.BackupDurationS && r.Database is null);
        if (ctx.Kind == CaptureKind.Before ? seen.Count == 0 : baselineMarker)
            into.Readings.Add(MetricReading.Missing(MetricFamily.BackupDurationS, seen.Count == 0 ? none : ChangeVerificationText.NoBackupBeforeBaseline));
    }
}

/// <summary>
/// Stage B3: free space per volume, read ONCE at the capture end (a point in time, not a window), one reading per database
/// and volume (Object = the mount point), so a growth step is named only for the volumes holding its own database's files.
/// </summary>
internal sealed class DiskHeadroomMetric : IChangeVerificationMetric
{
    public async Task MeasureAsync(CaptureContext ctx, CaptureMetrics into, CancellationToken ct)
    {
        var read = await ctx.Source.ReadDiskAsync(ct).ConfigureAwait(false);
        if (read.State is { } s)
        {
            IEnumerable<MetricReading> baseline = ctx.Kind == CaptureKind.Before ? Array.Empty<MetricReading>() : ctx.Baseline?.Readings ?? new List<MetricReading>();
            var keys = baseline.Where(r => r.Family == MetricFamily.DiskFreePercent && r.Object is not null)
                .Select(r => (Db: r.Database, Vol: r.Object)).Distinct().ToList();
            if (keys.Count == 0) into.Readings.Add(MetricReading.Missing(MetricFamily.DiskFreePercent, s));
            foreach (var k in keys) into.Readings.Add(MetricReading.Missing(MetricFamily.DiskFreePercent, s, k.Db, k.Vol));
            return;
        }
        into.DiskReadServerUtc = read.ServerUtc;
        // Gate A3, finding F4 (ruling A3-2-R4): the files the read left out are kept with the capture, so the report says them.
        into.DiskNotOnlineFiles = read.NotOnlineFiles;
        foreach (var g in read.Rows.GroupBy(r => (r.Database ?? "") + "|" + r.Volume, StringComparer.OrdinalIgnoreCase))
        {
            var first = g.First();
            var free = g.Where(r => r.FreePercent is not null).Select(r => r.FreePercent!.Value).ToList();
            into.Readings.Add(free.Count == 0
                ? MetricReading.Missing(MetricFamily.DiskFreePercent, ChangeVerificationText.NotRecorded, first.Database, first.Volume)
                : MetricReading.Of(MetricFamily.DiskFreePercent, free.Min(), first.Database, first.Volume));
        }
    }
}
