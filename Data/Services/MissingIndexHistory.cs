/* In the name of God, the Merciful, the Compassionate */
/*
 * MissingIndexHistory: the contract of one missing-index DMV read (MissingIndexSnapshot, MissingIndexSnapshotRow), the ONE
 * identity of a suggestion (MissingIndexKey) and the pure merge of a read into the stored history (MissingIndexHistory.Apply).
 * Compiled in BOTH editions (lane missing-index-dmv-snapshots-survive-restart, design D1-D4). The store that persists the
 * entries is MissingIndexHistoryStore; it only executes what Apply returns.
 *
 * INVARIANTS (the lane's I1 and I3): a restart of the instance alone never removes a stored suggestion; only a COMPLETE read
 * taken in the SAME instance start in which the suggestion was last seen, and that lacks it, retires it. Proved row by row in
 * Tests/SQLTriage.Tests/MissingIndexHistoryTests.cs.
 */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace SQLTriage.Data.Services;

/// <summary>One row of the missing-index read: the bracket-parsed names in DMV order and the counters of its group.</summary>
public sealed class MissingIndexSnapshotRow
{
    public string Database { get; init; } = "";
    public string Schema { get; init; } = "";
    public string Table { get; init; } = "";
    public List<string> EqualityColumns { get; init; } = new();
    public List<string> InequalityColumns { get; init; } = new();
    public List<string> IncludedColumns { get; init; } = new();
    public long UserSeeks { get; init; }
    public long UserScans { get; init; }
    public double AvgImpact { get; init; }
    public double AvgTotalUserCost { get; init; }
    /// <summary>avg_total_user_cost * avg_user_impact * (user_seeks + user_scans), computed by the server.</summary>
    public double Score { get; init; }
}

/// <summary>
/// One read of the missing-index DMVs on one server. <see cref="StartRaw"/> is the house run id (start time plus its
/// ms_ticks), null when the server returned NULL or empty. <see cref="Complete"/> is THE rule for "this read may retire a
/// suggestion": the reader, <see cref="MissingIndexHistory.Apply"/> and the page never restate it.
/// </summary>
public sealed record MissingIndexSnapshot(string? StartRaw, DateTime? StartUtc, int UptimeMinutes, DateTime ServerUtcNow,
    int GroupCount, int UnresolvedCount, int RawRowCount, int ReadTop, IReadOnlyList<MissingIndexSnapshotRow> Rows)
{
    public bool Complete => !string.IsNullOrEmpty(StartRaw) && UnresolvedCount == 0 && RawRowCount < ReadTop;
}

/// <summary>
/// THE identity of a suggestion (design D3): server (as the record spells it) + database + schema + table + the equality,
/// inequality and included lists, each the bracket-parsed names joined with "," in DMV order. Every part compares
/// ordinal-ignore-case (the store's key columns are COLLATE NOCASE). index_handle and object_id are not part of it: the
/// server reassigns them at a restart. Apply, the store's row mapping and the page classifier all use this type; none
/// builds a key by hand.
/// <para>SQLite NOCASE folds ASCII only; OrdinalIgnoreCase folds more. They agree here only because the reader
/// (MissingIndexSnapshotReader) drops every name outside <c>[A-Za-z0-9_@$# ]</c> (SqlSafeIdentifier) BEFORE it returns
/// rows, and no caller hands Apply an unfiltered row. The server name is not filtered (KNOWN LIMIT: a non-ASCII server
/// name respelled in another case becomes a second stored row).</para>
/// </summary>
public sealed class MissingIndexKey : IEquatable<MissingIndexKey>
{
    public MissingIndexKey(string server, string database, string schema, string table,
        string equalityColumns, string inequalityColumns, string includedColumns)
    {
        Server = server ?? "";
        Database = database ?? "";
        Schema = schema ?? "";
        Table = table ?? "";
        EqualityColumns = equalityColumns ?? "";
        InequalityColumns = inequalityColumns ?? "";
        IncludedColumns = includedColumns ?? "";
    }

    public string Server { get; }
    public string Database { get; }
    public string Schema { get; }
    public string Table { get; }
    public string EqualityColumns { get; }
    public string InequalityColumns { get; }
    public string IncludedColumns { get; }

