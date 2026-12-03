/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Item governance-history-db-classed-emptyok-holds-chain-and-baselines (lane gemini-tables-build batch 2,
    ///
    /// <para>INVARIANT: governance-history.db holds the report integrity chain and the frozen baselines, so a lost
    /// cipher key never hands it back empty, and no reader turns the refusal into "no baseline yet" or a freshly
    /// frozen baseline. Producer shape: a store encrypted under a key this install does not hold, which is what a
    /// DPAPI unwrap fault, a deleted key file or a wrong-length key leaves on disk (shape table rows 2-4; the same
    /// fixture SqliteCipherReinitTests.CreateForeignKeyedDatabase uses).</para>
    /// </summary>
    public class GovernanceHistoryKeyLossTests : IDisposable
    {
        private readonly string _dir =
            Path.Combine(Path.GetTempPath(), "sqlt-gov-keyloss-" + Guid.NewGuid().ToString("N"));

        private static readonly byte[] PlainHeader = System.Text.Encoding.ASCII.GetBytes("SQLite format 3\0");

        /// <summary>A 32-byte key this process does not hold.</summary>
        private const string ForeignHexKey =
            "A1B2C3D4E5F60718293A4B5C6D7E8F90A1B2C3D4E5F60718293A4B5C6D7E8F90";

        public GovernanceHistoryKeyLossTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { SqliteConnection.ClearAllPools(); } catch { /* teardown */ }
            try { Directory.Delete(_dir, recursive: true); } catch { /* teardown */ }
        }

        /// <summary>A real SQLCipher file named governance-history.db under a key this process does not hold.</summary>
        private string CreateForeignKeyedHistoryStore(string subDir)
        {
            var dir = Path.Combine(_dir, subDir);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "governance-history.db");
            using (var conn = new SqliteConnection($"Data Source={path}"))
            {
                conn.Open();
                using (var key = conn.CreateCommand())
                {
                    key.CommandText = $"PRAGMA key = \"x'{ForeignHexKey}'\";";
                    key.ExecuteNonQuery();
                }
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "CREATE TABLE baselines (id INTEGER PRIMARY KEY, server_name TEXT, is_active INTEGER);" +
                    "INSERT INTO baselines (server_name, is_active) VALUES ('SRV1', 1);";
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            // The input must BE what it is named after: not a plain file the provider wrote without the key.
            Assert.NotEqual(PlainHeader, File.ReadAllBytes(path).Take(PlainHeader.Length).ToArray());
            return path;
        }

        // Filtered in code, not by a "governance-history.db.*" pattern: on Windows that pattern also matches the
        // store itself (a name with no further extension), which is the one file that must still be there.
        private static string[] Leftovers(string dir) =>
            Directory.GetFiles(dir)
                .Where(p =>
                {
                    var n = Path.GetFileName(p);
                    return n.StartsWith("governance-history.db.", StringComparison.OrdinalIgnoreCase)
                        || n.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
                })
                .ToArray();

        private static CheckResult Chk(string id, bool passed) => new()
        {
            CheckId = id, CheckName = id + " name", Category = "Security", Severity = "High", Passed = passed,
        };

        [Fact]
        public void A_lost_key_stops_and_says_so_instead_of_wiping()
        {
            var path = CreateForeignKeyedHistoryStore("start");
            var original = File.ReadAllBytes(path);

            // The service starts (no throw out of the constructor, so the app starts too).
            using var svc = new GovernanceHistoryService(
                NullLogger<GovernanceHistoryService>.Instance, retentionDays: 365, dbDir: Path.GetDirectoryName(path));

            // Could not verify: neither a tamper finding nor an intact chain.
            Assert.Null(svc.IntegrityBroken);

            // The file is where it was, byte for byte, with nothing set aside and no replacement built.
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Empty(Leftovers(Path.GetDirectoryName(path)!));

            // The baseline read says "could not read, the store was refused", never "no baseline".
            var lookup = svc.LookupActiveBaseline("SRV1");
            Assert.Equal(BaselineReadState.CouldNotRead, lookup.State);
            Assert.True(lookup.StoreRefused);
            Assert.Null(lookup.Baseline);
        }

        [Fact]
        public void A_lost_key_never_freezes_a_new_first_baseline()
        {
            var path = CreateForeignKeyedHistoryStore("freeze");
            var original = File.ReadAllBytes(path);
            using var svc = new GovernanceHistoryService(
                NullLogger<GovernanceHistoryService>.Instance, retentionDays: 365, dbDir: Path.GetDirectoryName(path));

            // A full run's freeze (CheckExecutionService.MaybeFreezeFirstBaseline calls exactly this).
            var compositeAsked = false;
            var outcome = svc.FreezeFirstBaselineIfNone(
                "SRV1", () => { compositeAsked = true; return 50; }, new[] { Chk("SQLT-A", true), Chk("SQLT-B", false) });

            Assert.Equal(FirstBaselineFreeze.CouldNotRead, outcome);
            Assert.False(compositeAsked); // no freeze was even attempted
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Empty(Leftovers(Path.GetDirectoryName(path)!));
        }

        [Fact]
        public void A_readable_store_freezes_the_first_baseline_once()
        {
            // Positive control: without it the test above could pass because the freeze never runs at all.
            var dir = Path.Combine(_dir, "healthy");
            Directory.CreateDirectory(dir);
            using var svc = new GovernanceHistoryService(
                NullLogger<GovernanceHistoryService>.Instance, retentionDays: 365, dbDir: dir);
            var results = new[] { Chk("SQLT-A", true), Chk("SQLT-B", false) };

            Assert.Equal(BaselineReadState.None, svc.LookupActiveBaseline("SRV1").State);
            Assert.Equal(FirstBaselineFreeze.Frozen, svc.FreezeFirstBaselineIfNone("SRV1", () => 50, results));

            var found = svc.LookupActiveBaseline("SRV1");
            Assert.Equal(BaselineReadState.Found, found.State);
            Assert.False(found.StoreRefused);
            Assert.NotNull(found.Baseline);

            Assert.Equal(FirstBaselineFreeze.AlreadyFrozen, svc.FreezeFirstBaselineIfNone("SRV1", () => 60, results));
        }

        [Fact]
        public void A_refused_store_logs_one_error_per_process_and_every_open_still_throws()
        {
            // C1-M1: wait-stats snapshots open this file every 30 s per server. Each refused open used to re-probe
            // (a process-wide ClearAllPools) and write a ~900-char Error line.
            var path = CreateForeignKeyedHistoryStore("latch");
            var captured = new CapturingSink();
            var previousLogger = Serilog.Log.Logger;
            Serilog.Log.Logger = new Serilog.LoggerConfiguration()
                .MinimumLevel.Verbose().WriteTo.Sink(captured).CreateLogger();
            Exception first, second;
            try
            {
                first = Assert.ThrowsAny<Exception>(() => SqliteCipherHelper.OpenEncrypted($"Data Source={path}"));
                second = Assert.ThrowsAny<Exception>(() => SqliteCipherHelper.OpenEncrypted($"Data Source={path}"));
            }
            finally
            {
                Serilog.Log.Logger = previousLogger;
            }

            Assert.IsType<SqliteCipherHelper.StoreRefusedException>(first);
            Assert.IsType<SqliteCipherHelper.StoreRefusedException>(second);
            Assert.Equal(first.Message, second.Message);

            var errors = captured.Snapshot(Serilog.Events.LogEventLevel.Error);
            Assert.Single(errors.Where(m => m.Contains("will not re-initialise")));
            var all = captured.Snapshot(Serilog.Events.LogEventLevel.Verbose);
            Assert.Single(all.Where(m => m.Contains("Probe failed for"))); // the second open did not re-probe

            // C1-M2: the refusal gives THIS store's reason, not the operator/licence sentence.
            Assert.Contains("integrity chain and the frozen baselines", first.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("entered by an operator", first.Message, StringComparison.Ordinal);
            Assert.Contains("move the file aside by hand", first.Message, StringComparison.Ordinal);
            // G2-5 (fix round 1): the key is cached for the process, so a restored key needs a restart.
            Assert.Contains("and restart SQLTriage, or move the file aside by hand", first.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void A_refused_store_moved_aside_by_hand_is_probed_again()
        {
            // The refusal tells the operator to move the file aside by hand to start empty. The latch must not
            // make that need a restart.
            var path = CreateForeignKeyedHistoryStore("moved");
            var original = File.ReadAllBytes(path);
            Assert.ThrowsAny<Exception>(() => SqliteCipherHelper.OpenEncrypted($"Data Source={path}"));

            SqliteConnection.ClearAllPools();
            var movedTo = path + ".moved-by-hand";
            File.Move(path, movedTo);

            using (var conn = SqliteCipherHelper.OpenEncrypted($"Data Source={path}"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE name = 'baselines';";
                Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
            }

            Assert.Equal(original, File.ReadAllBytes(movedTo));
        }

        [Fact]
        public void The_baseline_page_says_could_not_read_apart_from_no_baseline()
        {
            // TRIPWIRE, not the guarantee: a text scan of the page markup (this suite has no component renderer).
            // The guarantee is the service read the page calls, driven above (LookupActiveBaseline under a refused
            // store). This pins that the page calls that read, and that its could-not-read branch comes BEFORE the
            // never-baselined branch, so a failed read cannot fall through to "No baseline has been frozen".
            var path = Path.Combine(AppContext.BaseDirectory, "Markup", "BaselineProgress.razor");
            Assert.True(File.Exists(path),
                "BaselineProgress.razor is copied to the test output by SQLTriage.Tests.csproj; " + path);
            var markup = File.ReadAllText(path);

            Assert.Contains("HistoryService.LookupActiveBaseline(", markup, StringComparison.Ordinal);
            Assert.DoesNotContain("HistoryService.GetActiveBaseline(", markup, StringComparison.Ordinal);

            var couldNotRead = markup.IndexOf("_baselineRead == BaselineReadState.CouldNotRead", StringComparison.Ordinal);
            var noBaseline = markup.IndexOf("No baseline has been frozen", StringComparison.Ordinal);
            Assert.True(couldNotRead >= 0, "the could-not-read branch is missing");
            Assert.True(noBaseline > couldNotRead, "the could-not-read branch must come before the no-baseline branch");
            Assert.Contains("could not be read", markup, StringComparison.Ordinal);
            // G2-5 (fix round 1): the instruction must work as written; a restored key takes effect only after a restart.
            Assert.Contains("Restore the key and restart SQLTriage, or", markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Restore the key, or move", markup, StringComparison.Ordinal);
        }

        /// <summary>In-memory Serilog sink (same shape as SqliteCipherReinitTests.CapturingSink).</summary>
        private sealed class CapturingSink : Serilog.Core.ILogEventSink
        {
            private readonly List<(Serilog.Events.LogEventLevel Level, string Message)> _events = new();

            public void Emit(Serilog.Events.LogEvent logEvent)
            {
                lock (_events)
                    _events.Add((logEvent.Level, logEvent.RenderMessage()));
            }

            public List<string> Snapshot(Serilog.Events.LogEventLevel minimumLevel)
            {
                lock (_events)
                    return _events.Where(e => e.Level >= minimumLevel).Select(e => e.Message).ToList();
            }
        }
    }
}
