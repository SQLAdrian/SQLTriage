/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// I1 truthful refusal (lane bundle-client-reported-sqltriage-bugs, D1): <see cref="PermissionReason"/> names the
    /// permission the refusal names. The message texts below are the engine's Msg 300 / 262 / 297 templates
    /// ("%ls permission was denied on object '%.*ls', database '%.*ls'.", "%ls permission denied in database '%.*ls'.")
    /// filled in by hand: BELIEVED to be the server's wording, not captured here. <see cref="PermissionReasonLiveTests"/>
    /// captures the real refusals on the test instances and runs them through the same mapper.
    /// </summary>
    public class PermissionReasonTests
    {
        public const string Vss300 = "VIEW SERVER STATE permission was denied on object 'server', database 'master'.";
        public const string Vsps300 = "VIEW SERVER PERFORMANCE STATE permission was denied on object 'server', database 'master'.";
        public const string Vds300 = "VIEW DATABASE STATE permission denied in database 'master'.";
        public const string Vdps300 = "VIEW DATABASE PERFORMANCE STATE permission denied in database 'Sales'.";
        public const string Generic297 = "The user does not have permission to perform this action.";

        [Theory]
        [InlineData(Vss300, "VIEW SERVER STATE", PermissionReason.ServerState, true)]
        [InlineData(Vsps300, "VIEW SERVER PERFORMANCE STATE", PermissionReason.ServerPerformanceState, true)]
        [InlineData(Vds300, "VIEW DATABASE STATE", PermissionReason.DatabaseState, false)]
        [InlineData(Vdps300, "VIEW DATABASE PERFORMANCE STATE", PermissionReason.DatabasePerformanceState, false)]
        [InlineData(Generic297, null, PermissionReason.Unnamed, false)]
        [InlineData("CREATE TABLE permission denied in database 'master'.", null, PermissionReason.Unnamed, false)]
        [InlineData(null, null, PermissionReason.Unnamed, false)]
        public void The_reason_names_the_permission_the_refusal_names(string? message, string? named, string reason, bool server)
        {
            PermissionReason.NamedPermission(message).Should().Be(named);
            PermissionReason.ReasonFor(message).Should().Be(reason);
            PermissionReason.IsServerStateRefusal(message).Should().Be(server);
        }

        [Fact]
        public void A_database_state_refusal_never_says_view_server_state()
        {
            foreach (var m in new[] { Vds300, Vdps300, Generic297 })
                PermissionReason.ReasonFor(m).Should().NotContain("VIEW SERVER STATE", m);
        }

        private static SqlException Sql(int number, string message) =>
            SqlExceptionTestFactory.Create(number, errorClass: 14, state: 1, lineNumber: 0, server: "srv", message: message);

        [Fact]
        public void The_check_path_reads_the_message_not_the_number()
        {
            CheckExecutionService.TryMapExpectedConditionSkip(Sql(300, Vss300), out var vss, out var s1).Should().BeTrue();
            vss.Should().Be(PermissionReason.ServerState);
            s1.Should().Be(CannotSeeState.NotPermitted);
            CheckExecutionService.TryMapExpectedConditionSkip(Sql(300, Vds300), out var vds, out var s2).Should().BeTrue();
            vds.Should().Be(PermissionReason.DatabaseState);
            s2.Should().Be(CannotSeeState.NotPermitted);
            CheckExecutionService.TryMapExpectedConditionSkip(Sql(297, Generic297), out var g, out _).Should().BeTrue();
            g.Should().Be(PermissionReason.Unnamed);
        }

        [Fact]
        public void The_fix_hint_offers_view_server_state_only_when_the_refusal_names_it()
        {
            FixHints.For(Sql(300, Vss300), FixContext.ConnectionTest)!.Kind.Should().Be(FixHintKind.ViewServerStateDenied);
            FixHints.For(Sql(300, Vsps300), FixContext.ConnectionTest)!.Kind.Should().Be(FixHintKind.ViewServerStateDenied);
            FixHints.For(Sql(300, Vds300), FixContext.ConnectionTest).Should().BeNull("a database-state refusal is not VIEW SERVER STATE");
            FixHints.ForSqlError(300, FixContext.ConnectionTest).Should().BeNull("a bare number names no permission");
            FixHints.ForSqlError(300, FixContext.ConnectionTest, null, Vss300)!.Kind.Should().Be(FixHintKind.ViewServerStateDenied);
        }
    }

    /// <summary>
    /// D1 LIVE: real refusals, captured on a test instance and run through <see cref="PermissionReason"/>.
    ///
    /// <para>INVOCATION. Inert unless armed: set SQLTRIAGE_LIVE_INSTANCE to OLD2017 or NEW2022 reached with Windows
    /// authentication (e.g. lpc:.\NEW2022), where the read-only fixture login sqlt_vssblind (no VIEW SERVER STATE) exists.
    /// The server probe runs in master. The database probe runs in a throwaway USER database this run creates
    /// (<c>_SQLT_TEST_permreason_</c> + a per-run token, with a user for sqlt_vssblind) and drops in <c>finally</c>:
    /// window 41 measured that a database DMV refused in master names VIEW SERVER PERFORMANCE STATE, so master cannot
    /// carry a database-permission refusal. Each probe is EXECUTE AS LOGIN on its own unpooled connection.</para>
    /// </summary>
    public sealed class PermissionReasonLiveTests
    {
        private const string InstanceVar = "SQLTRIAGE_LIVE_INSTANCE";
        private static readonly string RunToken = Guid.NewGuid().ToString("N")[..8];
        private static readonly string TestDb = "_SQLT_TEST_permreason_" + RunToken;
        private readonly ITestOutputHelper _out;
        public PermissionReasonLiveTests(ITestOutputHelper output) => _out = output;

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

        private static async Task ExecAsync(string instance, string sql)
        {
            await using var cn = new SqlConnection(Cs(instance, "master"));
            await cn.OpenAsync();
            await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 60 };
            await cmd.ExecuteNonQueryAsync();
        }

        private static async Task<SqlException?> RefusalAsync(string instance, string database, string select)
        {
            await using var cn = new SqlConnection(Cs(instance, database));
            await cn.OpenAsync();
            await using var cmd = new SqlCommand("EXECUTE AS LOGIN = N'sqlt_vssblind'; " + select, cn) { CommandTimeout = 30 };
            try
            {
                await using var rd = await cmd.ExecuteReaderAsync();
                while (await rd.ReadAsync()) { }
                return null;
            }
            catch (SqlException ex) { return ex; }
        }

        [LiveFact(InstanceVar)]
        public async Task A_server_state_refusal_names_it_and_a_database_state_refusal_does_not()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);

            var server = await RefusalAsync(instance, "master", "SELECT TOP (1) wait_type FROM sys.dm_os_wait_stats;");
            server.Should().NotBeNull("sqlt_vssblind holds no VIEW SERVER STATE, so a server DMV is refused");
            foreach (SqlError e in server!.Errors) _out.WriteLine($"SERVER Msg {e.Number}: {e.Message}");
            var serverText = server.Errors[0].Message;
            var serverNamed = PermissionReason.NamedPermission(serverText);
            serverNamed.Should().BeOneOf(new[] { "VIEW SERVER STATE", "VIEW SERVER PERFORMANCE STATE" },
                $"the engine's server refusal text was: {serverText}");
            PermissionReason.IsServerStateRefusal(serverText).Should().BeTrue($"the engine named {serverNamed}: {serverText}");
            PermissionReason.ReasonFor(serverText).Should().BeOneOf(PermissionReason.ServerState, PermissionReason.ServerPerformanceState);

            // Aged sweep: crashed runs' leftovers (this prefix AND older than 6 hours) only; then this run's own database.
            await ExecAsync(instance, @"
DECLARE @n sysname, @sql NVARCHAR(MAX);
DECLARE c CURSOR LOCAL FAST_FORWARD FOR
    SELECT name FROM sys.databases
    WHERE name LIKE N'\_SQLT\_TEST\_permreason\_%' ESCAPE N'\' AND create_date < DATEADD(HOUR, -6, GETDATE());
OPEN c; FETCH NEXT FROM c INTO @n;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N'ALTER DATABASE ' + QUOTENAME(@n) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@n) + N';';
    EXEC (@sql);
    FETCH NEXT FROM c INTO @n;
