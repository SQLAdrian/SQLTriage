/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-2 (lane cache-key-narrower-than-its-rows): every product SQL string literal that contains
    /// <c>INSERT OR REPLACE INTO &lt;table&gt;</c> names a table that appears in <see cref="ReviewedTables"/>,
    /// each entry with a one-line reason why that table's key covers one row of one capture.
    /// This is a TRIPWIRE, not a guarantee: it proves each INSERT OR REPLACE table was reviewed once, not that its writer can never emit two rows with one key
    /// (CLAUDE.md generation rule 2).
    /// </summary>
    public class CacheKeyRowIdentityCensusTests
    {
        private readonly ITestOutputHelper _out;

        public CacheKeyRowIdentityCensusTests(ITestOutputHelper output) => _out = output;

        private static readonly string[] ProductRecursiveRoots =
        {
            "Data",
            "Cli",
            "Pages",
            "Components",
            "Mcp",
        };

        private static readonly Regex InsertOrReplaceTablePattern = new(
            @"\bINSERT\s+OR\s+REPLACE\s+INTO\s+([A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        internal static readonly Dictionary<string, string> ReviewedTables = new(StringComparer.OrdinalIgnoreCase)
        {
            ["cache_timeseries"] = "UNTESTED: unique only if every TimeSeries panel query emits unique (Time, Series); desk queue item cache-timeseries-series-unique-per-time",
            ["cache_stat"] = "SqliteCacheStore.cs:732 (key :238): UpsertStatValueAsync writes one single StatValue row per (query_id, instance_key) call; latest value wins.",
            ["cache_datatable"] = "SqliteCacheStore.cs:828 (key :264): UpsertDataTableAsync serializes the whole DataTable as one JSON blob per (query_id, instance_key); latest snapshot wins.",
            ["cache_metadata"] = "SqliteCacheStore.cs:910 (key :286): SetLastFetchTimeAsync writes one last_fetch high-water-mark row per (query_id, instance_key); latest timestamp wins.",
            ["metric_history"] = "SqliteCacheStore.cs:1390 (key :342): AppendMetricHistoryAsync downsamples into bucket_utc per (query_id, instance_key, bucket_utc, series); later sample in same bucket intentionally replaces earlier (:1370).",
            ["alert_raw_samples"] = "SqliteCacheStore.cs:481 (key :424): SaveLastRawSampleAsync writes one previous cumulative-counter reading per (alert_id, server_name) for next cycle's rate delta.",
            ["alert_baseline_samples"] = "AlertBaselineService.cs:1055 (key SqliteCacheStore.cs:299): PersistSampleAsync writes one sample row per call keyed by (alert_id, server_name, sampled_at).",
            ["alert_baseline_stats"] = "AlertBaselineService.cs:1082 (key SqliteCacheStore.cs:327): PersistStatsAsync writes one computed baseline statistics row per (alert_id, server_name); latest recomputation replaces prior stats.",
            ["cache_metrics"] = "CacheMetricsService.cs:227 (key :63): PersistToStorageAsync writes one snapshot row per call keyed by (session_id, recorded_at, time_period).",
            ["consolidation_samples"] = "ConsolidationHistoryStore.cs:103 (key :78): SaveSamplesAsync writes one row per (server_name, recorded_at) from ConsolidationCollector.cs:179-198; reason UNTESTED whether ProbeEstateAsync can ever return duplicate ServerName in one tick.",
            ["consolidation_collector_config"] = "ConsolidationHistoryStore.cs:185 (key :82): SetConfig writes one value per config key k; latest setting wins.",
            ["consolidation_server_collection"] = "ConsolidationHistoryStore.cs:215 (key :83): SetServerCollection writes one enabled flag per server_name; latest flag wins.",
            ["missing_index_history"] = "MissingIndexHistoryStore.SaveAsync (key: the suggestion identity, MissingIndexKey, PRIMARY KEY NOCASE): one row per suggestion identity, MissingIndexHistory.Apply folds the rows of one read to one key first (M2-20); replace is the intended upsert.",
            ["snapshots"] = "CodeHotspotsCacheService.cs:531 (key :403): WriteSnapshot pre-merges duplicate (sql_handle_hex, statement_start_offset, db_key) rows at :480-513 before insert (Guard: CodeHotspotsPlanMergeTests).",
            ["health_score_history"] = "GovernanceHistoryService.cs:969 (unique index :178): RecordHealthScore writes one daily score row per (server_name, recorded_date); same-day re-run intentionally overwrites earlier value (:957).",
            ["baseline_check_results"] = "GovernanceHistoryService.cs:1164 (key :211): INV-1 de-duplicates input results by non-blank CheckId (Ordinal, newest ExecutedAt wins) at the top of RecordBaseline before computing header counts and inserting rows.",
            ["wait_stats_hourly"] = "HistoricalPerformanceService.cs:266 (key :106): RollupHourlyAsync INSERT ... SELECT groups by (server_name, hour_utc, wait_type) at :278, matching the primary key.",
            ["wait_stats_daily"] = "HistoricalPerformanceService.cs:319 (key :119): RollupDailyAsync INSERT ... SELECT groups by (server_name, day_utc, wait_type) at :330, matching the primary key.",
            ["cpu_hourly"] = "HistoricalPerformanceService.CpuHourlyRollupSql (key in CpuSchemaSql: server_name, hour_utc): WriteCpuSamples runs it once per touched hour with that hour's key and one server's rows, GROUP BY server_name, so one row per key; a re-run replaces the hour with its full re-aggregate from cpu_history.",
            ["cpu_daily"] = "HistoricalPerformanceService.CpuDailyRollupSql (key in CpuSchemaSql: server_name, day_utc): WriteCpuSamples runs it once per touched UTC day with that day's key over one server's cpu_hourly rows, GROUP BY server_name, so one row per key; a re-run replaces the day with its full re-aggregate.",
            ["cpu_ring_mark"] = "HistoricalPerformanceService.CpuMarkWriteSql (key in CpuSchemaSql: server_name): WriteCpuSamples writes one VALUES row per call for its one server, the run and the highest ring timestamp of that read; a replace is the intended newer mark, read back in the same transaction by the next write.",
            ["drive_io_hourly"] = "HistoricalPerformanceService.DriveHourlyRollupSql (key in DriveSchemaSql: server_name, hour_utc, volume): WriteDriveSample runs it once for the hour its read is in, with that hour's key and one server's drive_io_history rows, GROUP BY server_name, volume, so one row per key; a re-run replaces each volume's hour with its full re-aggregate.",
            ["drive_io_daily"] = "HistoricalPerformanceService.DriveDailyRollupSql (key in DriveSchemaSql: server_name, day_utc, volume): WriteDriveSample runs it once for the UTC day its read is in, with that day's key over one server's drive_io_hourly rows, GROUP BY server_name, volume, so one row per key; a re-run replaces each volume's day with its full re-aggregate.",
            ["performance_baselines"] = "PerformanceBaselineService.cs:174 (key :96): LearnBaselineAsync groups hourly rows by (DayOfWeek, HourOfDay) at :142 for a single (serverName, waitType) before inserting.",
            ["wait_stats_history"] = "WaitStatsHistoryService.cs:144 (key :98): WaitStatsService.GetSnapshotAsync (:196, :257) keys current waits by wait_type in a dictionary and emits at most one WaitDelta per wait_type per snapshot_id. The compacted 5-minute rows (CompactOld, lane wait-history-five-minute-sums) are a plain INSERT with the deterministic snapshot_id b5:<bucket epoch>, one per wait type per bucket, never INSERT OR REPLACE (F15).",
        };

        private static bool HasBuildOutputSegment(string fullPath, string rootFullName)
        {
            var rel = Path.GetRelativePath(rootFullName, fullPath);
            var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return parts.Any(p =>
                string.Equals(p, "bin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "obj", StringComparison.OrdinalIgnoreCase));
        }

        internal static List<string> ProductCSharpFiles(DirectoryInfo root)
        {
            var files = new List<string>();

            foreach (var relDir in ProductRecursiveRoots)
            {
                var dirPath = Path.Combine(root.FullName, relDir);
                if (!Directory.Exists(dirPath)) continue;

                files.AddRange(Directory
                    .EnumerateFiles(dirPath, "*.cs", SearchOption.AllDirectories)
                    .Where(f => !HasBuildOutputSegment(f, root.FullName)));
            }

            files.AddRange(Directory
                .EnumerateFiles(root.FullName, "*.cs", SearchOption.TopDirectoryOnly)
                .Where(f => !HasBuildOutputSegment(f, root.FullName)));

            return files;
        }

        private static bool IsStringLiteralOrInterpolatedText(SyntaxToken token)
        {
            var kind = token.Kind();
            return kind == SyntaxKind.StringLiteralToken
                || kind == SyntaxKind.SingleLineRawStringLiteralToken
                || kind == SyntaxKind.MultiLineRawStringLiteralToken
                || kind == SyntaxKind.InterpolatedStringTextToken;
        }

        internal static Dictionary<string, List<string>> ScanInsertOrReplaceTables(DirectoryInfo root)
        {
            var found = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in ProductCSharpFiles(root))
            {
                var relPath = Path.GetRelativePath(root.FullName, file).Replace('\\', '/');
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), DdlHoleProvenance.ParseOptions, file);
                foreach (var token in tree.GetRoot().DescendantTokens())
                {
                    if (!IsStringLiteralOrInterpolatedText(token)) continue;
                    var text = token.ValueText;
                    if (string.IsNullOrEmpty(text)) continue;

                    foreach (Match match in InsertOrReplaceTablePattern.Matches(text))
                    {
                        var table = match.Groups[1].Value;
                        var line = token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                        if (!found.TryGetValue(table, out var sites))
                        {
                            sites = new List<string>();
                            found[table] = sites;
                        }
                        sites.Add($"{relPath}:{line}");
                    }
                }
            }

            return found;
        }

        [Fact]
        public void Every_InsertOrReplace_Table_In_Product_Code_Matches_The_Reviewed_List()
        {
            var root = RawPassedScan.RepoRoot();
            var inCode = ScanInsertOrReplaceTables(root);

            foreach (var kv in inCode.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                _out.WriteLine($"{kv.Key} -> {string.Join(", ", kv.Value)}");

            var unreviewed = inCode.Keys
                .Where(t => !ReviewedTables.ContainsKey(t))
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .Select(t => $"{t} ({string.Join(", ", inCode[t])})")
                .ToList();

            var orphan = ReviewedTables.Keys
                .Where(t => !inCode.ContainsKey(t))
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var blankReason = ReviewedTables
                .Where(kv => string.IsNullOrWhiteSpace(kv.Value))
                .Select(kv => kv.Key)
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList();

            Assert.True(
                unreviewed.Count == 0 && orphan.Count == 0 && blankReason.Count == 0,
                "INV-2 CacheKeyRowIdentityCensusTests failed.\n" +
                (unreviewed.Count > 0 ? "unreviewed INSERT OR REPLACE table(s) in product code: " + string.Join("; ", unreviewed) + "\n" : "") +
                (orphan.Count > 0 ? "orphan entry in ReviewedTables (not found in product code): " + string.Join(", ", orphan) + "\n" : "") +
                (blankReason.Count > 0 ? "blank reason in ReviewedTables: " + string.Join(", ", blankReason) : ""));
        }
    }
}
