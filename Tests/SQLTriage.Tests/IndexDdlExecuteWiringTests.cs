/* In the name of God, the Merciful, the Compassionate */

// ── IndexDdlExecuteWiringTests (lane index-ddl-guardrails, 2026-10-07) ───────────────────────
//
// INVARIANT I-6. Index DDL is never executed in one click: the plan viewer's "Execute on server" asks
// the operator to confirm first (ruling 2026-10-07 answer 3), the confirmation states the prerequisites,
// what the statement locks and the rollback, and the outcome shown afterwards is the REAL one.
//
// (a) STRUCTURE (IL): ExecuteSingleIndex's only caller is ExecuteIndexFromOperator, and in that method's
//     async state machine the confirm call (IJSRuntime.InvokeAsync<bool> with the literal "confirm")
//     comes BEFORE the call to ExecuteSingleIndex, in instruction order.
// (b) BEHAVIOUR, through a reflection rig of the real component (the DdlJournalingTests shape): a "no"
//     runs nothing; a "yes" runs on into ExecuteSingleIndex. ⚠ The rig has no renderer and no
//     connection manager, so a "yes" stops inside ExecuteSingleIndex (its first InvokeAsync faults)
//     BEFORE Journal.RecordAttempt, which sits behind the connection lookup. The evidence that the
//     confirm is the gate is therefore _indexIsExecuting, set inside ExecuteSingleIndex: false after a
//     "no", true after a "yes". In community, No-Pants is compiled off and every caller is refused
//     before the confirm, which is asserted instead.
// (c) OUTCOME HONESTY: No-Pants off and an unauthorized caller each return a non-"created" outcome; and,
//     a TRIPWIRE (character scan of queryPlanV2.js), the JS prints "Index created" only on "created".
//     The outcome of a statement that WAS sent (created / failed) is guarded live by IndexDdlExecuteLiveTests.
// (d) A TRIPWIRE (character scan, fix round 1): the Execute button renders only behind the availability flag
//     QueryPlanModal sets from No-Pants, run_scripts and a live connection.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public class IndexDdlExecuteWiringTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ITestOutputHelper _out;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public IndexDdlExecuteWiringTests(ITestOutputHelper output)
    {
        _out = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "iddl-wiring-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* test cleanup */ }
    }

    private static Type Modal => typeof(SQLTriage.Components.Shared.QueryPlanModal);

    // ── (a) IL ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ExecuteSingleIndex_is_called_only_from_ExecuteIndexFromOperator()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "the single caller of ExecuteSingleIndex, read off Release IL");
        var callers = ProductIl.AllCalls()
            .Where(c => c.Callee.DeclaringType == Modal && c.Callee.Name == "ExecuteSingleIndex")
            .Select(c => ProductIl.OwnerOf(c.Caller).Key)
            .Distinct()
            .ToList();
        callers.Should().Equal(new[] { Modal.FullName + ".ExecuteIndexFromOperator" },
            "every path to the CREATE INDEX goes through the method that asks for the confirmation first");
    }

    [Fact]
    public void The_confirm_call_precedes_ExecuteSingleIndex_in_the_state_machine()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, "the instruction order of the confirm call before ExecuteSingleIndex in MoveNext, read off Release IL");
        var entry = Modal.GetMethod("ExecuteIndexFromOperator", BindingFlags.Instance | BindingFlags.Public)!;
        entry.Should().NotBeNull();
        var sm = entry.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        sm.Should().NotBeNull("ExecuteIndexFromOperator is async; its body lives in a state machine");
        var moveNext = sm!.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        var il = moveNext.GetMethodBody()!.GetILAsByteArray()!;
        var ins = SessionSafetyAnalyzer.Decode(il);

        int confirmLiteral = -1, confirmCall = -1, execute = -1;
        foreach (var i in ins)
        {
            if (i.Op == OpCodes.Ldstr && moveNext.Module.ResolveString(i.Token) == "confirm" && confirmLiteral < 0)
                confirmLiteral = i.Offset;
            if (i.Op.OperandType != OperandType.InlineMethod) continue;
            var callee = SessionSafetyAnalyzer.Resolve(moveNext.Module, i.Token, moveNext);
            if (callee is null) continue;
            if (callee.Name == "InvokeAsync" && callee is MethodInfo mi && mi.IsGenericMethod
                && mi.GetGenericArguments()[0] == typeof(bool)
                && (mi.DeclaringType == typeof(IJSRuntime) || mi.DeclaringType == typeof(JSRuntimeExtensions))
                && confirmLiteral >= 0 && confirmCall < 0)
                confirmCall = i.Offset;
            if (callee.DeclaringType == Modal && callee.Name == "ExecuteSingleIndex" && execute < 0)
                execute = i.Offset;
        }

        confirmLiteral.Should().BeGreaterThan(-1, "the literal \"confirm\" must be loaded in ExecuteIndexFromOperator");
        confirmCall.Should().BeGreaterThan(-1, "the confirm must be asked through IJSRuntime.InvokeAsync<bool>");
        execute.Should().BeGreaterThan(-1, "haystack: the walk must see the ExecuteSingleIndex call");
        confirmCall.Should().BeLessThan(execute, "the confirmation must come BEFORE the statement can run");
    }

    // ── (b) behaviour ─────────────────────────────────────────────────────────────────────────

    private AuditLogService NewAudit() => new(Path.Combine(_tempDir, "audit"), startFlushTimer: false);

    private ChangeItemService NewLedger() =>
        new(NullLogger<ChangeItemService>.Instance, audit: null, dbPath: Path.Combine(_tempDir, "change-items.db"));

    private List<AuditLogEntry> ReadAudit()
    {
        var dir = Path.Combine(_tempDir, "audit");
        if (!Directory.Exists(dir)) return new List<AuditLogEntry>();
        return Directory.GetFiles(dir, "audit-*.jsonl")
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .SelectMany(File.ReadAllLines)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => JsonSerializer.Deserialize<AuditLogEntry>(l, Json)!)
            .ToList();
    }

    private async Task<AppUserState> CircuitAsync(string ip)
    {
        var configPath = Path.Combine(_tempDir, "rbac-config-" + Guid.NewGuid().ToString("N") + ".json");
        var usersPath = Path.Combine(_tempDir, "rbac-users-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(configPath, JsonSerializer.Serialize(new RbacConfig()));
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        var services = new ServiceCollection();
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = ctx });
        var state = new AppUserState(
            HostEnvironmentInfo.BrowserHosted,
            new RbacService(NullLogger<RbacService>.Instance, configPath, usersPath),
            services.BuildServiceProvider(),
            NullLogger<AppUserState>.Instance);
        await state.InitAsync();
        return state;
    }

    /// <summary>The console user on an unconfigured install: run_scripts via the bootstrap hatch.</summary>
    private Task<AppUserState> AllowedAsync() => CircuitAsync("::ffff:127.0.0.1");

    /// <summary>An unauthenticated LAN circuit: no run_scripts.</summary>
    private Task<AppUserState> DeniedAsync() => CircuitAsync("192.168.10.32");

    private (object Component, FakeJsRuntime Js) NewModal(AppUserState state, AuditLogService audit, ChangeItemService ledger,
                                                          bool? confirm, bool noPants = true)
    {
        var component = Activator.CreateInstance(Modal, nonPublic: true)!;
        var settings = new UserSettingsService(Path.Combine(_tempDir, "user-settings-" + Guid.NewGuid().ToString("N") + ".json"));
        settings.SetNoPantsMode(noPants);
        var js = new FakeJsRuntime();
        if (confirm.HasValue) js.Answers["confirm"] = confirm.Value;

        Inject(component, state);
        Inject(component, settings);
        Inject(component, new SQLTriage.Data.Services.NoPantsGate(settings)); // S12 now asks the shared gate over these settings
        Inject(component, new ToastService());
        Inject(component, new DdlJournal(audit, ledger));
        Inject(component, js);

        Modal.GetProperty("PlanXml")!.SetValue(component,
            "<ShowPlanXML><RelOp><IndexScan><Object Database=\"[db]\" Schema=\"[dbo]\" Table=\"[t]\" /></IndexScan></RelOp></ShowPlanXML>");
        Modal.GetProperty("ConnectionId")!.SetValue(component, "conn-probe");
        Modal.GetProperty("ServerName")!.SetValue(component, "SRV-PROBE");
        Modal.GetProperty("DatabaseName")!.SetValue(component, "master");
        return (component, js);
    }

    private static void Inject(object component, object service)
    {
        var matches = component.GetType()
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(p => p.GetCustomAttributes(typeof(InjectAttribute), inherit: true).Any())
            .Where(p => p.PropertyType.IsAssignableFrom(service.GetType()))
            .ToList();
        matches.Count.Should().Be(1, $"QueryPlanModal must have exactly one injected {service.GetType().Name}-compatible property");
        matches[0].SetValue(component, service);
    }

    private static SuggestedIndexSpec Spec() => new() { Database = "db", Schema = "dbo", Table = "t", KeyColumns = new() { "a" }, IncludeColumns = new() { "b" } };

    private static async Task<(Exception? Thrown, string? Outcome)> ExecuteAsync(object component, SuggestedIndexSpec spec)
    {
        var method = Modal.GetMethod("ExecuteIndexFromOperator", BindingFlags.Instance | BindingFlags.Public)!;
        try { return (null, await (Task<string>)method.Invoke(component, new object?[] { spec })!); }
        catch (TargetInvocationException ex) { return (ex.InnerException ?? ex, null); }
        catch (Exception ex) { return (ex, null); }
    }

    private static bool IsExecuting(object component)
        => (bool)Modal.GetField("_indexIsExecuting", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(component)!;

    private static int ConfirmCalls(FakeJsRuntime js) => js.Calls.Count(c => c.Identifier == "confirm");

    [Fact]
    public async Task A_no_runs_nothing_and_asks_once_with_the_guardrail_text()
    {
        using var audit = NewAudit();
        using var ledger = NewLedger();
        var (component, js) = NewModal(await AllowedAsync(), audit, ledger, confirm: false);

        var (thrown, outcome) = await ExecuteAsync(component, Spec());
        thrown.Should().BeNull();

        if (BuildModules.Community)
        {
            outcome.Should().StartWith("refused:", "No-Pants is compiled off in community: refused before any confirm");
            ConfirmCalls(js).Should().Be(0);
            ReadAudit().Should().NotContain(e => e.EventType == AuditEventType.DdlAttempted);
            return;
        }

        outcome.Should().Be("declined");
        ConfirmCalls(js).Should().Be(1, "the operator is asked exactly once");
        var prompt = (string)js.Calls.Single(c => c.Identifier == "confirm").Args![0]!;
        prompt.Should().Contain("CREATE NONCLUSTERED INDEX").And.Contain(" ON [db].[dbo].[t] ([a]) INCLUDE ([b])")
            .And.Contain("Prerequisites: ").And.Contain("What it locks: ").And.Contain("Rollback: DROP INDEX [")
            .And.Contain("journaled before it runs");
        ReadAudit().Should().NotContain(e => e.EventType == AuditEventType.DdlAttempted, "a 'no' sends nothing");
        IsExecuting(component).Should().BeFalse("no execution state may be set behind a 'no'");
    }

    [Fact]
    public async Task A_yes_runs_on_into_ExecuteSingleIndex_so_the_confirm_is_the_gate_not_a_no_op()
    {
        using var audit = NewAudit();
        using var ledger = NewLedger();
        var (component, js) = NewModal(await AllowedAsync(), audit, ledger, confirm: true);

        var (thrown, outcome) = await ExecuteAsync(component, Spec());

        if (BuildModules.Community)
        {
            thrown.Should().BeNull();
            outcome.Should().StartWith("refused:");
            IsExecuting(component).Should().BeFalse();
            return;
        }

        ConfirmCalls(js).Should().Be(1);
        thrown.Should().NotBeNull(
            "past a 'yes' the call runs on into ExecuteSingleIndex, where the unattached component's first "
            + "InvokeAsync(StateHasChanged) faults (no renderer in this rig)");
        IsExecuting(component).Should().BeTrue("_indexIsExecuting is set inside ExecuteSingleIndex, past the confirm");
    }

    [Fact]
    public async Task A_confirm_that_throws_is_a_decline()
    {
        using var audit = NewAudit();
        using var ledger = NewLedger();
        var (component, js) = NewModal(await AllowedAsync(), audit, ledger, confirm: true);
        js.ThrowOnInvoke = new JSException("no interop");

        var (thrown, outcome) = await ExecuteAsync(component, Spec());
        thrown.Should().BeNull();
        if (BuildModules.Community) { outcome.Should().StartWith("refused:"); return; }
        outcome.Should().Be("declined", "an unaskable question is not a yes");
        IsExecuting(component).Should().BeFalse();
    }

    // ── (c) outcome honesty ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task No_pants_off_returns_a_refusal_never_created()
    {
        using var audit = NewAudit();
        using var ledger = NewLedger();
        var (component, js) = NewModal(await AllowedAsync(), audit, ledger, confirm: true, noPants: false);

        var (thrown, outcome) = await ExecuteAsync(component, Spec());
        thrown.Should().BeNull();
        outcome.Should().StartWith("refused:").And.NotBe("created");
        ConfirmCalls(js).Should().Be(0);
        ReadAudit().Should().BeEmpty();
    }

    [Fact]
    public async Task An_unauthorized_caller_gets_a_refusal_never_created()
    {
        using var audit = NewAudit();
        using var ledger = NewLedger();
        var state = await DeniedAsync();
        state.IsAuthorized("run_scripts").Should().BeFalse("precondition");
        var (component, js) = NewModal(state, audit, ledger, confirm: true);

        var (thrown, outcome) = await ExecuteAsync(component, Spec());
        thrown.Should().BeNull();
        outcome.Should().StartWith("refused:").And.NotBe("created");
        ConfirmCalls(js).Should().Be(0, "an unauthorized caller is refused before the confirm");
        ReadAudit().Should().BeEmpty();
    }

    [Fact]
    public async Task A_spec_for_a_table_the_plan_does_not_read_is_refused_before_the_confirm()
    {
        using var audit = NewAudit();
        using var ledger = NewLedger();
        var (component, js) = NewModal(await AllowedAsync(), audit, ledger, confirm: true);
        var other = Spec();
        other.Table = "not_in_this_plan";

        var (thrown, outcome) = await ExecuteAsync(component, other);
        thrown.Should().BeNull();
        outcome.Should().StartWith("refused:");
        ConfirmCalls(js).Should().Be(0);
        if (!BuildModules.Community)
            ReadAudit().Should().ContainSingle(e => e.EventType == AuditEventType.DdlBlocked, "critic C18: the target must be a table the plan reads");
    }

    /// <summary>
    /// TRIPWIRE (character scan of queryPlanV2.js): "Index created" is printed in exactly one place, inside
    /// the branch for the outcome "created". Until 2026-10-07 it was printed after every call that did not
    /// throw, refusals and failures included (brief P9).
    /// </summary>
    [Fact]
    public void Tripwire_the_javascript_prints_index_created_only_for_the_created_outcome()
    {
        var js = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "wwwroot", "scripts", "queryPlanV2.js"));
        var branch = js.IndexOf("if (outcome === 'created') {", StringComparison.Ordinal);
        branch.Should().BeGreaterThan(-1, "the execute handler must branch on the returned outcome");
        var occurrences = System.Text.RegularExpressions.Regex.Matches(js, "'Index created'").Count;
        occurrences.Should().Be(1, "'Index created' is printed in one place only");
        var at = js.IndexOf("'Index created'", StringComparison.Ordinal);
        at.Should().BeGreaterThan(branch);
        js.Substring(branch, at - branch).Should().NotContain("} else", "and that place is inside the 'created' branch");
        js.Should().Contain("invokeMethodAsync('ExecuteIndexFromOperator', spec)", "the JS sends the spec, never a statement");
    }

    /// <summary>
    /// TRIPWIRE (character scan of queryPlanV2.js and QueryPlanModal.razor, whitespace collapsed): it reads
    /// characters, not structure, so a rewrite that keeps the behaviour can turn it red and a split
    /// expression can slip past it. Fix round 1 (verifier VF-4, gate F3): "Execute on server" is rendered
    /// only when C# said execution can work (brief stage 4(d); before this lane a dead button was offered
    /// with No-Pants off, brief P9). Two halves: (1) the JS creates the button only inside
    /// <c>if (_dotNetRef &amp;&amp; _indexExecutionAvailable)</c>, the flag starts false and the setter
    /// accepts only <c>true</c>; (2) QueryPlanModal makes exactly one setIndexExecutionAvailable call, and
    /// it passes <c>GetNoPantsMode() &amp;&amp; MayCreateIndex &amp;&amp; !string.IsNullOrEmpty(ConnectionId)</c>.
    /// C# still re-checks every condition on each call, so this guards a dead button, not a bypass.
    /// </summary>
    [Fact]
    public void Tripwire_the_execute_button_renders_only_when_csharp_says_execution_is_available()
    {
        static string Collapse(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ");
        var root = RawPassedScan.RepoRoot().FullName;
        var js = Collapse(File.ReadAllText(Path.Combine(root, "wwwroot", "scripts", "queryPlanV2.js")));
        var razor = Collapse(File.ReadAllText(Path.Combine(root, "Components", "Shared", "QueryPlanModal.razor")));

        // (1) the JS gate.
        const string gate = "if (_dotNetRef && _indexExecutionAvailable) {";
        var gateAt = js.IndexOf(gate, StringComparison.Ordinal);
        gateAt.Should().BeGreaterThan(-1, "the Execute button is created only behind the availability flag");
        var buttonAt = js.IndexOf("'Execute on server'", StringComparison.Ordinal);
        buttonAt.Should().BeGreaterThan(gateAt, "haystack and order: the first time the button text appears is inside the gate");
        var between = js.Substring(gateAt + gate.Length, buttonAt - gateAt - gate.Length);
        (between.Count(c => c == '{') - between.Count(c => c == '}')).Should().BeGreaterThanOrEqualTo(0,
            "the button text must sit inside the gate's block, not after it closes");
        js.Should().Contain("let _indexExecutionAvailable = false;", "the flag starts false: no button until C# answers");
        js.Should().Contain("_indexExecutionAvailable = available === true;", "only a real true opens the gate");

        // (2) the C# side sets the flag from the three conditions the click re-checks.
        System.Text.RegularExpressions.Regex.Matches(razor, "setIndexExecutionAvailable").Count
            .Should().Be(1, "one place decides the flag");
        razor.Should().Contain(
            "\"queryPlanInteropV2.setIndexExecutionAvailable\", UserSettings.GetNoPantsMode() && MayCreateIndex && !string.IsNullOrEmpty(ConnectionId))",
            "the button is offered only with No-Pants on, run_scripts held and a live connection");
    }
}
