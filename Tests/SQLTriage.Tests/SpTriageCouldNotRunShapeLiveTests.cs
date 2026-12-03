/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// THE SHAPE OF A "Could not run" ROW, RUN LIVE (lane sp-triage-could-not-run-drops-zero-error-number, 2026-10-21).
//
// Invariant: a Could not run row whose ErrorNumber is 0 or NULL (no SQL error, e.g. a deliberate skip) reads
// "could not run: <step>, <message>"; a row with a real error number is byte-for-byte what it was before:
// "could not run: <step>, <number>, <message>". The row is built in ONE place, the conversion INSERT that
// SpTriageSkipRowCensusTests finds by structure. This test runs THAT SELECT, taken from the script's own tokens
// (never a copy), against a seeded #sp_triage_skipped, so an edit to the conversion is what is measured.
//
// INVOCATION. Inert unless armed: set SQLTRIAGE_LIVE_INSTANCE to one instance reachable with Windows
// authentication, e.g. SQLTRIAGE_LIVE_INSTANCE=lpc:.\OLD2017. READ-ONLY on the server: it creates and reads one
// #temp table on its own connection.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class SpTriageCouldNotRunShapeLiveTests
    {
        private const string InstanceVar = "SQLTRIAGE_LIVE_INSTANCE";

        private readonly ITestOutputHelper _out;
        public SpTriageCouldNotRunShapeLiveTests(ITestOutputHelper output) => _out = output;

        /// <summary>(Step, ErrorNumber, ErrorMessage) seeded in this order, and the Summary each must produce.</summary>
        private static readonly (string? Step, int? Number, string? Message, string Expected)[] Rows =
        {
            ("Step", 0, "msg", "could not run: Step, msg"),
            ("Step", null, "msg", "could not run: Step, msg"),
            (null, 0, "msg", "could not run: ?, msg"),
            ("Query plans of databases that cannot be read", 0, "left out of the query sections: [db1], [db2]",
                "could not run: Query plans of databases that cannot be read, left out of the query sections: [db1], [db2]"),
            ("Step", 916, "msg", "could not run: Step, 916, msg"),
            ("Step", 50000, "msg", "could not run: Step, 50000, msg"),
            ("Step", -1, "msg", "could not run: Step, -1, msg"),
            ("Step", 942, null, "could not run: Step, 942, "),
        };

        private static string Text(TSqlFragment f)
        {
            var sb = new StringBuilder();
            for (var k = f.FirstTokenIndex; k <= f.LastTokenIndex; k++) sb.Append(f.ScriptTokenStream[k].Text);
            return sb.ToString();
        }

        [LiveFact(InstanceVar)]
        public async Task Zero_or_null_error_number_drops_the_number_and_a_real_number_is_unchanged()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);

            var c = SpTriageSkipRowCensusTests.Take();
            c.SkipTableCreates.Should().ContainSingle();
            c.Conversions.Should().ContainSingle();
            var select = c.Conversions[0].InsertSpecification.InsertSource.Should().BeOfType<SelectInsertSource>().Subject.Select;

            var batch = new StringBuilder();
            batch.AppendLine(Text(c.SkipTableCreates[0]) + ";");
            batch.AppendLine("DECLARE @Result_CouldNotRun [NVARCHAR] (2) = N'8';");
            var p = 0;
            var cmdParams = new List<SqlParameter>();
            foreach (var r in Rows)
            {
                batch.AppendLine($"INSERT #sp_triage_skipped (Step, ErrorNumber, ErrorMessage) VALUES (@s{p}, @n{p}, @m{p});");
                cmdParams.Add(new SqlParameter($"@s{p}", System.Data.SqlDbType.NVarChar, 400) { Value = (object?)r.Step ?? DBNull.Value });
                cmdParams.Add(new SqlParameter($"@n{p}", System.Data.SqlDbType.Int) { Value = (object?)r.Number ?? DBNull.Value });
                cmdParams.Add(new SqlParameter($"@m{p}", System.Data.SqlDbType.NVarChar, 4000) { Value = (object?)r.Message ?? DBNull.Value });
                p++;
            }
            var selectText = Text(select);
            selectText.Should().Contain("ORDER BY", "the conversion orders its rows by Seq; the rows are compared in seed order");
            batch.AppendLine(selectText + ";");

            var cs = new SqlConnectionStringBuilder
            {
                DataSource = instance,
                InitialCatalog = "master",
                IntegratedSecurity = true,
                TrustServerCertificate = true,
                Pooling = false,
                ConnectTimeout = 10,
                ApplicationName = "SQLTriage-live-test",
            }.ConnectionString;

            var got = new List<(string Section, string Summary, string Severity)>();
            await using (var cn = new SqlConnection(cs))
            {
                await cn.OpenAsync();
                await using var cmd = new SqlCommand(batch.ToString(), cn);
                cmd.Parameters.AddRange(cmdParams.ToArray());
                await using var rd = await cmd.ExecuteReaderAsync();
                while (await rd.ReadAsync())
                    got.Add((rd.GetString(1), rd.GetString(2), rd.GetString(3)));
            }

            foreach (var g in got) _out.WriteLine($"ROW [{g.Summary}]");
            got.Select(g => g.Summary).Should().Equal(Rows.Select(r => r.Expected),
                "a row with no SQL error drops the number; a real number keeps the old shape byte for byte");
            got.Should().OnlyContain(g => g.Section == "Could not run" && g.Severity == "8");
        }
    }
}
