/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (lane sweep2-sec1, the credential boundary stated at <see cref="SelectedServerResolver"/>):
/// every dashboard act that reaches a server builds its connection string from the saved record that OWNS
/// that server. <c>DynamicDashboard</c> has three such acts: <c>ExecuteActionSqlAsync</c> (action DDL),
/// <c>RunAgentJobAsync</c> (starts an Agent job) and <c>ShowJobDetails</c> (reads msdb). Before this lane
/// all three took the FIRST enabled record and sent its login to whatever server was selected. WP2b's
/// gate proved the mechanism (a record's login goes to any name it is handed); these tests drive the
/// REAL component.
///
/// <para><b>How, with no renderer and no SQL.</b> The component is built by reflection with a real
/// <see cref="ServerConnectionManager"/> holding two records and an authorised loopback
/// <see cref="AppUserState"/>, the rig of <c>RbacRound4RegressionTests</c>. Every server name ends in
/// <c>.invalid</c>, which never resolves. An act that passes its target check is called with a token that
/// is already cancelled, so <c>SqlConnection.OpenAsync</c> gives up before any network attempt. A refusal
/// is returned BEFORE the connection object exists, so an act that refuses cannot reach that point.</para>
///
/// <para>Community-compiled, so both profiles run it. <c>ServerListConnectionCensusTests</c> is the IL
/// guard for the same rule across the whole product.</para>
/// </summary>
public sealed class DashboardActionTargetTests : IDisposable
{
    private const string Client1Server = "client1-sql.invalid";
    private const string Client2Server = "client2-sql.invalid";
    private const string Unowned = "sqlwatch-found-sql.invalid";
    private const string DisabledOwned = "disabled-owner-sql.invalid";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sec1-dashboard-" + Guid.NewGuid().ToString("N"));

