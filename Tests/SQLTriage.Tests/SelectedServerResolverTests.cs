/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// The shared rule behind every page that reaches ONE server of the current record
/// (<see cref="SelectedServerResolver"/>): the selected instance when it is one of the current record's
/// servers, else that record's first, else nothing. Community-compiled, so both profiles run it. The
/// Alerts handlers that act on it are exercised in <c>Gated/AlertsSessionDeployTargetTests</c>, and
/// <c>ServerListConnectionCensusTests</c> proves from the IL that no page bypasses it with the raw list.
/// </summary>
public sealed class SelectedServerResolverTests : IDisposable
{
    private const string A = "sqltriage-wp2b-no-such-host-a";
    private const string B = "sqltriage-wp2b-no-such-host-b";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wp2b-resolver-" + Guid.NewGuid().ToString("N"));

    public SelectedServerResolverTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private static ServerConnection Record(string serverNames) => new() { ServerNames = serverNames };

    [Fact]
    public void No_current_record_resolves_to_nothing()
    {
        Assert.Null(SelectedServerResolver.Resolve((ServerConnection?)null, B));
    }

    [Fact]
    public void A_record_with_no_usable_server_resolves_to_nothing()
    {
        Assert.Null(SelectedServerResolver.Resolve(Record("   "), null));
    }

    [Fact]
    public void A_two_server_record_resolves_to_the_selected_server_and_never_to_the_list()
    {
        var record = Record(A + "\n" + B);

        var target = SelectedServerResolver.Resolve(record, B);

        Assert.NotNull(target);
        Assert.Same(record, target!.Record);
        Assert.Equal(B, target.Server);
        Assert.DoesNotContain("\n", target.Server);
    }

    [Fact]
    public void The_selection_is_matched_without_regard_to_case_and_returns_the_record_spelling()
    {
        var target = SelectedServerResolver.Resolve(Record(A + "\n" + B), B.ToUpperInvariant());
        Assert.Equal(B, target!.Server);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("some-other-records-server")]
    public void No_selection_or_one_from_another_record_falls_back_to_this_records_first_server(string? selected)
    {
        var target = SelectedServerResolver.Resolve(Record(A + "\n" + B), selected);
        Assert.Equal(A, target!.Server);
    }

    [Theory]
    [InlineData(A + ";" + B)]
    [InlineData(A + "," + B)]
    [InlineData(A + "\r\n" + B)]
    public void Every_list_separator_yields_one_server(string serverNames)
    {
        Assert.Equal(B, SelectedServerResolver.Resolve(Record(serverNames), B)!.Server);
        Assert.Equal(A, SelectedServerResolver.Resolve(Record(serverNames), null)!.Server);
    }

    [Fact]
    public void A_ported_address_stays_one_server()
    {
        Assert.Equal("SQL01,56510", SelectedServerResolver.Resolve(Record("SQL01,56510"), null)!.Server);
    }

    /// <summary>
    /// The page form reads the two process-wide singletons ONCE. A later move of either leaves a target
    /// already captured where it was, which is what lets a deploy confirm one server and run on it.
    /// </summary>
    [Fact]
    public void The_page_form_reads_the_singletons_once_and_a_captured_target_does_not_move()
    {
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance,
            seats: null, connectionsFilePath: Path.Combine(_dir, "server-connections.json"));
        var record = new ServerConnection { ServerNames = A + "\n" + B, UseWindowsAuthentication = true };
        Assert.True(manager.AddConnection(record).Succeeded, "the test record could not be added");
        manager.SetCurrentServer(record.Id, ConnectionRetargetGrant.Establish);
        Assert.Equal(record.Id, manager.CurrentServer?.Id);

        using var harness = new RbacRound8GateHarness();
        var operatorCircuit = harness.Circuit(AppRoles.Operator);
        var selector = new GlobalInstanceSelector(NullLogger<GlobalInstanceSelector>.Instance);
        Assert.True(selector.SetSelectedInstance(B, ConnectionRetargetGrant.ForCaller(operatorCircuit, "run_scripts")));

