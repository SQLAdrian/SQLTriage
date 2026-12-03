/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// I2 clean-up on a real server (lane bundle-client-reported-sqltriage-bugs, D3). THE INVARIANT: with remove ticked, a
    /// table the run created is dropped and a table that existed before the run is kept and named. The real
    /// <see cref="DiagnosticProcedureCleanup"/> runs through a real SqlConnection (<see cref="MasterConnections"/>, the
    /// production opener) with the production snapshot and drop statements; nothing is faked.
    ///
    /// <para><b>The real output tables are never candidates.</b> They may hold data from real runs in master on the rig,
    /// and a defect in the clean-up must not be able to destroy it, so the candidates are INJECTED as test-only names
    /// (<see cref="TablePrefix"/> and a per-run token) through a <see cref="ScriptDisclosure"/>. The real three are only
    /// read, before and after, and any that was there must still be there.</para>
    ///
    /// <para><b>The registered-trademark name.</b> One test-only name in each case carries U+00AE, the character in
    /// sqldba_sp_triage(U+00AE)_output that is the trap (a name bound as anything but nvarchar loses it). The character is
    /// exercised through the production JSON snapshot and the bound drop. The EXACT real name is not dropped here, only
    /// read: xunit 2.5.3 has no run-time skip, so a test could not step aside when that table holds real data.</para>
    /// </summary>
    public sealed class DiagnosticOutputTableCleanupLiveTests
    {
        private const string InstanceVar = "SQLTRIAGE_LIVE_INSTANCE";
        private const string TablePrefix = "_SQLT_TEST_outtbl_";
        private const char Registered = '\u00AE';
        private static readonly string RunToken = Guid.NewGuid().ToString("N")[..8];
        private static readonly string[] RealOutputTables =
        {
            "sqldba_sp_Blitz_output",
            "sqldba_sp_triage" + Registered + "_output",
            "stpSecurity_Checklist_Table",
        };

        private readonly ITestOutputHelper _out;
        public DiagnosticOutputTableCleanupLiveTests(ITestOutputHelper output) => _out = output;

        private static string Cs(string instance, string database) => new SqlConnectionStringBuilder
        {
            DataSource = instance,
            InitialCatalog = database,
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            Pooling = false,
            ConnectTimeout = 10,
            ApplicationName = "SQLTriage-live-test",
        }.ConnectionString;

        private static string OwnName(string label) => $"{TablePrefix}{RunToken}_{label}_output";

        private static async Task ExecAsync(string instance, string sql)
        {
            await using var cn = new SqlConnection(Cs(instance, "master"));
            await cn.OpenAsync();
            await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 60 };
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>Which of the names exist in master.dbo, from master.sys.objects: "name (type_desc)", as the server returns it.</summary>
        private static async Task<List<string>> ObjectsAsync(string instance, IReadOnlyList<string> names)
        {
            var found = new List<string>();
            await using var cn = new SqlConnection(Cs(instance, "master"));
            await cn.OpenAsync();
            await using var cmd = new SqlCommand(
                "SELECT name, type_desc FROM master.sys.objects WHERE schema_id = SCHEMA_ID(N'dbo') "
                + "AND name IN (SELECT value FROM OPENJSON(@names)) ORDER BY name;", cn) { CommandTimeout = 30 };
            cmd.Parameters.AddWithValue("@names", JsonSerializer.Serialize(names));
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync()) found.Add($"{rd.GetString(0)} ({rd.GetString(1)})");
            return found;
        }

        private void Print(string label, IEnumerable<string> lines)
        {
            var list = lines.ToList();
            _out.WriteLine($"{label}: {list.Count}");
            foreach (var l in list)
                _out.WriteLine("  " + l + (l.Contains(Registered) ? " [carries U+00AE]" : ""));
        }

        /// <summary>Crashed runs' leftovers only: this class's prefix AND older than 6 hours.</summary>
        private static Task SweepAgedAsync(string instance) => ExecAsync(instance, @"
DECLARE @n sysname, @sql NVARCHAR(MAX);
DECLARE c CURSOR LOCAL FAST_FORWARD FOR
    SELECT name FROM master.sys.tables
    WHERE schema_id = SCHEMA_ID(N'dbo') AND name LIKE N'\_SQLT\_TEST\_outtbl\_%' ESCAPE N'\' AND create_date < DATEADD(HOUR, -6, GETDATE());
OPEN c; FETCH NEXT FROM c INTO @n;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N'DROP TABLE dbo.' + QUOTENAME(@n) + N';';
    EXEC (@sql);
    FETCH NEXT FROM c INTO @n;
END
CLOSE c; DEALLOCATE c;");

        private static Task CreateAsync(string instance, string name) =>
            ExecAsync(instance, $"CREATE TABLE dbo.[{name}] (i INT NOT NULL);");

        private static async Task DropOwnAsync(string instance, IEnumerable<string> names)
        {
            foreach (var name in names)
                await ExecAsync(instance, $"DROP TABLE IF EXISTS dbo.[{name}];");
        }

        private static Task<DiagnosticProcedureCleanup> BeginAsync(string instance, IReadOnlyList<string> names)
        {
            var disclosure = new[]
            {
                new ScriptDisclosure("live-test.sql",
                    names.Select(n => new DisclosedObject("dbo", n, DisclosedKind.Table)).ToList(),
                    Array.Empty<SettingChange>(), Array.Empty<string>(), ParseFailed: false),
            };
            return DiagnosticProcedureCleanup.BeginAsync(
                ct => MasterConnections.OpenUnpooledAsync(Cs(instance, "master"), ct),
                instance, disclosure, removeCreatedProcedures: true, journal: null, NullLogger.Instance, CancellationToken.None);
        }

        private void PrintOutcome(DiagnosticProcedureCleanup scope)
        {
            Print("dropped tables", scope.DroppedTables);
            Print("kept tables", scope.KeptTables);
            Print("warnings", scope.Warnings);
        }

        [LiveFact(InstanceVar)]
        public async Task A_table_absent_at_the_snapshot_and_created_by_the_run_is_dropped()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);
            var names = new[] { OwnName("c1_plain"), OwnName("c1_sp_triage" + Registered) };
            var realBefore = await ObjectsAsync(instance, RealOutputTables);
            Print("real output tables before (read only, never candidates)", realBefore);
            await SweepAgedAsync(instance);
            try
            {
                (await ObjectsAsync(instance, names)).Should().BeEmpty("a per-run name cannot exist yet");

                var scope = await BeginAsync(instance, names);
                Print("warnings at the snapshot", scope.Warnings);
                scope.Active.Should().BeTrue("the snapshot was read");
                scope.TableCandidates.Should().BeEquivalentTo(names, "only the injected test names may be dropped");

                foreach (var name in names) await CreateAsync(instance, name); // the run

                var before = await ObjectsAsync(instance, names);
                Print("objects after the run, before the clean-up", before);
                before.Should().HaveCount(2);
                before.Should().Contain(o => o.Contains(Registered), "the server stored the name with its U+00AE");

                await scope.DisposeAsync();
                PrintOutcome(scope);
                var after = await ObjectsAsync(instance, names);
                Print("objects after the clean-up", after);

                after.Should().BeEmpty("a table the run created is dropped, the U+00AE name included");
                scope.DroppedTables.Should().BeEquivalentTo(names);
                scope.KeptTables.Should().BeEmpty();
                scope.Warnings.Should().BeEmpty();

                var realAfter = await ObjectsAsync(instance, RealOutputTables);
                Print("real output tables after", realAfter);
                realBefore.Except(realAfter).Should().BeEmpty("the clean-up never touched a real output table");
            }
            finally
            {
                await DropOwnAsync(instance, names);
            }
        }

        [LiveFact(InstanceVar)]
        public async Task A_table_present_at_the_snapshot_survives_and_is_named_in_the_warnings()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);
            var names = new[] { OwnName("c2_plain"), OwnName("c2_sp_triage" + Registered) };
            var realBefore = await ObjectsAsync(instance, RealOutputTables);
            Print("real output tables before (read only, never candidates)", realBefore);
            await SweepAgedAsync(instance);
            try
            {
                foreach (var name in names) await CreateAsync(instance, name); // there before the run

                var before = await ObjectsAsync(instance, names);
                Print("objects before the run", before);
                before.Should().HaveCount(2);
                before.Should().Contain(o => o.Contains(Registered), "the server stored the name with its U+00AE");

                var scope = await BeginAsync(instance, names);
                Print("warnings at the snapshot", scope.Warnings);
                scope.Active.Should().BeTrue("the snapshot was read");
                scope.TableCandidates.Should().BeEquivalentTo(names, "only the injected test names may be dropped");

                await scope.DisposeAsync();
                PrintOutcome(scope);
                var after = await ObjectsAsync(instance, names);
                Print("objects after the clean-up", after);

                after.Should().BeEquivalentTo(before, "a table that existed before the run is kept");
                scope.DroppedTables.Should().BeEmpty();
                scope.KeptTables.Should().BeEquivalentTo(names);
                foreach (var name in names)
                    scope.Warnings.Should().Contain(w => w.Contains(name, StringComparison.Ordinal) && w.Contains("kept", StringComparison.Ordinal),
                        "the operator is told which table stayed");

                var realAfter = await ObjectsAsync(instance, RealOutputTables);
                Print("real output tables after", realAfter);
                realBefore.Except(realAfter).Should().BeEmpty("the clean-up never touched a real output table");
            }
            finally
            {
                await DropOwnAsync(instance, names);
            }
        }
    }
}