END
CLOSE c; DEALLOCATE c;");
            try
            {
                await ExecAsync(instance,
                    $"CREATE DATABASE [{TestDb}]; EXEC (N'USE [{TestDb}]; CREATE USER [sqlt_vssblind] FOR LOGIN [sqlt_vssblind];');");

                // sys.dm_db_partition_stats, not sys.dm_db_file_space_usage: measured 2026-10-30 (lane evidence, window 42
                // repro R1c) on NEW2022 and OLD2017, file_space_usage refuses with Msg 300 naming the SERVER permission even
                // in a user database; partition_stats refuses with Msg 262 naming VIEW DATABASE (PERFORMANCE) STATE.
                var database = await RefusalAsync(instance, TestDb, "SELECT TOP (1) object_id FROM sys.dm_db_partition_stats;");
                database.Should().NotBeNull($"sqlt_vssblind holds no VIEW DATABASE STATE in {TestDb}, so a database DMV is refused");
                foreach (SqlError e in database!.Errors) _out.WriteLine($"DATABASE Msg {e.Number}: {e.Message}");
                var first = database.Errors[0];
                var named = PermissionReason.NamedPermission(first.Message);
                // Measured 2026-10-30 (lane windows 42 and 58): OLD2017 names VIEW DATABASE STATE; NEW2022 through SqlClient
                // raised only Msg 297, which names no permission, so the reason is the unnamed sentence. Either way, never SERVER.
                if (first.Number == 297)
                {
                    named.Should().BeNull($"Msg 297 names no permission; the engine's text was: {first.Message}");
                    PermissionReason.ReasonFor(first.Message).Should().Be(PermissionReason.Unnamed, first.Message);
                }
                else
                    named.Should().BeOneOf(new[] { "VIEW DATABASE STATE", "VIEW DATABASE PERFORMANCE STATE" },
                        $"a database DMV refused in a user database should name a DATABASE permission; the engine's text was: {first.Message}");
                PermissionReason.IsServerStateRefusal(first.Message).Should().BeFalse($"the engine named {named}: {first.Message}");
                PermissionReason.ReasonFor(first.Message).Should().NotContain("VIEW SERVER STATE", first.Message);
                CheckExecutionService.TryMapExpectedConditionSkip(database, out var reason, out _).Should().BeTrue(first.Message);
                reason.Should().NotContain("VIEW SERVER STATE", "I1: a database-state refusal is never reported as VIEW SERVER STATE");
            }
            finally
            {
                await ExecAsync(instance,
                    $"IF DB_ID(N'{TestDb}') IS NOT NULL BEGIN ALTER DATABASE [{TestDb}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{TestDb}]; END");
            }
        }
    }
}
