/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// I2 (one safe round trip), lane healthcheck-single-batch-and-honest-online: the command the poll REALLY sends,
    /// captured by a fake connection, starts with SqlSessionSafety.DefaultPrefix, reads no SQLWATCH table and no
    /// sys.dm_tran_locks, isolates every section in its own TRY with sp_executesql, and is executed by ONE reader.
    /// The captured text is written beside the test assembly as healthcheck-batch.sql, so the live SQL proof runs exactly
/// what the product sends.
    /// </summary>
    public sealed class HealthCheckBatchTextTests
    {
        private static async Task<string> CapturedBatch()
        {
            var conn = new HealthCheckFakes.Connection(HealthCheckFakes.Measured());
            var svc = new HealthCheckService(new HealthCheckFakes.Factory(() => conn));
            await svc.GetHealthStatusAsync("batch-text");
            Assert.Single(conn.Executed);   // one ExecuteReader per poll
            return conn.Executed[0];
        }

        [Fact]
        public async Task The_poll_sends_one_command_that_starts_with_the_session_safety_prefix()
        {
            var text = await CapturedBatch();
            Assert.StartsWith(SqlSessionSafety.DefaultPrefix, text, StringComparison.Ordinal);

            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "healthcheck-batch.sql"), text);
        }

        [Fact]
        public async Task The_batch_reads_no_sqlwatch_table_and_no_lock_scan()
        {
            var text = await CapturedBatch();
            Assert.DoesNotContain("sqlwatch_", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("dm_tran_locks", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("sys.dm_os_waiting_tasks WHERE blocking_session_id > 0", text, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Every_section_is_isolated_and_returns_one_status_row()
        {
            var text = await CapturedBatch();
            var parts = HealthCheckService.BatchParts.Length;
            Assert.Equal(parts, Regex.Matches(text, @"BEGIN TRY\s+EXEC sys\.sp_executesql N'").Count);
            Assert.Equal(parts, Regex.Matches(text, @"BEGIN CATCH\s+SELECT @e = ERROR_NUMBER\(\), @m = ERROR_MESSAGE\(\);").Count);
            foreach (var (_, name) in HealthCheckService.BatchParts)
                Assert.Contains($"SELECT N'{name}' AS part, @e AS error_number, @m AS error_message", text, StringComparison.Ordinal);
        }
    }
}
