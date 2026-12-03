/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (I1, I2, I5 of lane dashboards-sqlwatch-absent-db): a connection whose initial database is not
/// a system database is opened only after <see cref="OptionalDatabaseGuard"/>'s read in <c>master</c>, as the
/// same login on the same server, says the database is ONLINE and <c>HAS_DBACCESS</c> = 1. Otherwise no
/// connection naming it is attempted and the caller gets the typed <see cref="OptionalDatabaseUnavailableException"/>.
///
/// <para>Every test here uses a FAKE availability source and a host name that does not resolve, so none of
/// them reaches a server: an open the guard should have refused would surface as a <see cref="SqlException"/>
/// (a network failure), never as the typed exception these tests expect. The live proof is
/// <c>OptionalDatabaseLiveTests</c>.</para>
/// </summary>
public sealed class OptionalDatabaseGuardTests
{
    private const string NoHost = "Server=sqlt-guard-unit-no-such-host.invalid;Integrated Security=true;Connect Timeout=1;Encrypt=false";

    /// <summary>Answers by EXACT name from a fixed set, as the server's HAS_DBACCESS would; counts every read.</summary>
    private sealed class FakeSource : IOptionalDatabaseAvailabilitySource
    {
        public readonly Dictionary<string, OptionalDatabaseRow> Rows = new(StringComparer.Ordinal);
        public readonly List<(string MasterConnectionString, string Database)> Reads = new();

        public Task<OptionalDatabaseRow> ReadAsync(string masterConnectionString, string database, CancellationToken cancellationToken)
        {
            Reads.Add((masterConnectionString, database));
            return Task.FromResult(Rows.TryGetValue(database, out var row)
                ? row
                : new OptionalDatabaseRow(null, null, null, null, null, null));
        }
    }

    private sealed class Clock
    {
        public DateTime Now = new(2026, 9, 30, 0, 0, 0, DateTimeKind.Utc);
    }

    private static (OptionalDatabaseGuard Guard, FakeSource Source, Clock Clock) Build()
    {
        var source = new FakeSource();
        source.Rows["SQLWATCH"] = new OptionalDatabaseRow(1, "SQLWATCH", 0, false, "ONLINE", "SQLWATCH");
        source.Rows["NoGrant"] = new OptionalDatabaseRow(0, "NoGrant", 0, false, "ONLINE", "NoGrant");
        source.Rows["OfflineDb"] = new OptionalDatabaseRow(0, "OfflineDb", 6, false, "OFFLINE", "OfflineDb");
        source.Rows["RestoringDb"] = new OptionalDatabaseRow(1, "RestoringDb", 1, false, "RESTORING", "RestoringDb");
        var clock = new Clock();
        return (new OptionalDatabaseGuard(source, () => clock.Now, TimeSpan.FromSeconds(60)), source, clock);
    }

    // ── The states ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_absent_database_is_refused_with_the_typed_result_and_no_connection_is_attempted()
    {
        var (guard, source, _) = Build();

        var ex = await Assert.ThrowsAsync<OptionalDatabaseUnavailableException>(
            () => guard.OpenAsync(NoHost, "PerformanceMonitor"));

        Assert.Equal("PerformanceMonitor", ex.Unavailable.Database);
        Assert.Equal(OptionalDatabaseState.Absent, ex.Unavailable.State);
        Assert.Equal("PerformanceMonitor is not on this instance, or this login cannot open it.", ex.Message);
        Assert.Single(source.Reads);
        Assert.Equal("master", new SqlConnectionStringBuilder(source.Reads[0].MasterConnectionString).InitialCatalog);
    }

    [Fact]
    public async Task A_present_database_this_login_cannot_open_is_refused()
    {
        var (guard, _, _) = Build();
        var ex = await Assert.ThrowsAsync<OptionalDatabaseUnavailableException>(() => guard.OpenAsync(NoHost, "NoGrant"));
        Assert.Equal(OptionalDatabaseState.NoAccess, ex.Unavailable.State);
        Assert.Equal("NoGrant is not on this instance, or this login cannot open it.", ex.Message);
    }

    [Fact]
    public async Task A_present_accessible_online_database_is_available()
    {
        var (guard, _, _) = Build();
        Assert.Equal(OptionalDatabaseState.Available, await guard.CheckAsync(NoHost, "SQLWATCH"));
    }

    [Fact]
    public async Task An_accessible_database_opens_only_after_the_yes_and_names_it_as_the_initial_catalog()
    {
        // The yes lets the open through: it then fails at the network (no such host), as a SqlException,
        // which proves the guard did not refuse it. The refused cases above never reach the network.
        var (guard, source, _) = Build();
        await Assert.ThrowsAsync<SqlException>(() => guard.OpenAsync(NoHost, "SQLWATCH"));
        Assert.Single(source.Reads);
    }

