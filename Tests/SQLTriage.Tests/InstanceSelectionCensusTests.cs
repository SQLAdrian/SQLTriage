/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INV-1 and INV-6 of lane one-instance-selector-scales-to-many (2026-10-15).
///
/// <para><b>The invariant.</b> The application's selection is the PAIR
/// (<see cref="GlobalInstanceSelector.SelectedInstance"/>, <see cref="ServerConnectionManager.CurrentServer"/>) and the
/// two never disagree. Every write goes through <see cref="ServerContextService.SelectInstanceAsync"/> (or its
/// by-record-id form <see cref="ServerContextService.SetServerAsync"/> and the bootstrap
/// <see cref="ServerContextService.EstablishAsync"/>), which sets both or refuses both. A name no enabled record
/// owns is never written; "ALL" is never written.</para>
///
/// <para><b>STRUCTURAL, from the compiled IL</b> (<see cref="ProductIl"/>: every call / callvirt / ldftn operand
/// resolved from its metadata token, compiler-generated bodies mapped back to their owner). Both profiles. It pins
/// ZERO offenders and a liveness floor of more than 0 callers seen, never a count: IL is configuration-specific.
/// The markup half (<see cref="Tripwire_no_page_renders_a_second_selector_or_writes_an_edge_in_markup"/>) reads
/// CHARACTERS and is a tripwire, not the guarantee; this class's IL facts are the guarantee.</para>
/// </summary>
public sealed class InstanceSelectionCensusTests : IDisposable
{
    // ── The allow-sets, by OWNER type full name (strings: several owners are full-profile-only pages). ──