        var captured = SelectedServerResolver.Resolve(manager, selector);
        Assert.Equal(B, captured!.Server);
        Assert.Equal(record.Id, captured.Record.Id);

        Assert.True(selector.SetSelectedInstance(A, ConnectionRetargetGrant.ForCaller(operatorCircuit, "run_scripts")));
        Assert.Equal(B, captured.Server);
        Assert.Equal(A, SelectedServerResolver.Resolve(manager, selector)!.Server);

        // No selector at all is "nothing selected": the record's first server.
        Assert.Equal(A, SelectedServerResolver.Resolve(manager, null)!.Server);
    }

    // ── The owner rule (lane sweep2-sec1): which enabled record may send its login to a server ──────

    private static ServerConnection Owned(string id, string serverNames, bool enabled = true) =>
        new() { Id = id, ServerNames = serverNames, IsEnabled = enabled, UseWindowsAuthentication = false, Username = id + "_login" };

    [Fact]
    public void The_owner_is_the_record_that_lists_the_server_not_the_first_record()
    {
        var first = Owned("first", A);
        var second = Owned("second", B);

        Assert.Same(second, SelectedServerResolver.OwnerOf(new[] { first, second }, B));
        Assert.Same(first, SelectedServerResolver.OwnerOf(new[] { first, second }, A.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("sqltriage-sec1-listed-by-nobody")]
    [InlineData("ALL")]
    [InlineData("")]
    [InlineData(null)]
    public void A_server_no_enabled_record_lists_has_no_owner(string? server)
    {
        Assert.Null(SelectedServerResolver.OwnerOf(new[] { Owned("first", A), Owned("second", B) }, server));
        Assert.Null(SelectedServerResolver.TargetFor(new[] { Owned("first", A), Owned("second", B) }, server));
    }

    [Fact]
    public void A_disabled_record_owns_nothing()
    {
        Assert.Null(SelectedServerResolver.OwnerOf(new[] { Owned("off", B, enabled: false) }, B));
    }

    /// <summary>Two records listing one server: the FIRST owns it, the rule the factory,
    /// MultiInstanceTargetResolver and PrincipalTraceService.PlanTargets already apply.</summary>
    [Fact]
    public void With_a_duplicate_the_first_record_that_lists_the_server_owns_it()
    {
        var first = Owned("first", A + ";" + B);
        var second = Owned("second", B);

        Assert.Same(first, SelectedServerResolver.OwnerOf(new[] { first, second }, B));
    }

    [Fact]
    public void TargetFor_pairs_the_owner_with_its_own_spelling_of_the_server()
    {
        var owner = Owned("owner", "Sql01\\Inst");
        var target = SelectedServerResolver.TargetFor(new[] { Owned("other", A), owner }, " SQL01\\INST ");

        Assert.Same(owner, target!.Record);
        Assert.Equal("Sql01\\Inst", target.Server);
    }

    [Fact]
    public void FirstWithServer_skips_a_record_with_a_blank_list()
    {
        var blank = Owned("blank", "  ");
        var real = Owned("real", B);

        var target = SelectedServerResolver.FirstWithServer(new[] { blank, real });

        Assert.Same(real, target!.Record);
        Assert.Equal(B, target.Server);
        Assert.Null(SelectedServerResolver.FirstWithServer(new[] { blank }));
    }

    /// <summary>
    /// Defect C29. The factory's tail tested only the FIRST enabled record, so a blank first record hid
    /// a configured second one: the factory threw "no server configured" while IsUnconfigured said it
    /// was configured. Both now ask FirstWithServer.
    /// </summary>
    [Fact]
    public void The_factory_reaches_a_configured_record_behind_a_blank_one_and_agrees_with_IsUnconfigured()
    {
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance,
            seats: null, connectionsFilePath: Path.Combine(_dir, "c29-connections.json"));
        Assert.True(manager.AddConnection(new ServerConnection { Id = "blank", ServerNames = "", UseWindowsAuthentication = true }).Succeeded);
        Assert.True(manager.AddConnection(new ServerConnection { Id = "real", ServerNames = B, UseWindowsAuthentication = true }).Succeeded);
        var factory = new SqlServerConnectionFactory(manager,
            new GlobalInstanceSelector(NullLogger<GlobalInstanceSelector>.Instance), fallbackConnectionString: null);

        Assert.False(factory.IsUnconfigured);
        using var conn = factory.CreateConnection();
        Assert.Equal(B, new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(conn.ConnectionString).DataSource);
    }

    [Fact]
    public void A_factory_whose_only_enabled_record_lists_no_server_is_unconfigured_and_throws_before_connecting()
    {
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance,
            seats: null, connectionsFilePath: Path.Combine(_dir, "c29-blank-only.json"));
        Assert.True(manager.AddConnection(new ServerConnection { Id = "blank", ServerNames = "", UseWindowsAuthentication = true }).Succeeded);
        var factory = new SqlServerConnectionFactory(manager,
            new GlobalInstanceSelector(NullLogger<GlobalInstanceSelector>.Instance), fallbackConnectionString: null);

        Assert.True(factory.IsUnconfigured);
        var ex = Assert.ThrowsAny<InvalidOperationException>(() => factory.CreateConnection());
        Assert.Contains("no server configured", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ── ResolveSelected: the Remediation page's target (critic C3-M5, lane gemini-tables-build batch 2) ──

    private static ServerCertificateTrustTests.FakeConnections Manager(params ServerConnection[] records) => new(records);

    [Fact]
    public void ResolveSelected_a_two_server_record_with_the_selector_on_B_targets_B()
    {
        var record = new ServerConnection { Id = "ab", ServerNames = A + "\n" + B };
        var target = SelectedServerResolver.ResolveSelected(Manager(record), "ab", B);
        Assert.NotNull(target);
        Assert.Equal(B, target!.Server);
        Assert.Same(record, target.Record);
    }

    [Fact]
    public void ResolveSelectedFromSelector_reads_the_selector_itself_so_the_page_never_does()
    {
        // The Remediation page passes the selector (InstanceSelectionCensusTests: a page never reads
        // SelectedInstance itself); the overload must give the same answer as the string form.
        var record = new ServerConnection { Id = "ab", ServerNames = A + "\n" + B };
        using var harness = new RbacRound8GateHarness();
        var selector = new GlobalInstanceSelector(NullLogger<GlobalInstanceSelector>.Instance);
        Assert.True(selector.SetSelectedInstance(B, ConnectionRetargetGrant.ForCaller(harness.Circuit(AppRoles.Operator), "run_scripts")));

        Assert.Equal(B, SelectedServerResolver.ResolveSelectedFromSelector(Manager(record), "ab", selector)!.Server);
        Assert.Equal(A, SelectedServerResolver.ResolveSelectedFromSelector(Manager(record), "ab", null)!.Server);
    }

    [Fact]
    public void ResolveSelected_with_no_instance_selected_targets_the_records_first_server()
    {
        var record = new ServerConnection { Id = "ab", ServerNames = A + "\n" + B };
        Assert.Equal(A, SelectedServerResolver.ResolveSelected(Manager(record), "ab", null)!.Server);
    }

    [Fact]
    public void ResolveSelected_a_selector_on_another_records_server_keeps_to_the_selected_record()
    {
        var ab = new ServerConnection { Id = "ab", ServerNames = A + "\n" + B };
        var other = new ServerConnection { Id = "c", ServerNames = "sqltriage-wp2b-no-such-host-c" };
        var target = SelectedServerResolver.ResolveSelected(Manager(ab, other), "ab", "sqltriage-wp2b-no-such-host-c");
        Assert.Equal(A, target!.Server);
        Assert.Same(ab, target.Record);
    }

    [Fact]
    public void ResolveSelected_no_selected_record_or_an_unknown_id_resolves_to_nothing()
    {
        var record = new ServerConnection { Id = "ab", ServerNames = A + "\n" + B };
        Assert.Null(SelectedServerResolver.ResolveSelected(Manager(record), null, B));
        Assert.Null(SelectedServerResolver.ResolveSelected(Manager(record), "", B));
        Assert.Null(SelectedServerResolver.ResolveSelected(Manager(record), "gone", B));
    }
}
