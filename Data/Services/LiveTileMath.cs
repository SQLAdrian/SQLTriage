/* In the name of God, the Merciful, the Compassionate */

// Lane live-timeline-tiles (step 4a of the Live Sessions timeline, 2026-11-25; meta
// evidence/live-sessions-timeline-2026-11-19/BRIEF-step4a-live-timeline-tiles.md, with its three critic rulings and the
// small-build stop rulings SR1 to SR6, which win). The tile strip's math below the page: what the tick batch's io, AG and
// volume reads become. Pure: no I/O, no clock, no DI; the per-loop state is a value (LiveTileState) the sampler keeps on its
// ServerLoop and replaces after every batch, so it dies with the loop (nothing is persisted, 4.2).
//
// INVARIANTS (each with its guard by real name; tests: LiveTileMathTests, rows D1 to D22, SR-a to SR-h, A1 to A11, PS):
//  V3  every number is a real reading or a stated absence: a first sight (D1, D4), a reset file (D3: a counter lower, a new
//      file_handle, a new sqlserver_start_time), a gap or a clock step (D10, D17) contribute NOTHING; never a guess, never a
//  SR2 the io read holds its own cost: after each io read, m = its batch's own CPU minus the mean own CPU of the newest
//      up-to-10 batches that read neither io nor volumes; the next io read is due clamp(10 s x m / 5 ms, 10 s, 60 s) later.
//  D6/M6 a file the volume map does not hold forces ONE volume read on the next batch, and only after a volume read that
//      worked (never after vol_status 2 or 4); a folder left unmapped by the call cap (D21) forces nothing; D18 (vol_status 4)
//      wins over D6: every file goes to one "all database files" interval and nothing forces.
//  A5/A11 the AG derivation is DATA (flags), never text: on an AG where this server's own replica is a SECONDARY only that
//      replica is drawn; only a remote replica seen from the primary may be coloured (both AG alerts read is_local = 0).
//  C3-H2 ONE resolver (At) for every page state: the newest sample at or before the time on show that carries Tiles.

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>Step 4a, set 7 of the tick batch: one file of an ONLINE database, its folder key and that folder's volume (SR3).</summary>
    internal sealed record LiveVolRow(int DatabaseId, int FileId, string? FileType, string DirKey, bool? Mapped, string? VolumeId,
        string? MountPoint, string? VolumeName, long? TotalBytes, long? AvailableBytes);

    /// <summary>
    /// Step 4a: what one tick batch's tile reads returned, as the mapper read them (sets 1, 5, 6 and 7). Statuses through
    /// </summary>
    internal sealed record LiveTileBatch(LiveTileReadStatus IoStatus, int? IoError, LiveTileReadStatus AgStatus, int? AgError,
        LiveTileReadStatus VolStatus, int? VolError, long? StartTicks, int? DbsSkipped,
        IReadOnlyList<LiveFileCounters> Files, IReadOnlyList<LiveAgReplica> Ag, IReadOnlyList<LiveVolRow> Volumes)
    {
        /// <summary>
        /// Small-build builder ruling SB3 (rows SR-i to SR-k): which form the io read took (set 1's io_mode): 0 not read, 1 the
        /// per-database loop (SR1; the login holds VIEW ANY DATABASE), 2 ONE whole-server read with the internal databases left
        /// out (the login lacks VIEW ANY DATABASE, so sys.databases would list only a few databases and the loop would cover a
        /// fraction of the files).
        /// </summary>
        public int IoMode { get; init; }
    }

    /// <summary>
    /// Step 4a (small-build stop ruling SR4): the five parameters every sender of the tick batch binds. NotDue is the not-due
    /// shape (NULL ring and bits, skip 0, max <see cref="LiveTileMath.VolCallsMax"/>).
    /// </summary>
    internal sealed record LiveBatchAsk(long? RingAfter, bool IoRead, bool VolRead, int VolSkip, int VolMax, bool ChkRead = false)
    {
        public static readonly LiveBatchAsk NotDue = new(null, false, false, 0, LiveTileMath.VolCallsMax);

        /// <summary>
        /// cadence and adds no plain cost (gate ruling GR1), because its own cost holds the slow read. Proof row PR-GR1c.
        /// </summary>
        public bool SlowRead => VolRead || ChkRead;
    }

    /// <summary>Step 4a: one folder's volume as the newest volume read that called it found it (Ok false: the call failed, D7).</summary>
    internal sealed record LiveDirVolume(bool Ok, string? VolumeId, string? MountPoint, string? VolumeName, long? TotalBytes, long? AvailableBytes);

    /// <summary>Step 4a: where one file lives: its folder key and its sys.master_files type_desc.</summary>
    internal sealed record LiveFileHome(string DirKey, string? FileType);

    /// <summary>
    /// Step 4a, 4.2: one server loop's tile state (a value; the sampler swaps it after each batch). Baselines: each file's
    /// counters at the last io read (with that read's ms_ticks, server clock and sqlserver_start_time ticks). Files and
    /// </summary>
    internal sealed record LiveTileState
    {
        public static readonly LiveTileState Empty = new();
        public IReadOnlyDictionary<(int, int), LiveFileCounters> Baselines { get; init; } = new Dictionary<(int, int), LiveFileCounters>();
        public bool HasBaseline { get; init; }
        public long? BaseMsTicks { get; init; }
        public DateTime? BaseServerUtc { get; init; }
        public long? BaseStartTicks { get; init; }
        public IReadOnlyDictionary<(int, int), LiveFileHome> Files { get; init; } = new Dictionary<(int, int), LiveFileHome>();
        public IReadOnlyDictionary<string, LiveDirVolume> Dirs { get; init; } = new Dictionary<string, LiveDirVolume>(StringComparer.Ordinal);
        public bool EverMapped { get; init; }
        public LiveTileReadStatus VolStatus { get; init; }
        public int? VolError { get; init; }
        public int VolSkip { get; init; }
        public bool ForceVol { get; init; }
    }

    /// <summary>Step 4a (M10): the per-file delta function's result. Baselines: the new baselines (a file gone from the read is dropped, D5).</summary>
    public sealed record LiveDeltaResult(IReadOnlyList<LiveFileDelta> Deltas, IReadOnlyList<LiveFileCounters> Reset,
        IReadOnlyList<LiveFileCounters> New, IReadOnlyDictionary<(int DatabaseId, int FileId), LiveFileCounters> Baselines);

    public static class LiveTileMath
    {
        /// <summary>SR2: the io read's cadence bounds (10 s at most a cost of 5 ms, 60 s the ceiling).</summary>
        public static readonly TimeSpan IoReadEveryMin = TimeSpan.FromSeconds(10);
        /// <inheritdoc cref="IoReadEveryMin"/>
        public static readonly TimeSpan IoReadEveryMax = TimeSpan.FromSeconds(60);
        /// <summary>SR2: the marginal io cost that keeps the 10 s cadence (the io read averages at most 0.5 ms CPU a second).</summary>
        public const double IoCostMsAtMin = 5.0;
        /// <summary>SR2: how many of the newest plain batches (no io, no volume and no chk read) the marginal cost subtracts.</summary>
        public const int PlainCostWindow = 10;
        /// <summary>4.1: the volume read is due every minute (and on D6's force).</summary>
        public static readonly TimeSpan VolReadEvery = TimeSpan.FromSeconds(60);
        /// <summary>
        /// SR3 (C2-H4), small-build builder ruling SB2: at most this many sys.dm_os_volume_stats calls in one volume read. One
        /// call measured 6.10 ms CPU on NEW2022 (builder-small2 q/measure.log), and 8 x 6.10 = 48.8 ms keeps P1's 50 ms.
        /// </summary>
        public const int VolCallsMax = 8;

        /// <summary>4.1 (as RingAfterFor): due on the first batch, then once the newest Data sample is <paramref name="every"/> past the last io read.</summary>
        public static bool IoDue(DateTime? newestServerUtc, DateTime? lastIoServerUtc, TimeSpan every) =>
            lastIoServerUtc is not { } last || newestServerUtc is not { } newest || newest - last >= every;

        /// <summary>Step 4b (C1-M11): the chk read (memory signals, tempdb) is due every minute.</summary>
        public static readonly TimeSpan ChkReadEvery = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Step 4b (C1-M11, C3-H2): VolDue's form without forced: due on the first batch, after a gap sample (no newest), and
        /// every <see cref="ChkReadEvery"/>.
        /// </summary>
        public static bool ChkDue(DateTime? newestServerUtc, DateTime? lastChkServerUtc) =>
            lastChkServerUtc is not { } last || newestServerUtc is not { } newest || newest - last >= ChkReadEvery;

        /// <summary>4.1, M6: due on the first batch, every <see cref="VolReadEvery"/>, or when the last io read forced it (D6).</summary>
        public static bool VolDue(DateTime? newestServerUtc, DateTime? lastVolServerUtc, bool forced) =>
            forced || lastVolServerUtc is not { } last || newestServerUtc is not { } newest || newest - last >= VolReadEvery;

        /// <summary>
        /// SR2 (rows SR-a to SR-e): the io cadence after an io read whose batch cost <paramref name="ioBatchCpuMs"/>.
        /// m = that cost minus the mean of the newest up-to-<see cref="PlainCostWindow"/> plain batch costs (none: the whole
        /// cost, SR-d); the cadence is clamp(10 s x m / 5 ms, 10 s, 60 s). A missing own cost gives 60 s (SR-e).
        /// </summary>
        public static TimeSpan IoReadEveryFor(double? ioBatchCpuMs, IReadOnlyList<double> plainBatchCpuMs)
        {
            if (ioBatchCpuMs is not { } cost) return IoReadEveryMax;
            var plain = plainBatchCpuMs ?? Array.Empty<double>();
            var window = plain.Count > PlainCostWindow ? plain.Skip(plain.Count - PlainCostWindow).ToArray() : plain;
            double m = window.Count == 0 ? cost : cost - window.Average();
            double seconds = IoReadEveryMin.TotalSeconds * m / IoCostMsAtMin;
            return TimeSpan.FromSeconds(Math.Clamp(seconds, IoReadEveryMin.TotalSeconds, IoReadEveryMax.TotalSeconds));
        }

        public static bool IsReset(LiveFileCounters before, LiveFileCounters now) =>
            now.Reads < before.Reads || now.Writes < before.Writes || now.BytesRead < before.BytesRead
            || now.BytesWritten < before.BytesWritten || now.StallReadMs < before.StallReadMs || now.StallWriteMs < before.StallWriteMs
            || (before.FileHandle is { } h0 && now.FileHandle is { } h1 && h0 != h1);

        /// <summary>
        /// not in <paramref name="baselines"/> is New (D4: baseline only); a reset file, or every file when
        /// <paramref name="restartAll"/> (sqlserver_start_time moved), is Reset (D3: no delta, its baseline restarts); a
        /// baseline whose file is not in <paramref name="now"/> is dropped (D5). A file listed twice counts once (the first).
        /// </summary>
        public static LiveDeltaResult Deltas(IReadOnlyDictionary<(int, int), LiveFileCounters> baselines, IReadOnlyList<LiveFileCounters> now, bool restartAll)
        {
            var deltas = new List<LiveFileDelta>();
            var reset = new List<LiveFileCounters>();
            var fresh = new List<LiveFileCounters>();
            var next = new Dictionary<(int DatabaseId, int FileId), LiveFileCounters>(now.Count);
            foreach (var f in now)
            {
                var key = (f.DatabaseId, f.FileId);
                if (next.ContainsKey(key)) continue;
                next[key] = f;
                if (!baselines.TryGetValue(key, out var b)) { fresh.Add(f); continue; }
                if (restartAll || IsReset(b, f)) { reset.Add(f); continue; }
                deltas.Add(new LiveFileDelta(f.DatabaseId, f.FileId, f.Reads - b.Reads, f.Writes - b.Writes, f.BytesRead - b.BytesRead,
                    f.BytesWritten - b.BytesWritten, f.StallReadMs - b.StallReadMs, f.StallWriteMs - b.StallWriteMs));
            }
            return new LiveDeltaResult(deltas, reset, fresh, next);
        }

        /// <summary>The role of one file: tempdb (database 2), data (ROWS), logs (LOG), else other (FILESTREAM, FULLTEXT).</summary>
        public static LiveDriveRoles RoleOf(int databaseId, string? fileType) =>
            databaseId == 2 ? LiveDriveRoles.Tempdb
            : fileType switch { "ROWS" => LiveDriveRoles.Data, "LOG" => LiveDriveRoles.Logs, _ => LiveDriveRoles.Other };

        /// <summary>
        /// this server's own replica of that AG (a distributed AG's member AG included) is a SECONDARY; then only the local row
        /// is Drawn (A5). MayColour: a remote replica (is_local 0) seen from a server that is not a secondary of that AG (A11).
        /// </summary>
        public static IReadOnlyList<LiveAgReplica> Replicas(IReadOnlyList<LiveAgReplica> rows)
        {
            if (rows == null || rows.Count == 0) return Array.Empty<LiveAgReplica>();
            var fromSecondary = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in rows)
                if (r.IsLocal == true && string.Equals(r.Role, "SECONDARY", StringComparison.OrdinalIgnoreCase)) fromSecondary.Add(r.AgName);
            return rows.Select(r =>
            {
                bool seen = fromSecondary.Contains(r.AgName);
                return r with { SeenFromSecondary = seen, Drawn = !seen || r.IsLocal == true, MayColour = !seen && r.IsLocal == false };
            }).ToArray();
        }

        /// <summary>
        /// <paramref name="shownUtc"/> (server clock) whose Tiles is set, with its age; (null, null) when none (row P, PS5).
        /// </summary>
        public static (LiveSample? Sample, TimeSpan? Age) At(IReadOnlyList<LiveSample> ring, DateTime? shownUtc) =>
            At(ring, shownUtc, static s => s.Tiles != null);

        /// <summary>
        /// <paramref name="ring"/> at or before <paramref name="shownUtc"/> (server clock) for which <paramref name="has"/> is
        /// true, with its age; (null, null) when none. The tiles call it with "Tiles is set"; the chips (LiveChipMath) with "a
        /// ring record was read", at the SAME shown time the tiles use (the page's TileShownUtc).
        /// </summary>
        public static (LiveSample? Sample, TimeSpan? Age) At(IReadOnlyList<LiveSample> ring, DateTime? shownUtc, Func<LiveSample, bool> has)
        {
            if (has == null) throw new ArgumentNullException(nameof(has));
            if (ring == null || shownUtc is not { } shown) return (null, null);
            for (int i = ring.Count - 1; i >= 0; i--)
            {
                var s = ring[i];
                if (!has(s) || s.ServerUtc is not { } t || t > shown) continue;
                return (s, shown - t);
            }
            return (null, null);
        }

        /// <summary>
        /// The volume read's effect on the state (SR3, C2-H4, D16, M6). Read: the file map is replaced by the read's files
        /// (every file of an ONLINE database); a folder called this read takes its new mapping, one not called keeps its last,
        /// a folder whose files are gone is dropped; @vol_skip advances by <see cref="VolCallsMax"/> and wraps. Failed or
        /// NotPermitted: the map from the last good read is kept (D16); only the status changes. NotAsked: nothing.
        /// </summary>
        internal static LiveTileState ApplyVolumes(LiveTileState s, LiveTileBatch t)
        {
            if (t.VolStatus == LiveTileReadStatus.NotAsked) return s;
            if (t.VolStatus != LiveTileReadStatus.Read)
                return s with { VolStatus = t.VolStatus, VolError = t.VolError, ForceVol = false };
            var files = new Dictionary<(int, int), LiveFileHome>();
            var dirs = new Dictionary<string, LiveDirVolume>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var v in t.Volumes)
            {
                files[(v.DatabaseId, v.FileId)] = new LiveFileHome(v.DirKey, v.FileType);
                if (!seen.Add(v.DirKey)) continue;
                if (v.Mapped is { } ok) dirs[v.DirKey] = new LiveDirVolume(ok, v.VolumeId, v.MountPoint, v.VolumeName, v.TotalBytes, v.AvailableBytes);
                else if (s.Dirs.TryGetValue(v.DirKey, out var had)) dirs[v.DirKey] = had;
            }
            int skip = seen.Count == 0 ? 0 : (s.VolSkip + VolCallsMax) % seen.Count;
            return s with { Files = files, Dirs = dirs, EverMapped = true, VolStatus = LiveTileReadStatus.Read, VolError = null, VolSkip = skip, ForceVol = false };
        }

        /// <summary>
        /// the base read to this one, on ms_ticks when both reads have it, else on the server clock; null means RESTART every
        /// baseline: ms_ticks lower than the base, no base time at all, a span of zero or less, or one over
        /// <paramref name="maxSeconds"/>. <see cref="Next"/> passes max(3 x the io cadence, 3 x the tick); the drive history
        /// passes 3 x its period. Tests: LiveTileMathTests rows D10 and D17 (unchanged), and SpanSeconds_rows.
        /// </summary>
        public static double? SpanSeconds(long? msTicks, long? baseMsTicks, DateTime serverUtc, DateTime? baseServerUtc, double maxSeconds)
        {
            double? sec = null;
            if (msTicks is { } ms && baseMsTicks is { } ms0)
            {
                if (ms < ms0) return null;
                sec = (ms - ms0) / 1000.0;
            }
            else if (baseServerUtc is { } u0) sec = (serverUtc - u0).TotalSeconds;
            if (sec is not { } x || x <= 0 || x > maxSeconds) return null;
            return x;
        }

        private sealed class Acc
        {
            public string Key = "", Mount = "", Name = "";
            public string? MountPoint, VolumeName;
            public LiveDriveRoles Roles;
            public long Reads, Writes, BytesRead, BytesWritten, StallReadMs, StallWriteMs;
            public long? Total, Available;
            public int Counted, Skipped;
            public double? WorstRead, WorstWrite;
            public bool AllFiles;
        }

        /// <summary>
        /// Step 4a, 4.2: one batch through the tile state. Applies the volume read first (the map serves this batch's io
        /// read), then the io read: NotAsked gives no Tiles (4 samples in 5 at the 2 s dial); a failed or refused io read gives
        /// Tiles with Interval NotRead and the baselines kept (D15); the loop's first read, or a gap over max(3 x
        /// <paramref name="ioEvery"/>, 3 x tick) (D10), a non-positive interval or ms_ticks lower than before (D17), restarts
        /// every baseline and gives no interval; else the files' deltas are summed per volume (D2, D8), with the files that
        /// server clock. <paramref name="ioEveryNext"/> is the cadence in force after this read (Tiles.IoEverySeconds).
        /// </summary>
        internal static (LiveTileState State, LiveTiles? Tiles) Next(LiveTileState s, LiveTileBatch? t, DateTime serverUtc, long? msTicks,
            int tickSeconds, TimeSpan ioEvery, TimeSpan ioEveryNext)
        {
            if (t == null) return (s, null);
            s = ApplyVolumes(s, t);
            if (t.IoStatus == LiveTileReadStatus.NotAsked) return (s, null);
            var replicas = Replicas(t.Ag);
            int every = (int)Math.Round(ioEveryNext.TotalSeconds);
            var noDrives = Array.Empty<LiveDriveInterval>();
            if (t.IoStatus != LiveTileReadStatus.Read)
                return (s, Make(t, s, LiveTileInterval.NotRead, noDrives, replicas, 0, 0, every));

            bool first = !s.HasBaseline;
            bool restart = false;
            double seconds = 0;
            if (!first)
            {
                if (SpanSeconds(msTicks, s.BaseMsTicks, serverUtc, s.BaseServerUtc, Math.Max(3 * ioEvery.TotalSeconds, 3.0 * tickSeconds)) is { } x) seconds = x;
                else restart = true;
            }
            var startTicks = t.StartTicks ?? s.BaseStartTicks;
            if (first || restart)
            {
                var fresh = Deltas(new Dictionary<(int, int), LiveFileCounters>(), t.Files, false).Baselines;
                var st = s with { Baselines = fresh, HasBaseline = true, BaseMsTicks = msTicks, BaseServerUtc = serverUtc, BaseStartTicks = startTicks, ForceVol = UnmappedAny(s, t.Files) };
                return (st, Make(t, st, first ? LiveTileInterval.FirstRead : LiveTileInterval.Restarted, noDrives, replicas, 0, 0, every));
            }

            bool startMoved = s.BaseStartTicks is { } st0 && t.StartTicks is { } st1 && st0 != st1;
            var d = Deltas(s.Baselines, t.Files, startMoved);
            var next = s with
            {
                Baselines = d.Baselines, BaseMsTicks = msTicks, BaseServerUtc = serverUtc, BaseStartTicks = startTicks,
                ForceVol = UnmappedAny(s, t.Files),
            };
            // Fix 3 row R5 (LiveTileMathTests.R5_the_read_after_every_database_skipped_has_no_baseline_so_it_restarts_never_zero_rows): files read, none with a baseline, is a restart, never an interval of no drives.
            if (t.Files.Count > 0 && d.Deltas.Count == 0 && d.Reset.Count == 0)
                return (next, Make(t, next, LiveTileInterval.Restarted, noDrives, replicas, 0, 0, every));
            bool allFiles = s.VolStatus == LiveTileReadStatus.NotPermitted || (!s.EverMapped && s.VolStatus == LiveTileReadStatus.Failed);
            var accs = new Dictionary<string, Acc>(StringComparer.Ordinal);
            int unmapped = 0, noVolume = 0;
            long minOps = (long)Math.Ceiling(4 * seconds);

            Acc? Route(int db, int file)
            {
                if (allFiles) return Get("", null, null, null, null, true);
                if (!s.Files.TryGetValue((db, file), out var home) || !s.Dirs.TryGetValue(home.DirKey, out var dir)) { unmapped++; return null; }
                if (!dir.Ok || dir.VolumeId == null) { noVolume++; return null; }
                var a = Get(dir.VolumeId, dir.MountPoint, dir.VolumeName, dir.TotalBytes, dir.AvailableBytes, false);
                a.Roles |= RoleOf(db, home.FileType);
                return a;
            }
            Acc Get(string key, string? mount, string? name, long? total, long? available, bool all)
            {
                if (!accs.TryGetValue(key, out var a))
                    accs[key] = a = new Acc { Key = key, MountPoint = mount, VolumeName = name, Total = total, Available = available, AllFiles = all };
                return a;
            }

            foreach (var x in d.Deltas)
            {
                if (Route(x.DatabaseId, x.FileId) is not { } a) continue;
                a.Counted++;
                a.Reads += x.Reads; a.Writes += x.Writes; a.BytesRead += x.BytesRead; a.BytesWritten += x.BytesWritten;
                a.StallReadMs += x.StallReadMs; a.StallWriteMs += x.StallWriteMs;
                if (x.Reads > 0 && x.Reads >= minOps) a.WorstRead = Math.Max(a.WorstRead ?? 0, (double)x.StallReadMs / x.Reads);
                if (x.Writes > 0 && x.Writes >= minOps) a.WorstWrite = Math.Max(a.WorstWrite ?? 0, (double)x.StallWriteMs / x.Writes);
            }
            foreach (var r in d.Reset)
                if (Route(r.DatabaseId, r.FileId) is { } a) a.Skipped++;

            var drives = accs.Values
                .OrderBy(a => a.AllFiles ? 0 : 1).ThenBy(a => a.MountPoint ?? "", StringComparer.Ordinal).ThenBy(a => a.Key, StringComparer.Ordinal)
                .Select(a => new LiveDriveInterval(a.Key, a.MountPoint, a.VolumeName, a.Roles, seconds, a.Reads, a.Writes, a.BytesRead,
                    a.BytesWritten, a.StallReadMs, a.StallWriteMs, a.Total, a.Available, a.Counted, a.Skipped, a.WorstRead, a.WorstWrite, a.AllFiles))
                .ToArray();
            return (next, Make(t, next, LiveTileInterval.Interval, drives, replicas, unmapped, noVolume, every));
        }

        /// <summary>D6, M6: a file of this io read that the file map does not hold forces the next batch's volume read, only after a volume read that worked.</summary>
        private static bool UnmappedAny(LiveTileState s, IReadOnlyList<LiveFileCounters> files) =>
            s.VolStatus == LiveTileReadStatus.Read && files.Any(f => !s.Files.ContainsKey((f.DatabaseId, f.FileId)));

        private static LiveTiles Make(LiveTileBatch t, LiveTileState s, LiveTileInterval interval, IReadOnlyList<LiveDriveInterval> drives,
            IReadOnlyList<LiveAgReplica> replicas, int unmapped, int noVolume, int every)
        {
            var folders = s.Files.Values.Select(h => h.DirKey).Distinct(StringComparer.Ordinal).ToArray();
            int mapped = folders.Count(k => s.Dirs.ContainsKey(k));
            return new LiveTiles(t.IoStatus, t.IoError, t.AgStatus, t.AgError, s.VolStatus, s.VolError, interval, drives, replicas,
                mapped, folders.Length, unmapped, noVolume, t.DbsSkipped ?? 0, every);
        }
    }
}
