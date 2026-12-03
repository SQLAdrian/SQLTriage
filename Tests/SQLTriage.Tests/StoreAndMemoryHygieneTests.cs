/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Caching;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Hygiene tests for SQLite cache schema cleanup (dead page_size pragma removal and
    /// duplicate index removal) and <see cref="MemoryMonitorService"/> working-set reads.
    /// </summary>
    public sealed class StoreAndMemoryHygieneTests : IDisposable
    {
        private readonly string _tempDir;

        public StoreAndMemoryHygieneTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "store-hygiene-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* test cleanup */ }
        }

        [Fact]
        public void SqliteCacheStore_DropsRedundantBaselineIndex_AndReopensCleanly()
        {
            var dbPath = Path.Combine(_tempDir, "cache-hygiene.db");

            using (var store = new liveQueriesCacheStore(dbPath: dbPath))
            {
                using var conn = store.CreateExternalConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='alert_baseline_samples';";
                var indexes = new List<string>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    indexes.Add(reader.GetString(0));

                Assert.DoesNotContain("idx_baseline_alert_server", indexes);
                Assert.Contains("idx_baseline_fetched_at", indexes);
            }

            // Re-open the encrypted cache store to ensure schema init left SQLCipher header valid.
            using (var reopened = new liveQueriesCacheStore(dbPath: dbPath))
            using (var conn2 = reopened.CreateExternalConnection())
            using (var cmd2 = conn2.CreateCommand())
            {
                cmd2.CommandText = "SELECT COUNT(*) FROM alert_baseline_samples;";
                Assert.Equal(0L, Convert.ToInt64(cmd2.ExecuteScalar()));
            }
        }

        [Fact]
        public void MemoryMonitorService_SamplesEnvironmentWorkingSet_WithoutError()
        {
            using var monitor = new MemoryMonitorService(NullLogger<MemoryMonitorService>.Instance);
            var tickMethod = typeof(MemoryMonitorService).GetMethod(
                "CheckMemoryPressure",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(tickMethod);

            tickMethod!.Invoke(monitor, new object?[] { null, null! });
            Assert.True(monitor.CurrentMemoryUsage > 0);
        }

        /// <summary>
        /// The fix this class was written for (finding W1-02: the test above passes with it removed, because
        /// <c>Process.WorkingSet64</c> is also above zero): the 5-second tick must not open a <c>Process</c> handle it
        /// never disposes. Read from the method's syntax tree: a <c>GetCurrentProcess()</c> call in the tick that is
        /// not inside a <c>using</c> is the leak.
        /// </summary>
        [Fact]
        public void MemoryMonitorService_tick_opens_no_Process_handle_it_does_not_dispose()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Data", "MemoryMonitorService.cs");
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
            var tick = Assert.Single(root.DescendantNodes().OfType<MethodDeclarationSyntax>(), m => m.Identifier.ValueText == "CheckMemoryPressure");

            var leaks = tick.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(call => call.Expression is MemberAccessExpressionSyntax access && access.Name.Identifier.ValueText == "GetCurrentProcess")
                .Where(call => !call.Ancestors().TakeWhile(a => a != tick).Any(a =>
                    a is UsingStatementSyntax
                    || a is LocalDeclarationStatementSyntax local && local.UsingKeyword.IsKind(SyntaxKind.UsingKeyword)))
                .Select(call => call.ToString())
                .ToList();

            Assert.True(leaks.Count == 0,
                "MemoryMonitorService.CheckMemoryPressure opens a Process handle on every tick and never disposes it: "
                + string.Join(" | ", leaks) + ". Read Environment.WorkingSet, or dispose the Process.");
        }
    }
}