    /// <summary>The key of <paramref name="row"/> read from <paramref name="server"/>.</summary>
    public static MissingIndexKey Of(string server, MissingIndexSnapshotRow row) =>
        new(server, row.Database, row.Schema, row.Table,
            JoinColumns(row.EqualityColumns), JoinColumns(row.InequalityColumns), JoinColumns(row.IncludedColumns));

    /// <summary>A column list as the key holds it: the names joined with "," in DMV order.</summary>
    public static string JoinColumns(IEnumerable<string>? columns) => columns == null ? "" : string.Join(",", columns);

    /// <summary>The ONE comparer: ordinal-ignore-case on every part.</summary>
    public static IEqualityComparer<MissingIndexKey> Comparer { get; } = new KeyComparer();

    public bool Equals(MissingIndexKey? other) => Comparer.Equals(this, other);
    public override bool Equals(object? obj) => Equals(obj as MissingIndexKey);
    public override int GetHashCode() => Comparer.GetHashCode(this);
    public override string ToString() =>
        $"{Server}|{Database}.{Schema}.{Table}|eq={EqualityColumns}|ineq={InequalityColumns}|incl={IncludedColumns}";

    private sealed class KeyComparer : IEqualityComparer<MissingIndexKey>
    {
        private static readonly StringComparer Part = StringComparer.OrdinalIgnoreCase;

        public bool Equals(MissingIndexKey? a, MissingIndexKey? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is null || b is null) return false;
            return Part.Equals(a.Server, b.Server) && Part.Equals(a.Database, b.Database) && Part.Equals(a.Schema, b.Schema)
                && Part.Equals(a.Table, b.Table) && Part.Equals(a.EqualityColumns, b.EqualityColumns)
                && Part.Equals(a.InequalityColumns, b.InequalityColumns) && Part.Equals(a.IncludedColumns, b.IncludedColumns);
        }

        public int GetHashCode(MissingIndexKey k)
        {
            var h = new HashCode();
            h.Add(k.Server, Part);
            h.Add(k.Database, Part);
            h.Add(k.Schema, Part);
            h.Add(k.Table, Part);
            h.Add(k.EqualityColumns, Part);
            h.Add(k.InequalityColumns, Part);
            h.Add(k.IncludedColumns, Part);
            return h.ToHashCode();
        }
    }
}

/// <summary>One stored suggestion (design D4). Totals are the closed segments (Prior) plus the open one (Cur).</summary>
public sealed record MissingIndexHistoryEntry
{
    public MissingIndexKey Key { get; init; } = new("", "", "", "", "", "", "");
    /// <summary>Server UTC (the read's ServerUtcNow) of the first read the suggestion was in.</summary>
    public DateTime FirstSeenUtc { get; init; }
    /// <summary>Server UTC of the last read the suggestion was in.</summary>
    public DateTime LastSeenUtc { get; init; }
    /// <summary>Reads it was in.</summary>
    public int Polls { get; init; }
    /// <summary>Distinct instance starts it was in (over-counts when a run id comes back: KNOWN LIMIT M2-23).</summary>
    public int StartsSeen { get; init; }
    /// <summary>The run id of the last read it was in.</summary>
    public string CurStartRaw { get; init; } = "";
    public long CurSeeks { get; init; }
    public long CurScans { get; init; }
    public long PriorSeeks { get; init; }
    public long PriorScans { get; init; }
    public double AvgImpact { get; init; }
    public double AvgTotalUserCost { get; init; }
    public double LastScore { get; init; }

    public long TotalSeeks => PriorSeeks + CurSeeks;
    public long TotalScans => PriorScans + CurScans;
}

/// <summary>What one merge asks the store to do for one server: these entries upserted, these keys deleted.</summary>
public sealed record MissingIndexMerge(IReadOnlyList<MissingIndexHistoryEntry> Upserts, IReadOnlyList<MissingIndexKey> Deletes)
{
    public static MissingIndexMerge None { get; } =
        new(Array.Empty<MissingIndexHistoryEntry>(), Array.Empty<MissingIndexKey>());