    [Theory]
    [InlineData("OfflineDb", OptionalDatabaseState.NoAccess)]      // HAS_DBACCESS is 0 when OFFLINE (Microsoft)
    [InlineData("RestoringDb", OptionalDatabaseState.NotOnline)]   // 1 but state <> 0: undocumented states are refused
    public async Task A_database_that_is_not_online_is_refused(string database, OptionalDatabaseState expected)
    {
        var (guard, _, _) = Build();
        var ex = await Assert.ThrowsAsync<OptionalDatabaseUnavailableException>(() => guard.OpenAsync(NoHost, database));
        Assert.Equal(expected, ex.Unavailable.State);
    }

    [Theory]
    [InlineData("master")]
    [InlineData("msdb")]
    [InlineData("tempdb")]
    [InlineData("model")]
    [InlineData("MASTER")]
    public async Task A_system_database_needs_no_read(string database)
    {
        var (guard, source, _) = Build();
        Assert.Equal(OptionalDatabaseState.Available, await guard.CheckAsync(NoHost, database));
        Assert.Empty(source.Reads);
    }

    // ── I5: the name ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_real_carriage_return_is_refused_before_any_server_call()
    {
        var (guard, source, _) = Build();
        var ex = await Assert.ThrowsAsync<OptionalDatabaseUnavailableException>(() => guard.OpenAsync(NoHost, "SQLWATCH\r"));
        Assert.Equal(OptionalDatabaseState.InvalidName, ex.Unavailable.State);
        Assert.Contains("SQLWATCH\\r", ex.Message, StringComparison.Ordinal);   // escaped in the text
        Assert.Empty(source.Reads);
    }

    [Fact]
    public async Task A_literal_backslash_r_suffix_is_asked_about_and_the_server_answer_refuses_it()
    {
        // Ten characters, S Q L W A T C H \ r: a legal sysname, so it passes the cheap check; the server's
        // exact match (HAS_DBACCESS NULL: not a database) is what refuses it.
        var (guard, source, _) = Build();
        var ex = await Assert.ThrowsAsync<OptionalDatabaseUnavailableException>(() => guard.OpenAsync(NoHost, @"SQLWATCH\r"));
        Assert.Equal(OptionalDatabaseState.Absent, ex.Unavailable.State);
        Assert.Single(source.Reads);
        Assert.Equal(@"SQLWATCH\r", source.Reads[0].Database);
    }

    // By index, so no control character reaches a test's display name (and the .trx XML).
    private static readonly (string Name, string Reason)[] Malformed =
    {
        (" SQLWATCH", "leading or trailing whitespace"),
        ("SQLWATCH ", "leading or trailing whitespace"),
        ("SQLWATCH\t", "leading or trailing whitespace"),
        ("SQL\u0000WATCH", "control character"),
        ("SQL\nWATCH", "control character"),
    };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_malformed_name_is_refused_before_any_server_call(int which)
    {
        var (name, reasonFragment) = Malformed[which];
        var (guard, source, _) = Build();
        Assert.False(OptionalDatabaseGuard.IsWellFormedName(name, out var reason));
        Assert.Contains(reasonFragment, reason, StringComparison.Ordinal);
        Assert.Equal(OptionalDatabaseState.InvalidName, await guard.CheckAsync(NoHost, name));
        Assert.Empty(source.Reads);
    }

    [Fact]
    public async Task A_name_over_128_characters_is_refused_and_128_is_asked_about()
    {
        var (guard, source, _) = Build();
        Assert.Equal(OptionalDatabaseState.InvalidName, await guard.CheckAsync(NoHost, new string('d', 129)));
        Assert.Empty(source.Reads);
        Assert.Equal(OptionalDatabaseState.Absent, await guard.CheckAsync(NoHost, new string('d', 128)));
        Assert.Single(source.Reads);
    }

    [Fact]
    public async Task An_empty_name_is_refused_by_the_check_and_means_master_to_the_opener()
    {
        var (guard, source, _) = Build();
        Assert.False(OptionalDatabaseGuard.IsWellFormedName("", out _));
        Assert.Equal(OptionalDatabaseState.InvalidName, await guard.CheckAsync(NoHost, ""));
        // OpenAsync maps null/"" to master: a system database, so it goes straight to the network.
        await Assert.ThrowsAsync<SqlException>(() => guard.OpenAsync(NoHost, ""));
        Assert.Empty(source.Reads);
    }

    // ── The cache ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task One_answer_is_reused_inside_the_ttl_and_read_again_after_it()
    {
        var (guard, source, clock) = Build();
        await guard.CheckAsync(NoHost, "SQLWATCH");
        clock.Now = clock.Now.AddSeconds(59);
        await guard.CheckAsync(NoHost, "SQLWATCH");
        Assert.Single(source.Reads);

        clock.Now = clock.Now.AddSeconds(2);
        await guard.CheckAsync(NoHost, "SQLWATCH");
        Assert.Equal(2, source.Reads.Count);
    }

