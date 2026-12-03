/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public class HistoricalPerformanceServiceTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _dbPath;

        public HistoricalPerformanceServiceTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "histperf-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _dbPath = Path.Combine(_tempDir, "governance-history.db");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* test cleanup; ignore */ }
        }

        private HistoricalPerformanceService NewService(
            int rawRetentionDays = 14,
            int hourlyRetentionDays = 90,
            int dailyRetentionDays = 365)
            => new(NullLogger<HistoricalPerformanceService>.Instance,
                   rawRetentionDays: rawRetentionDays,
                   hourlyRetentionDays: hourlyRetentionDays,
                   dailyRetentionDays: dailyRetentionDays,
                   dbPath: _dbPath);

        // Insert raw wait-stats directly into the DB so rollup can aggregate them.
        private void SeedRawHistory(string server, DateTime hourUtc, string waitType, double waitMs, int count)
        {
            var connStr = $"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared";
            using var conn = SqliteCipherHelper.OpenEncrypted(connStr);
            using var cmd = conn.CreateCommand();

            // Ensure raw table exists (schema is created by HistoricalPerformanceService, but
            // this helper may run before the first service creation in some orderings).
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS wait_stats_history (
                    server_name  TEXT    NOT NULL,
                    recorded_at  TEXT    NOT NULL,
                    wait_type    TEXT    NOT NULL,
                    delta_wait_ms REAL   NOT NULL,
                    covered_seconds REAL
                );";
            cmd.ExecuteNonQuery();

            for (int i = 0; i < count; i++)
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = @"
                    INSERT INTO wait_stats_history (server_name, recorded_at, wait_type, delta_wait_ms)
                    VALUES (@s, @t, @w, @v)";
                // Stagger timestamps within the hour
                var ts = hourUtc.AddMinutes(i * (60.0 / count));
                ins.Parameters.AddWithValue("@s", server);
                ins.Parameters.AddWithValue("@t", ts.ToString("o"));
                ins.Parameters.AddWithValue("@w", waitType);
                ins.Parameters.AddWithValue("@v", waitMs);
                ins.ExecuteNonQuery();
            }
        }

        // ── Rollup: hourly ────────────────────────────────────────────────────

        [Fact]
        public async Task Rollup_PopulatesHourlyTable()
        {
            // Seed 5 raw rows for 2 hours ago (completed hour — rollup will pick it up).
            var twoHoursAgo = DateTime.UtcNow.Date.Add(
                TimeSpan.FromHours(DateTime.UtcNow.Hour - 2));

            // Create service first so schema is initialised, then seed.
            using var svc = NewService();
            SeedRawHistory("srv-rollup", twoHoursAgo, "PAGEIOLATCH_SH", 100, 5);

            await svc.RunRollupAsync(CancellationToken.None);

            var rows = svc.TryGetHourlyWaitStats("srv-rollup",
                twoHoursAgo.AddMinutes(-30), twoHoursAgo.AddHours(1).AddMinutes(30)).Value;

            Assert.NotEmpty(rows);
            var row = rows.First(r => r.WaitType == "PAGEIOLATCH_SH");
            Assert.Equal("srv-rollup", row.ServerName);
            Assert.InRange(row.AvgWaitMs, 99.0, 101.0);
        }

        // ── Rollup: daily ─────────────────────────────────────────────────────

        [Fact]
        public async Task Rollup_PopulatesDailyTable()
        {
            // Seed hourly rows for yesterday by inserting directly into wait_stats_hourly.
            var yesterday = DateTime.UtcNow.Date.AddDays(-1);
            var connStr = $"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared";

            using var svc = NewService(); // ensures schema

            using (var conn = SqliteCipherHelper.OpenEncrypted(connStr))
            {
                for (int h = 0; h < 3; h++)
                {
                    using var cmd = conn.CreateCommand();
                    var hourKey = yesterday.AddHours(h).ToString("o");
                    cmd.CommandText = @"
                        INSERT OR REPLACE INTO wait_stats_hourly
                            (server_name, hour_utc, wait_type, avg_wait_time_ms, max_wait_time_ms, sample_count)
                        VALUES (@s, @h, @w, @avg, @max, @sc)";
                    cmd.Parameters.AddWithValue("@s", "srv-daily");
                    cmd.Parameters.AddWithValue("@h", hourKey);
                    cmd.Parameters.AddWithValue("@w", "CXPACKET");
                    cmd.Parameters.AddWithValue("@avg", 50.0);
                    cmd.Parameters.AddWithValue("@max", 200.0);
                    cmd.Parameters.AddWithValue("@sc", 10);
                    cmd.ExecuteNonQuery();
                }
            }

            await svc.RunRollupAsync(CancellationToken.None);

            var rows = svc.GetDailyWaitStats("srv-daily",
                yesterday.AddDays(-1), yesterday.AddDays(1)).Value;

            Assert.NotEmpty(rows);
            var row = rows.First(r => r.WaitType == "CXPACKET");
            Assert.Equal("srv-daily", row.ServerName);
            Assert.InRange(row.AvgWaitMs, 49.0, 51.0);
        }

        // ── Retention purge ──────────────────────────────────────────────────

        [Fact]
        public async Task RetentionPurge_RemovesBeyondConfiguredDays()
        {
            // Use 1-day hourly retention.  Seed a row 2 days old in the hourly table.
            var connStr = $"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared";

            using var svc = NewService(rawRetentionDays: 1, hourlyRetentionDays: 1, dailyRetentionDays: 1);

            var oldHour = DateTime.UtcNow.AddDays(-2).ToString("o");

            using (var conn = SqliteCipherHelper.OpenEncrypted(connStr))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT OR REPLACE INTO wait_stats_hourly
                        (server_name, hour_utc, wait_type, avg_wait_time_ms, max_wait_time_ms, sample_count)
                    VALUES ('srv-purge', @h, 'LCK_M_X', 300.0, 500.0, 5)";
                cmd.Parameters.AddWithValue("@h", oldHour);
                cmd.ExecuteNonQuery();
            }

            // Confirm row is present before purge
            var before = svc.TryGetHourlyWaitStats("srv-purge",
                DateTime.UtcNow.AddDays(-3), DateTime.UtcNow.AddDays(1)).Value;
            Assert.NotEmpty(before);

            // RunRollupAsync calls PurgeAsync internally
            await svc.RunRollupAsync(CancellationToken.None);

            var after = svc.TryGetHourlyWaitStats("srv-purge",
                DateTime.UtcNow.AddDays(-3), DateTime.UtcNow.AddDays(1)).Value;
            Assert.Empty(after);
        }

        // ── INV-2 (lane desktop-service-folder-hang, 2026-10-09): bounded catch-up ─────────────────
        // A fixed clock (UtcNow seam) makes every boundary below exact. "Now" = 2026-10-09 12:30 UTC, so the
        // last completed hour is 11:00 and the cutoff (exclusive) is 12:00.

        private static readonly DateTime FixedNow = new(2026, 10, 9, 12, 30, 0, DateTimeKind.Utc);

        private static DateTime U(int month, int day, int hour) => new(2026, month, day, hour, 0, 0, DateTimeKind.Utc);

        private HistoricalPerformanceService FixedClockService(int hourlyRetentionDays = 90)
        {
            var svc = NewService(hourlyRetentionDays: hourlyRetentionDays);
            svc.UtcNow = () => FixedNow;
            return svc;
        }

        private void SeedHourly(string server, DateTime hourUtc, string waitType, double avg, int samples)
        {
            var connStr = $"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared";
            using var conn = SqliteCipherHelper.OpenEncrypted(connStr);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT OR REPLACE INTO wait_stats_hourly
                    (server_name, hour_utc, wait_type, avg_wait_time_ms, max_wait_time_ms, sample_count)
                VALUES (@s, @h, @w, @avg, @avg, @sc)";
            cmd.Parameters.AddWithValue("@s", server);
            cmd.Parameters.AddWithValue("@h", hourUtc.ToString("o"));
            cmd.Parameters.AddWithValue("@w", waitType);
            cmd.Parameters.AddWithValue("@avg", avg);
            cmd.Parameters.AddWithValue("@sc", samples);
            cmd.ExecuteNonQuery();
        }

        private void SeedDaily(string server, DateTime dayUtc, string waitType, double avg, int samples)
        {
            var connStr = $"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared";
            using var conn = SqliteCipherHelper.OpenEncrypted(connStr);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT OR REPLACE INTO wait_stats_daily
                    (server_name, day_utc, wait_type, avg_wait_time_ms, max_wait_time_ms, sample_count)
                VALUES (@s, @d, @w, @avg, @avg, @sc)";
            cmd.Parameters.AddWithValue("@s", server);
            cmd.Parameters.AddWithValue("@d", dayUtc.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("@w", waitType);
            cmd.Parameters.AddWithValue("@avg", avg);
            cmd.Parameters.AddWithValue("@sc", samples);
            cmd.ExecuteNonQuery();
        }

        private static bool HasHour(HistoricalPerformanceService svc, string server, DateTime hour) =>
            svc.TryGetHourlyWaitStats(server, hour.AddMinutes(-1), hour.AddMinutes(1)).Value.Any(r => r.HourUtc == hour);

        [Fact]
        public async Task Watermark_hourly_table_non_empty_reads_only_raw_at_or_after_watermark_minus_2h()
        {
            using var svc = FixedClockService();
            SeedHourly("srv-wm", U(10, 7, 10), "W1", 1, 1);              // watermark 10-07 10:00 -> start 08:00
            SeedRawHistory("srv-wm", U(10, 7, 5), "W1", 10, 2);          // before the start: must NOT be read
            SeedRawHistory("srv-wm", U(10, 7, 9), "W1", 10, 2);          // inside the margin: read
            SeedRawHistory("srv-wm", U(10, 9, 11), "W1", 10, 2);         // last completed hour: read

            await svc.RunRollupAsync(CancellationToken.None);

            Assert.False(HasHour(svc, "srv-wm", U(10, 7, 5)), "raw older than watermark-2h was re-aggregated");
            Assert.True(HasHour(svc, "srv-wm", U(10, 7, 9)));
            Assert.True(HasHour(svc, "srv-wm", U(10, 9, 11)));
        }

        [Fact]
        public async Task Empty_hourly_table_starts_at_the_oldest_raw_row_one_transaction_per_utc_day()
        {
            using var svc = FixedClockService();
            SeedRawHistory("srv-empty", U(10, 4, 3), "W1", 10, 2);
            SeedRawHistory("srv-empty", U(10, 9, 11), "W1", 10, 2);

            await svc.RunRollupAsync(CancellationToken.None);

            Assert.True(HasHour(svc, "srv-empty", U(10, 4, 3)));
            Assert.True(HasHour(svc, "srv-empty", U(10, 9, 11)));
            // 10-04 03:00 .. 10-09 12:00 spans six UTC days: 4, 5, 6, 7, 8, 9.
            Assert.Equal(6, svc.LastHourlyTransactionCount);
        }

        [Fact]
        public async Task Three_day_catch_up_commits_at_least_three_transactions()
        {
            using var svc = FixedClockService();
            SeedRawHistory("srv-3d", U(10, 6, 0), "W1", 10, 3);
            SeedRawHistory("srv-3d", U(10, 7, 12), "W1", 10, 3);
            SeedRawHistory("srv-3d", U(10, 8, 23), "W1", 10, 3);

            await svc.RunRollupAsync(CancellationToken.None);

            Assert.True(svc.LastHourlyTransactionCount >= 3, $"committed {svc.LastHourlyTransactionCount} transaction(s)");
            Assert.Equal(4, svc.LastHourlyTransactionCount); // days 6, 7, 8 and 9 (to the 12:00 cutoff)
            Assert.True(HasHour(svc, "srv-3d", U(10, 6, 0)));
            Assert.True(HasHour(svc, "srv-3d", U(10, 7, 12)));
            Assert.True(HasHour(svc, "srv-3d", U(10, 8, 23)));
        }

        [Fact]
        public async Task Daily_rollup_re_aggregates_only_the_days_the_hourly_window_touched()
        {
            using var svc = FixedClockService();
            SeedHourly("srv-day", U(9, 20, 10), "W1", 50, 10);
            SeedDaily("srv-day", U(9, 20, 0), "W1", 999, 1);              // sentinel: an untouched day keeps it
            SeedHourly("srv-day", U(10, 8, 10), "W1", 70, 10);           // watermark 10-08 10:00

            await svc.RunRollupAsync(CancellationToken.None);

            var old = svc.GetDailyWaitStats("srv-day", U(9, 20, 0), U(9, 20, 0)).Value.Single();
            Assert.Equal(999, old.AvgWaitMs);
            var touched = svc.GetDailyWaitStats("srv-day", U(10, 8, 0), U(10, 8, 0)).Value.Single();
            Assert.InRange(touched.AvgWaitMs, 69.9, 70.1);
            Assert.Equal("2026-10-08", svc.LastDailyFromDay);
        }

        [Fact]
        public async Task A_future_dated_hourly_row_does_not_stall_the_rollup()
        {
            using var svc = FixedClockService();
            SeedHourly("srv-fut", U(10, 20, 0), "W1", 1, 1);             // clock skew: 11 days ahead
            SeedRawHistory("srv-fut", U(10, 9, 11), "W1", 10, 2);

            await svc.RunRollupAsync(CancellationToken.None);

            Assert.True(HasHour(svc, "srv-fut", U(10, 9, 11)), "watermark not clamped to the cutoff");
        }

        [Fact]
        public async Task A_day_partly_beyond_hourly_retention_keeps_its_daily_row()
        {
            // Hourly retention 2 d: the hourly purge cuts at 10-07 12:30, so 10-07 is part-purged and 10-08 is
            // the first whole day. The watermark (10-07 13:00 - 2 h) puts 10-07 inside the hourly window.
            using var svc = FixedClockService(hourlyRetentionDays: 2);
            SeedHourly("srv-edge", U(10, 7, 13), "W1", 10, 1);           // the surviving part of 10-07
            SeedDaily("srv-edge", U(10, 7, 0), "W1", 999, 24);            // the whole-day row

            await svc.RunRollupAsync(CancellationToken.None);

            var row = svc.GetDailyWaitStats("srv-edge", U(10, 7, 0), U(10, 7, 0)).Value.Single();
            Assert.Equal(999, row.AvgWaitMs);
            Assert.Equal(24, row.SampleCount);
            Assert.Equal("2026-10-08", svc.LastDailyFromDay);
        }
    }
}