    public bool IsEmpty => Upserts.Count == 0 && Deletes.Count == 0;
}

/// <summary>The pure merge of one read into one server's stored history (design D4; rows M2-* of the lane's shape table).</summary>
public static class MissingIndexHistory
{
    /// <summary>The most entries one server keeps (C1-23). Over it, keys NOT in this read go first, oldest LastSeenUtc
    /// first; a key in this read is never evicted.</summary>
    public const int MaxEntriesPerServer = 2000;

    /// <summary>
    /// Merges <paramref name="snapshot"/>, read from <paramref name="server"/>, into <paramref name="stored"/> (that
    /// server's entries) and returns the entries to upsert and the keys to delete. Pure: reads no clock, opens nothing.
    /// <list type="bullet">
    /// <item>M2-19: a run id NULL or empty is a failed read: nothing to do.</item>
    /// <item>M2-17b: <paramref name="stored"/> NULL means the store could not be read (unknown, not empty): nothing to do,
    /// so a failed store read never re-inserts every live suggestion as new and never loses its first-seen time.</item>
    /// <item>M2-20: rows of one read that share a key are folded first (seeks and scans summed, the higher Score's impact,
    /// cost, score and spelling kept), so the entry counts one poll.</item>
    /// <item>M2-1: a new key is inserted. M2-2: same start, counters not lower: the open segment moves. M2-3: same start,
    /// seeks+scans lower than stored (cleared and suggested again between reads): the open segment closes into Prior.
    /// M2-4: a different start (a restart): the open segment closes, StartsSeen+1.</item>
    /// <item>M2-5: absent from a COMPLETE read in the SAME start as its CurStartRaw: deleted (I3). M2-6, M2-21: absent from a
    /// read that is not Complete: kept unchanged. M2-7, M2-9: absent across a start change: kept unchanged (I1).</item>
    /// <item>M2-16: the cap, computed here; the store executes the delete list only.</item>
    /// </list>
    /// KNOWN LIMIT M2-14: a restart of one DATABASE with the instance up (OFFLINE/ONLINE, restore, AUTO_CLOSE, an availability
    /// group role change) empties that database's suggestions in the same instance start, so it reads exactly like a table
    /// change and its entries are deleted; they return as new when suggested again.
    /// KNOWN LIMIT M2-14b (believed, from Microsoft's documentation; checked by hand in the lane's live probe): an index
    /// REBUILD on the table with the instance up clears the table's missing-index requests, so it too reads as a table
    /// change: the entries are deleted at the next complete read and return as new (first seen and the read count start
    /// again).
    /// KNOWN LIMIT M2-23: a run id that comes back to one seen before (a listener fails over and back) is a start change
    /// each time, so totals and StartsSeen over-count.
    /// </summary>
    public static MissingIndexMerge Apply(string server, IEnumerable<MissingIndexHistoryEntry>? stored, MissingIndexSnapshot snapshot)
    {
        if (snapshot is null || string.IsNullOrEmpty(snapshot.StartRaw)) return MissingIndexMerge.None;   // M2-19
        if (stored is null) return MissingIndexMerge.None;   // M2-17b: the store could not be read; null is unknown, not empty
        var run = snapshot.StartRaw!;
        var now = AsUtc(snapshot.ServerUtcNow);

        var byKey = new Dictionary<MissingIndexKey, MissingIndexHistoryEntry>(MissingIndexKey.Comparer);
        foreach (var e in stored)
            if (e is not null) byKey[e.Key] = e;

        var upserts = new List<MissingIndexHistoryEntry>();
        var deletes = new List<MissingIndexKey>();
        var inRead = new HashSet<MissingIndexKey>(MissingIndexKey.Comparer);
        var inserted = 0;

        foreach (var f in Fold(server, snapshot.Rows))
        {
            inRead.Add(f.Key);
            if (!byKey.TryGetValue(f.Key, out var e))
            {
                inserted++;
                upserts.Add(new MissingIndexHistoryEntry                                                 // M2-1
                {
                    Key = f.Key,
                    FirstSeenUtc = now,
                    LastSeenUtc = now,
                    Polls = 1,
                    StartsSeen = 1,
                    CurStartRaw = run,
                    CurSeeks = f.Seeks,
                    CurScans = f.Scans,
                    PriorSeeks = 0,
                    PriorScans = 0,
                    AvgImpact = f.AvgImpact,
                    AvgTotalUserCost = f.AvgTotalUserCost,
                    LastScore = f.Score,
                });
                continue;
            }

            var sameStart = string.Equals(e.CurStartRaw, run, StringComparison.Ordinal);
            // M2-4 (a restart) or M2-3 (the counters went down inside one start): the open segment closes into Prior.
            var newSegment = !sameStart || f.Seeks + f.Scans < e.CurSeeks + e.CurScans;
            upserts.Add(e with
            {
                Key = f.Key,
                LastSeenUtc = now,
                Polls = e.Polls + 1,
                StartsSeen = sameStart ? e.StartsSeen : e.StartsSeen + 1,
                CurStartRaw = run,
                CurSeeks = f.Seeks,
                CurScans = f.Scans,
                PriorSeeks = newSegment ? e.PriorSeeks + e.CurSeeks : e.PriorSeeks,
                PriorScans = newSegment ? e.PriorScans + e.CurScans : e.PriorScans,
                AvgImpact = f.AvgImpact,
                AvgTotalUserCost = f.AvgTotalUserCost,
                LastScore = f.Score,
            });
        }

        foreach (var e in byKey.Values)
        {
            if (inRead.Contains(e.Key)) continue;
            // I3, M2-5: only a COMPLETE read in the SAME start retires. Not Complete (M2-6, M2-6c, M2-21) or a different
            // start (M2-7, M2-9): kept unchanged.
            if (snapshot.Complete && string.Equals(e.CurStartRaw, run, StringComparison.Ordinal))
                deletes.Add(e.Key);
        }

        // M2-16, the cap: keys NOT in this read are evicted, oldest LastSeenUtc first, until MaxEntriesPerServer remain.
        var remaining = byKey.Count - deletes.Count + inserted;
        if (remaining > MaxEntriesPerServer)
        {
            var deleted = new HashSet<MissingIndexKey>(deletes, MissingIndexKey.Comparer);
            var evictable = byKey.Values
                .Where(e => !inRead.Contains(e.Key) && !deleted.Contains(e.Key))
                .OrderBy(e => e.LastSeenUtc)
                .ThenBy(e => e.FirstSeenUtc)
                .ThenBy(e => e.Key.ToString(), StringComparer.OrdinalIgnoreCase);
            foreach (var e in evictable)
            {
                if (remaining <= MaxEntriesPerServer) break;
                deletes.Add(e.Key);
                remaining--;
            }
        }

        return new MissingIndexMerge(upserts, deletes);
    }