    [Fact]
    public async Task An_edited_record_is_a_new_key_so_it_is_read_again()
    {
        var (guard, source, _) = Build();
        await guard.CheckAsync("Server=hostA;User ID=u1;Password=p1;Connect Timeout=1", "SQLWATCH");
        await guard.CheckAsync("Server=hostA;User ID=u1;Password=p1;Connect Timeout=1", "SQLWATCH");
        Assert.Single(source.Reads);

        await guard.CheckAsync("Server=hostA;User ID=u1;Password=p2;Connect Timeout=1", "SQLWATCH");   // password edited
        await guard.CheckAsync("Server=hostA;User ID=u2;Password=p2;Connect Timeout=1", "SQLWATCH");   // login edited
        await guard.CheckAsync("Server=hostB;User ID=u2;Password=p2;Connect Timeout=1", "SQLWATCH");   // server edited
        await guard.CheckAsync("Server=hostB;Integrated Security=true;Connect Timeout=1", "SQLWATCH"); // auth edited
        Assert.Equal(5, source.Reads.Count);

        // Another catalog in the same string is the same server and login: the same key.
        await guard.CheckAsync("Server=hostB;Integrated Security=true;Database=msdb;Connect Timeout=1", "SQLWATCH");
        Assert.Equal(5, source.Reads.Count);
    }

    [Fact]
    public async Task Clear_forgets_every_answer()
    {
        var (guard, source, _) = Build();
        await guard.CheckAsync(NoHost, "SQLWATCH");
        guard.Clear();
        await guard.CheckAsync(NoHost, "SQLWATCH");
        Assert.Equal(2, source.Reads.Count);
    }