    public DashboardActionTargetTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    [Fact]
    public async Task A_server_owned_by_the_second_record_gets_the_second_records_login_and_never_the_firsts()
    {
        var dashboard = await DashboardWith(selected: Client2Server);

        var (target, refusal) = dashboard.ResolveActionTarget(Client2Server);

        Assert.Null(refusal);
        Assert.NotNull(target);
        Assert.Equal("client2", target!.Record.Id);
        var built = new SqlConnectionStringBuilder(target.Record.GetConnectionString(target.Server, "master"));
        Assert.Equal(Client2Server, built.DataSource);
        Assert.Equal("client2_login", built.UserID);
        Assert.DoesNotContain("client1_login", built.ConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_server_owned_by_the_first_record_still_gets_the_first_records_login()
    {
        var dashboard = await DashboardWith(selected: Client1Server);

        var (target, _) = dashboard.ResolveActionTarget(Client1Server.ToUpperInvariant());

        Assert.Equal("client1", target!.Record.Id);
        Assert.Equal(Client1Server, target.Server);   // the record's own spelling
        Assert.Equal("client1_login", new SqlConnectionStringBuilder(
            target.Record.GetConnectionString(target.Server, "master")).UserID);
    }

    [Theory]
    [InlineData(Unowned)]
    [InlineData("ALL")]
    public async Task A_server_no_record_lists_is_refused_with_a_reason_that_names_it(string selected)
    {
        var dashboard = await DashboardWith(selected);

        var (target, refusal) = dashboard.ResolveActionTarget(selected);

        Assert.Null(target);
        Assert.False(string.IsNullOrWhiteSpace(refusal));
        if (selected == "ALL")
            Assert.Contains("one server", refusal, StringComparison.OrdinalIgnoreCase);
        else
        {
            Assert.Contains(selected, refusal, StringComparison.Ordinal);
            Assert.Contains("saved connection first", refusal, StringComparison.Ordinal);
        }
        AssertVoice(refusal!);
    }

    /// <summary>
    /// The refusal's exact words, pinned. <c>ResolveActionTarget</c> passes GetEnabledConnections() to
    /// TargetFor, and <c>SelectedServerResolver.OwnerOf</c> skips a record that is not enabled, while the
    /// dashboard's own dropdown is built from GetConnections(), which returns EVERY record. So a server
    /// listed only by a DISABLED record reaches this refusal. Until fix round 1 it was told the server
    /// "is not in any saved connection" and to add one: false, and following it creates a duplicate
    /// record. No test pinned the wording, which is how that got through.
    /// </summary>
    [Theory]
    [InlineData(Unowned, false)]
    [InlineData(DisabledOwned, true)]
    public async Task A_server_no_ENABLED_record_lists_is_refused_with_the_pinned_wording(string selected, bool disabledOwner)
    {
        var dashboard = await DashboardWith(selected, disabledOwner: disabledOwner);

        var (target, refusal) = dashboard.ResolveActionTarget(selected);

        Assert.Null(target);
        Assert.Equal(selected + " is not in any enabled saved connection. SQLTriage only sends a saved login to "
                     + "the servers its connection lists. Add " + selected + " as a saved connection first, or "
                     + "enable the saved connection that lists it.", refusal);
        AssertVoice(refusal!);
    }

    [Fact]
    public async Task Nothing_selected_uses_the_first_record_that_lists_a_server_on_its_own_server()
    {
        var dashboard = await DashboardWith(selected: "", blankFirst: true);

        var (target, refusal) = dashboard.ResolveActionTarget("");

        Assert.Null(refusal);
        Assert.Equal("client1", target!.Record.Id);
        Assert.Equal(Client1Server, target.Server);
    }

    /// <summary>
    /// The two acts that return a result, called for real. An unowned selection returns the refusal.
    /// An owned one gets past the target check and reaches <c>OpenAsync</c> on a cancelled token: that
    /// is the positive control proving the refusal came from the target check and not from somewhere
    /// earlier.
    /// </summary>
    [Theory]
    [InlineData("ExecuteActionSqlAsync")]
    [InlineData("RunAgentJobAsync")]
    public async Task The_result_acts_refuse_an_unowned_server_and_proceed_for_an_owned_one(string act)
    {
        var refused = await DashboardWith(Unowned);
        (bool Success, string Message) result = default;
        var reached = await Record.ExceptionAsync(async () => result = await InvokeResultAct(refused, act));
        Assert.True(reached == null,
            act + " went on to open a connection to " + Unowned + ", a server no saved connection lists, "
            + "instead of refusing. It threw " + reached?.GetType().Name + " from the cancelled OpenAsync, so it "
            + "had built a connection string with some other record's login.");
        var (success, message) = result;
        Assert.False(success, act + " reported success for a server no saved connection lists.");
        Assert.Contains(Unowned, message, StringComparison.Ordinal);
        Assert.Contains("saved connection first", message, StringComparison.Ordinal);

        var owned = await DashboardWith(Client2Server);
        var thrown = await Record.ExceptionAsync(() => InvokeResultAct(owned, act));
        Assert.True(thrown is OperationCanceledException,
            act + " did not reach the connection for an owned server (expected the cancelled OpenAsync), got: "
            + (thrown?.GetType().Name ?? "no exception") + " " + thrown?.Message);
    }

    /// <summary>
    /// <c>ShowJobDetails</c> returns nothing, so the refusal is read from the modal's state. The component
    /// has no renderer, so its first <c>StateHasChanged</c> throws; the target is captured before that,
    /// and the refusal field is set before it too.
    /// </summary>
    [Fact]
    public async Task Job_details_for_an_unowned_server_shows_the_refusal_and_loads_nothing()
    {
        var dashboard = await DashboardWith(Unowned);
        var method = typeof(DynamicDashboard).GetMethod("ShowJobDetails", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.True(method != null, "DynamicDashboard.ShowJobDetails has gone; this test moves with it.");

        var thrown = await Record.ExceptionAsync(async () => await (Task)method!.Invoke(dashboard, new object?[] { "SomeJob" })!);
        Assert.True(thrown == null || thrown is InvalidOperationException,
            "ShowJobDetails failed with something other than the missing renderer: " + thrown);

        var refusal = (string?)Field(dashboard, "_jobDetailsRefusal");
        Assert.NotNull(refusal);
        Assert.Contains(Unowned, refusal, StringComparison.Ordinal);
        Assert.False((bool)Field(dashboard, "_jobDetailsLoading")!);
        Assert.Null(Field(dashboard, "_jobDetailsData"));
    }

    // ── Rig ─────────────────────────────────────────────────────────────

    private static void AssertVoice(string text)
    {
        Assert.DoesNotContain((char)0x2014, text);   // em dash
        Assert.DoesNotContain((char)0x2013, text);   // en dash
    }

    private static async Task<(bool Success, string Message)> InvokeResultAct(DynamicDashboard dashboard, string act)
    {
        var method = typeof(DynamicDashboard).GetMethod(act, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.True(method != null, "DynamicDashboard." + act + " has gone; this test moves with it.");
        var cancelled = new CancellationToken(canceled: true);
        var args = method!.GetParameters().Length == 3
            ? new object?[] { "CREATE INDEX ix ON dbo.t(c)", cancelled, null }
            : new object?[] { "SomeJob", cancelled };

        var task = (Task<(bool, string)>)method.Invoke(dashboard, args)!;
        return await task;
    }

    private async Task<DynamicDashboard> DashboardWith(string selected, bool blankFirst = false,
                                                       bool disabledOwner = false)
    {
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json"));
        if (blankFirst)
            Assert.True(manager.AddConnection(new ServerConnection
            {
                Id = "blank", ServerNames = "", UseWindowsAuthentication = false, Username = "blank_login",
            }).Succeeded, "the blank record could not be added");
        Assert.True(manager.AddConnection(new ServerConnection
        {
            Id = "client1", ServerNames = Client1Server, UseWindowsAuthentication = false, Username = "client1_login",
        }).Succeeded, "record client1 could not be added");
        Assert.True(manager.AddConnection(new ServerConnection
        {
            Id = "client2", ServerNames = Client2Server, UseWindowsAuthentication = false, Username = "client2_login",
        }).Succeeded, "record client2 could not be added");
        if (disabledOwner)
        {
            Assert.True(manager.AddConnection(new ServerConnection
            {
                Id = "disabled", ServerNames = DisabledOwned, UseWindowsAuthentication = false,
                Username = "disabled_login", IsEnabled = false,
            }).Succeeded, "the disabled record could not be added");
            Assert.DoesNotContain(manager.GetEnabledConnections(), c => c.Id == "disabled");
            Assert.Contains(manager.GetConnections(), c => c.Id == "disabled");
        }

        var dashboard = (DynamicDashboard)Activator.CreateInstance(typeof(DynamicDashboard), nonPublic: true)!;
        SQLTriage.Tests.FakeNoPantsGate.OpenOn(dashboard); // lane server-capture-nopants-gate: this test exercises what is behind the gate
        Inject(dashboard, manager);
        var circuit = await AuthorisedLoopbackCircuit();
        Inject(dashboard, circuit);
        // Since 2026-10-15 (lane one-instance-selector-scales-to-many) the dashboard has no selection of its own:
        // its acts read the SHARED selected instance. The shared write (IServerContextService.SelectInstanceAsync)
        // refuses an unowned name, so this rig writes the singleton directly to reach the act's own refusal,
        // which stays as the credential boundary's second line.
        var selector = new GlobalInstanceSelector(NullLogger<GlobalInstanceSelector>.Instance);
        Assert.True(selector.SetSelectedInstance(selected, ConnectionRetargetGrant.ForCaller(circuit, "run_scripts")));
        Inject(dashboard, selector);
        return dashboard;
    }

    private static void Inject<T>(DynamicDashboard dashboard, T service)
    {
        var props = typeof(DynamicDashboard).GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(p => p.GetCustomAttributes(typeof(InjectAttribute), inherit: true).Any() && p.PropertyType == typeof(T))
            .ToList();
        Assert.True(props.Count == 1, "DynamicDashboard must inject exactly one " + typeof(T).Name + "; found " + props.Count + ".");
        props[0].SetValue(dashboard, service);
    }

    private static object? Field(object o, string name) =>
        o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(o);

    private async Task<AppUserState> AuthorisedLoopbackCircuit()
    {
        var configPath = Path.Combine(_dir, "rbac-config.json");
        File.WriteAllText(configPath, JsonSerializer.Serialize(new RbacConfig()));
        var rbac = new RbacService(NullLogger<RbacService>.Instance, configPath, Path.Combine(_dir, "rbac-users.json"));

        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:127.0.0.1");
        var services = new ServiceCollection();
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = ctx });

        var state = new AppUserState(HostEnvironmentInfo.BrowserHosted, rbac,
            services.BuildServiceProvider(), NullLogger<AppUserState>.Instance);
        await state.InitAsync();
        Assert.True(state.IsAuthorized("run_scripts"), "the loopback rig is not authorised for run_scripts, so no act would reach its target check");
        return state;
    }
}