    private readonly record struct Folded(MissingIndexKey Key, long Seeks, long Scans, double AvgImpact, double AvgTotalUserCost, double Score);

    /// <summary>M2-20: one entry per key in this read, in read order.</summary>
    private static List<Folded> Fold(string server, IReadOnlyList<MissingIndexSnapshotRow>? rows)
    {
        var order = new List<MissingIndexKey>();
        var map = new Dictionary<MissingIndexKey, Folded>(MissingIndexKey.Comparer);
        foreach (var r in rows ?? Array.Empty<MissingIndexSnapshotRow>())
        {
            if (r is null) continue;
            var k = MissingIndexKey.Of(server, r);
            if (!map.TryGetValue(k, out var f))
            {
                map[k] = new Folded(k, r.UserSeeks, r.UserScans, r.AvgImpact, r.AvgTotalUserCost, r.Score);
                order.Add(k);
                continue;
            }
            var higher = r.Score > f.Score;
            map[k] = new Folded(higher ? k : f.Key, f.Seeks + r.UserSeeks, f.Scans + r.UserScans,
                higher ? r.AvgImpact : f.AvgImpact, higher ? r.AvgTotalUserCost : f.AvgTotalUserCost, higher ? r.Score : f.Score);
        }
        return order.Select(k => map[k]).ToList();
    }

    internal static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