    [Fact]
    public void The_cache_key_holds_neither_the_password_nor_the_raw_string()
    {
        const string cs = "Server=hostA;User ID=u1;Password=Sup3rSecretValue;Connect Timeout=1";
        var key = OptionalDatabaseGuard.CacheKey(new SqlConnectionStringBuilder(cs), "SQLWATCH");
        Assert.DoesNotContain("Sup3rSecretValue", key, StringComparison.Ordinal);
        Assert.DoesNotContain(cs, key, StringComparison.Ordinal);
        Assert.Contains("HOSTA", key, StringComparison.Ordinal);
        Assert.Contains("u1", key, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_that_throws_is_not_cached()
    {
        var throwing = new ThrowingOnceSource();
        var guard = new OptionalDatabaseGuard(throwing, null, TimeSpan.FromSeconds(60));
        await Assert.ThrowsAsync<InvalidOperationException>(() => guard.CheckAsync(NoHost, "SQLWATCH"));
        Assert.Equal(OptionalDatabaseState.Available, await guard.CheckAsync(NoHost, "SQLWATCH"));
        Assert.Equal(2, throwing.Calls);
    }

    private sealed class ThrowingOnceSource : IOptionalDatabaseAvailabilitySource
    {
        public int Calls;
        public Task<OptionalDatabaseRow> ReadAsync(string masterConnectionString, string database, CancellationToken cancellationToken)
        {
            if (++Calls == 1) throw new InvalidOperationException("server unreachable (fake)");
            return Task.FromResult(new OptionalDatabaseRow(1, database, 0, false, "ONLINE", database));
        }
    }

    // ── The decision, branch by branch ────────────────────────────────────────────────────────────

    [Fact]
    public void Decide_covers_every_branch()
    {
        Assert.Equal(OptionalDatabaseState.Absent, OptionalDatabaseGuard.Decide("X", null));
        Assert.Equal(OptionalDatabaseState.Absent, OptionalDatabaseGuard.Decide("X", new(null, null, null, null, null, null)));
        Assert.Equal(OptionalDatabaseState.NoAccess, OptionalDatabaseGuard.Decide("X", new(0, "X", 0, false, "ONLINE", "X")));
        Assert.Equal(OptionalDatabaseState.Available, OptionalDatabaseGuard.Decide("X", new(1, "X", 0, false, "ONLINE", "X")));
        Assert.Equal(OptionalDatabaseState.Available, OptionalDatabaseGuard.Decide("sqlwatch", new(1, "SQLWATCH", 0, false, "ONLINE", "SQLWATCH")));
        Assert.Equal(OptionalDatabaseState.NotOnline, OptionalDatabaseGuard.Decide("X", new(1, "X", 1, false, "RESTORING", "X")));
        // The server matched a different name than was asked (collation padding or the like): refused.
        Assert.Equal(OptionalDatabaseState.NotOnline, OptionalDatabaseGuard.Decide("X", new(1, "Y", 0, false, "ONLINE", "Y")));
        // No sys.databases row visible (VIEW ANY DATABASE denied): the fallback columns decide.
        Assert.Equal(OptionalDatabaseState.Available, OptionalDatabaseGuard.Decide("X", new(1, null, null, null, "ONLINE", "X")));
        Assert.Equal(OptionalDatabaseState.NotOnline, OptionalDatabaseGuard.Decide("X", new(1, null, null, null, "RESTORING", "X")));
        Assert.Equal(OptionalDatabaseState.Absent, OptionalDatabaseGuard.Decide("X", new(1, null, null, null, null, null)));
    }

    [Fact]
    public void The_master_read_runs_through_the_session_safety_preamble_and_names_the_four_facts()
    {
        // The SQL is also run live (OptionalDatabaseLiveTests); this pins what a refactor must keep.
        Assert.StartsWith("SELECT HAS_DBACCESS(@db)", OptionalDatabaseGuard.AvailabilitySql, StringComparison.Ordinal);
        Assert.Contains("sys.databases", OptionalDatabaseGuard.AvailabilitySql, StringComparison.Ordinal);
        Assert.Contains("d.state", OptionalDatabaseGuard.AvailabilitySql, StringComparison.Ordinal);
        Assert.Contains("is_auto_close_on", OptionalDatabaseGuard.AvailabilitySql, StringComparison.Ordinal);
    }

    // ── The chokepoint: QueryExecutor and the discovery probe route through the guard ─────────────

    [Fact]
    public async Task QueryExecutor_returns_the_typed_unavailable_result_without_opening_a_connection()
    {
        // A panel whose own defaultDatabase carries a real CR: DashboardDatabaseResolver passes it through (no
        // current server, so no override), and the guard refuses it before any server call. The typed exception,
        // not a SqlException from the unresolvable host, proves QueryExecutor asked the guard before opening.
        // (ServerConnectionManager.AddConnection does not set CurrentServer: measured, lane-check lc-2.)
        var dir = Path.Combine(Path.GetTempPath(), "odg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance,
                connectionsFilePath: Path.Combine(dir, "server-connections.json"));
            var record = new ServerConnection
            {
                ServerNames = "sqlt-guard-unit-no-such-host.invalid",
                UseWindowsAuthentication = true,
                TrustServerCertificate = true,
                IsEnabled = true,
                ConnectionTimeout = 1,
            };
            Assert.True(manager.AddConnection(record).Succeeded);

            var configPath = Path.Combine(dir, "dashboard-config.json");
            File.WriteAllText(configPath,
                "{\"version\":1,\"dashboards\":[{\"id\":\"odg\",\"title\":\"odg\",\"defaultDatabase\":\"master\",\"panels\":["
                + "{\"id\":\"odg.cr\",\"title\":\"cr\",\"panelType\":\"DataGrid\",\"defaultDatabase\":\"SQLWATCH\\r\","
                + "\"query\":{\"sqlServer\":\"SELECT 1\"}}]}]}");
            var factory = new SqlServerConnectionFactory(manager,
                new GlobalInstanceSelector(NullLogger<GlobalInstanceSelector>.Instance), fallbackConnectionString: null);
            var configService = new DashboardConfigService(NullLogger<DashboardConfigService>.Instance,
                configPath, Path.Combine(dir, "dashboard-config.backup.json"), watchForChanges: false);
            Assert.Equal("SQLWATCH\r", configService.GetEffectiveDefaultDatabase("odg.cr"));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
            var executor = new QueryExecutor(factory, configService, configuration, manager, new ResilienceService());

            var ex = await Assert.ThrowsAsync<OptionalDatabaseUnavailableException>(
                () => executor.ExecuteQueryAsync("odg.cr", new DashboardFilter()));
            Assert.Equal(OptionalDatabaseState.InvalidName, ex.Unavailable.State);

            // The other two openers, the same way.
            await Assert.ThrowsAsync<OptionalDatabaseUnavailableException>(
                () => executor.ExecuteQueryAsync("odg.cr", new DashboardFilter(), r => 0));
            await Assert.ThrowsAsync<OptionalDatabaseUnavailableException>(
                () => executor.ExecuteScalarAsync<int>("odg.cr", new DashboardFilter()));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    [Fact]
    public void A_record_saved_with_HasSqlWatch_no_longer_names_SQLWATCH_in_its_default_strings()
    {
        var record = new ServerConnection { ServerNames = "h", UseWindowsAuthentication = true, HasSqlWatch = true };
        Assert.Equal("master", new SqlConnectionStringBuilder(record.GetConnectionString("h")).InitialCatalog);
        Assert.Equal("master", new SqlConnectionStringBuilder(record.GetConnectionStringForDashboard("h")).InitialCatalog);
    }
}