    /// <summary>Who may call the two raw edges (and the by-id front door that wraps them).</summary>
    internal static readonly IReadOnlyDictionary<string, string> RawEdgeWriters = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Data.Services.ServerContextService"] =
            "THE shared write: SelectInstanceAsync / SetServerAsync / EstablishAsync set the record and the instance "
            + "together under one process-wide lock, or refuse both.",
        ["SQLTriage.Pages.Servers"] =
            "Connect: on the first add, SetServerAsync(newId, ConnectionRetargetGrant.Establish), which the manager "
            + "refuses once a server is selected. By record id, through the shared front door.",
    };

    /// <summary>Who may call the name-based write and the bootstrap.</summary>
    internal static readonly IReadOnlyDictionary<string, string> SelectionWriters = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Components.Shared.ServerSelector"] =
            "The ONE selector, Global mode (MainLayout): PickGlobalAsync on execute_checks, and the single first-load "
            + "EstablishAsync. Page modes never call either.",
    };

    /// <summary>Who may READ the selected instance. Every one reads; none writes (the census above).</summary>
    internal static readonly IReadOnlyDictionary<string, string> InstanceReaders = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SQLTriage.Components.Shared.ServerSelector"] = "labels the selection and highlights its row",
        ["SQLTriage.Data.SqlServerConnectionFactory"] = "THE resolver of the ambient connection",
        ["SQLTriage.Data.SelectedServerResolver"] = "the page form Resolve(connections, selector)",
        ["SQLTriage.Components.Shared.DynamicDashboard"] = "targets and labels the shared selection (INV-3)",
        ["SQLTriage.Pages.Sessions"] = "labels the shared selection in its header",
        ["SQLTriage.Pages.SessionsTimeline"] = "labels the shared selection and names the server its subscription samples",
        ["SQLTriage.Components.Dashboards.PainNowPanel"] = "says which instance its sample came from",
        ["SQLTriage.Components.Shared.DynamicPanel"] = "names the server for the deadlock viewer",
        ["SQLTriage.Components.Shared.PanelEditorModal"] = "resolves ONE server for test-query / detect-columns",
        ["SQLTriage.Data.Services.MetricHistoryCollectorService"] = "tags collected history with the selected instance",
    };

    private static bool IsRawEdgeWrite(MethodBase callee) =>
        (callee.DeclaringType == typeof(GlobalInstanceSelector) && callee.Name == nameof(GlobalInstanceSelector.SetSelectedInstance))
        || ((callee.DeclaringType == typeof(ServerConnectionManager) || callee.DeclaringType == typeof(IServerConnectionManager))
            && callee.Name == nameof(ServerConnectionManager.SetCurrentServer))
        || ((callee.DeclaringType == typeof(IServerContextService) || callee.DeclaringType == typeof(ServerContextService))
            && callee.Name == nameof(IServerContextService.SetServerAsync));

    private static bool IsSelectionWrite(MethodBase callee) =>
        (callee.DeclaringType == typeof(IServerContextService) || callee.DeclaringType == typeof(ServerContextService))
        && (callee.Name == nameof(IServerContextService.SelectInstanceAsync) || callee.Name == nameof(IServerContextService.EstablishAsync));

    private static bool IsInstanceRead(MethodBase callee) =>
        callee.DeclaringType == typeof(GlobalInstanceSelector) && callee.Name == "get_SelectedInstance";

    private static List<(string Owner, string Caller, string Callee)> Callers(Func<MethodBase, bool> want) =>
        ProductIl.AllCalls()
            .Where(c => want(c.Callee))
            .Select(c => (ProductIl.OwnerOf(c.Caller).Type.FullName ?? "?", ProductIl.OwnerOf(c.Caller).Key, c.Callee.DeclaringType!.Name + "." + c.Callee.Name))
            .Distinct()
            .ToList();

    private static void AssertOnlyAllowed(List<(string Owner, string Caller, string Callee)> seen, IReadOnlyDictionary<string, string> allow, string what)
    {
        Assert.True(seen.Count > 0, "liveness: no caller of " + what + " was found in the product IL; this census has gone blind.");
        var offenders = seen.Where(s => !allow.ContainsKey(s.Owner))
                            .Select(s => s.Caller + " -> " + s.Callee)
                            .OrderBy(s => s, StringComparer.Ordinal)
                            .ToList();
        Assert.True(offenders.Count == 0,
            "These members " + what + " outside the allow-set. The application's selection has ONE writer "
            + "(IServerContextService.SelectInstanceAsync, called by ServerSelector in Global mode); a page that "
            + "writes an edge itself lets the two edges disagree (the 2026-09-28 dashboard that named MSI\\NEW2022 "
            + "while every card showed AG2):\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void Only_the_shared_write_touches_either_edge_of_the_selection()
        => AssertOnlyAllowed(Callers(IsRawEdgeWrite), RawEdgeWriters,
            "call GlobalInstanceSelector.SetSelectedInstance, ServerConnectionManager.SetCurrentServer or IServerContextService.SetServerAsync");

    [Fact]
    public void Only_the_one_selector_calls_the_name_based_write_and_the_bootstrap()
        => AssertOnlyAllowed(Callers(IsSelectionWrite), SelectionWriters,
            "call IServerContextService.SelectInstanceAsync or EstablishAsync");

    [Fact]
    public void Every_reader_of_the_selected_instance_is_listed()
        => AssertOnlyAllowed(Callers(IsInstanceRead), InstanceReaders, "read GlobalInstanceSelector.SelectedInstance");

    [Fact]
    public void Every_allow_set_entry_carries_a_reason()
    {
        foreach (var set in new[] { RawEdgeWriters, SelectionWriters, InstanceReaders })
            foreach (var kv in set)
                Assert.False(string.IsNullOrWhiteSpace(kv.Value), kv.Key + " has no reason.");
    }

    // ── The markup half: a TRIPWIRE, not the guarantee ──────────────────────────────────────────

    /// <summary>
    /// ⚠ A character tripwire, NOT the guarantee: it reads .razor text, so a formatting change can hide an
    /// offender from it. The guarantee is the IL census above (<see cref="InstanceSelectionCensusTests"/>).
    /// It checks that exactly one Global-mode ServerSelector is rendered, by MainLayout, and that no other
    /// .razor file names a write of either edge.
    /// </summary>
    [Fact]
    public void Tripwire_no_page_renders_a_second_selector_or_writes_an_edge_in_markup()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var files = new[] { "Components", "Pages" }
            .Select(d => Path.Combine(root, d))
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.razor", SearchOption.AllDirectories))
            .ToList();
        Assert.True(files.Count > 0, "liveness: no .razor files found");

        var globals = new List<string>();
        var writers = new List<string>();
        foreach (var f in files)
        {
            var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
            var text = File.ReadAllText(f);
            if (Regex.IsMatch(text, @"<ServerSelector\b[^>]*\bGlobal=""true""")) globals.Add(rel);
            if (rel == "Components/Shared/ServerSelector.razor" || rel == "Pages/Servers.razor") continue;
            if (Regex.IsMatch(text, @"\.(SetSelectedInstance|SetCurrentServer|SelectInstanceAsync|EstablishAsync|SetServerAsync)\s*\("))
                writers.Add(rel);
        }

        Assert.Equal(new[] { "Components/Layout/MainLayout.razor" }, globals.ToArray());
        Assert.True(writers.Count == 0, "These .razor files write the selection themselves:\n  " + string.Join("\n  ", writers));
    }

    // ── Behaviour: the shared write, RUN ─────────────────────────────────────────────────────────

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "instance-selection-" + Guid.NewGuid().ToString("N"));
    private readonly RbacRound8GateHarness _rbac = new();

    public InstanceSelectionCensusTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _rbac.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private (ServerConnectionManager Manager, GlobalInstanceSelector Selector, ServerContextService Context,
        ServerConnection First, ServerConnection Second, ServerConnection Disabled) Rig()
    {
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json"));
        var first = new ServerConnection { ServerNames = @".\NEW2022", UseWindowsAuthentication = true, IsEnabled = true };
        var second = new ServerConnection { ServerNames = "SQL-A\nSQL-B", UseWindowsAuthentication = true, IsEnabled = true };
        var disabled = new ServerConnection { ServerNames = "SQL-OFF", UseWindowsAuthentication = true, IsEnabled = false };
        Assert.True(manager.AddConnection(first).Succeeded);
        Assert.True(manager.AddConnection(second).Succeeded);
        Assert.True(manager.AddConnection(disabled).Succeeded);
        var selector = new GlobalInstanceSelector(NullLogger<GlobalInstanceSelector>.Instance);
        return (manager, selector, new ServerContextService(manager, selector), first, second, disabled);
    }

    private ConnectionRetargetGrant Allowed()
    {
        var admin = _rbac.Circuit(AppRoles.Admin);
        Assert.True(admin.IsAuthorized("execute_checks"));
        return ConnectionRetargetGrant.ForCaller(admin, "execute_checks");
    }

    private ConnectionRetargetGrant Denied()
    {
        var viewer = _rbac.Circuit(AppRoles.Viewer);
        Assert.False(viewer.IsAuthorized("execute_checks"));
        return ConnectionRetargetGrant.ForCaller(viewer, "execute_checks");
    }

    private static void AssertPairAgrees(ServerConnectionManager manager, GlobalInstanceSelector selector)
    {
        if (selector.SelectedInstance == null) return; // unset instance = the current record's first server
        var owner = SelectedServerResolver.OwnerOf(manager.GetEnabledConnections(), selector.SelectedInstance);
        Assert.NotNull(owner);
        Assert.Equal(owner!.Id, manager.CurrentServer?.Id);
    }

    [Fact]
    public async Task An_authorised_pick_sets_both_edges_to_the_owning_record_and_its_spelling()
    {
        var (manager, selector, context, _, second, _) = Rig();
        var outcome = await context.SelectInstanceAsync("sql-b", Allowed());

        Assert.True(outcome.Applied);
        Assert.Equal(second.Id, manager.CurrentServer?.Id);
        Assert.Equal("SQL-B", selector.SelectedInstance);
        Assert.Equal(second.Id, context.CurrentServerId);
        AssertPairAgrees(manager, selector);
    }

    [Fact]
    public async Task A_denied_pick_refuses_both_edges()
    {
        var (manager, selector, context, first, _, _) = Rig();
        Assert.True((await context.SelectInstanceAsync(@".\NEW2022", Allowed())).Applied);

        var outcome = await context.SelectInstanceAsync("SQL-A", Denied());

        Assert.False(outcome.Applied);
        Assert.Equal(first.Id, manager.CurrentServer?.Id);
        Assert.Equal(@".\NEW2022", selector.SelectedInstance);
        Assert.Equal(first.Id, context.CurrentServerId);
    }

    [Theory]
    [InlineData(@"MSI\NEW2022")] // a SQLWATCH sql_instance / @@SERVERNAME no record lists
    [InlineData("ALL")]
    [InlineData("SQL-OFF")]      // listed only by a DISABLED record
    [InlineData("")]
    public async Task A_name_no_enabled_record_owns_is_never_written(string name)
    {
        var (manager, selector, context, first, _, _) = Rig();
        Assert.True((await context.SelectInstanceAsync(@".\NEW2022", Allowed())).Applied);

        var outcome = await context.SelectInstanceAsync(name, Allowed());

        Assert.False(outcome.Applied);
        Assert.False(string.IsNullOrEmpty(outcome.RefusedBecause));
        Assert.Equal(first.Id, manager.CurrentServer?.Id);
        Assert.Equal(@".\NEW2022", selector.SelectedInstance);
    }

    [Fact]
    public async Task The_establish_picks_the_first_enabled_record_once_and_never_moves_a_selection()
    {
        var (manager, selector, context, first, second, _) = Rig();
        Assert.Null(manager.CurrentServer);

        Assert.True((await context.EstablishAsync()).Applied);
        Assert.Equal(first.Id, manager.CurrentServer?.Id);
        Assert.Null(selector.SelectedInstance);

        Assert.True((await context.SelectInstanceAsync("SQL-A", Allowed())).Applied);
        var again = await new ServerContextService(manager, selector).EstablishAsync(); // a second tab
        Assert.False(again.Applied);
        Assert.Equal(second.Id, manager.CurrentServer?.Id);
        Assert.Equal("SQL-A", selector.SelectedInstance);
    }

    [Fact]
    public async Task The_by_id_front_door_keeps_the_pair_together()
    {
        var (manager, selector, context, first, second, disabled) = Rig();
        Assert.True((await context.SelectInstanceAsync("SQL-B", Allowed())).Applied);

        Assert.True((await context.SetServerAsync(first.Id, Allowed())).Applied);
        Assert.Equal(first.Id, manager.CurrentServer?.Id);
        Assert.Equal(@".\NEW2022", selector.SelectedInstance);
        AssertPairAgrees(manager, selector);

        Assert.False((await context.SetServerAsync(disabled.Id, Allowed())).Applied);
        Assert.False((await context.SetServerAsync(second.Id, Denied())).Applied);
        Assert.Equal(first.Id, manager.CurrentServer?.Id);
        AssertPairAgrees(manager, selector);
    }
}
