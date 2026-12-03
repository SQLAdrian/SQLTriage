/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT K16 (lane antigravity-waves-1-7-land; queue item statehaschanged-off-dispatcher-event-handlers):
/// <b>a component changes what it renders only on its dispatcher.</b> Code a component runs off the dispatcher (an
/// event handler it subscribes with <c>+=</c>, a timer callback, a <c>Task.Run</c> body, a <c>ContinueWith</c> body)
/// calls <c>StateHasChanged</c>, and writes or mutates a member its markup reads, only inside <c>InvokeAsync(...)</c>.
/// And: <b>a component that reloads when the server changes guards against a stale load</b> (a generation counter or
/// a CancellationTokenSource), so server A's late answer is never shown under server B.
///
/// <para><b>HOW THE SET IS FOUND: FROM SYNTAX TREES.</b> The population is every class in the C# the Razor generator
/// wrote for each <c>.razor</c> file (read through <see cref="RazorGeneratedSources"/>; no <c>.razor</c> text is read)
/// plus its partial in a <c>.razor.cs</c> file. <see cref="DispatcherCensus"/> finds the off-dispatcher roots by
/// node shape: an <c>x += lambda</c>, an <c>x += Method</c> naming a method of the component (the walk then reads that
/// method), <c>new Timer(callback, ...)</c>, <c>Task.Run(body)</c>, <c>Task.Factory.StartNew(body)</c> and
/// <c>.ContinueWith(body)</c>. Inside a root it does not descend into the arguments of an <c>InvokeAsync</c> call.
/// RENDER STATE is read from structure too: a field or property of the component whose name is used inside its
/// generated <c>BuildRenderTree</c> method.</para>
///
/// <para><b>WHAT IT CANNOT SEE, stated plainly.</b> It reads syntax and does not bind symbols. (1) It reads the root's
/// own body, not the methods that body calls: a handler that calls <c>Refresh()</c>, which calls StateHasChanged
/// directly, is not seen. (2) A member the markup reads only through a helper method is not known as render state.
/// (3) A handler in a base class or a service is not a component root. (4) An event the framework raises on the
/// dispatcher is skipped BY NAME (<see cref="DispatcherCensus.DispatcherRaisedEvents"/>); that list is a tripwire on
/// names. (5) The stale-load rule finds a "server switch" by NAME: a subscription to OnServerChanged,
/// OnInstanceChanged or OnConnectionChanged, or a component method named like OnServerChanged /
/// HandleServerChangedAsync (so a handler wired from the markup is found too); and it finds a guard by a field's
/// type or NAME. A switch handled under another name, or through a parameter setter, is not in that set, and the
/// rule checks that a guard is DECLARED, not that every load uses it: that part is a tripwire on names. Named handlers were once said to be covered by
/// ServiceEventSubscriptionCensusTests; that census checks only that a subscription is a named method and is removed
/// in Dispose, never the dispatcher. This census is the one that reads handler bodies.</para>
///
/// <para><b>EXEMPTIONS</b> are keyed by file, member, site kind and statement text (the event name for the
/// stale-load rule), never by an ordinal.</para>
/// </summary>
public sealed class EventSubscriptionDispatcherCensusTests
{
    private readonly ITestOutputHelper _out;

    public EventSubscriptionDispatcherCensusTests(ITestOutputHelper output) => _out = output;

    private const string WhatIsRead =
        "the component classes the dispatcher census reads from the Razor-generated documents (embedded in a Release build only)";

    /// <summary>Off-dispatcher statements that are right as they stand, with the reason. Key = <see cref="DispatcherCensus.Site.Key"/>.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Exempt = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Components that reload on a server switch and need no stale-load guard, with the reason. Key = <see cref="DispatcherCensus.Site.Key"/>.</summary>
    internal static readonly IReadOnlyDictionary<string, string> ExemptLoadRace = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // W2R1 (lane antigravity-waves-1-7-land, brief "A2 wave 2 rulings").
        ["Components/Dashboards/PainNowPanel.razor | PainNowPanel | load-race | OnInstanceChanged"] =
            "W2R1: the handler takes the tick's own path (OnAutoRefresh), which asks the refresh gate first and starts no "
            + "sample while another is in flight, so two samples never overlap; until the next tick samples the new "
            + "instance the subtitle names the mismatch (SelectionNote). Pinned by "
            + "PainNowPanelRenderTests.An_instance_change_asks_the_refresh_gate_first.",
    };

    private IReadOnlyList<ProductTree> ComponentTrees()
        => ProductSyntaxTrees.Load(_out, WhatIsRead)
            .Where(t => t.IsRazor || t.Path.EndsWith(".razor.cs", StringComparison.OrdinalIgnoreCase)).ToList();

    [Fact]
    public void Off_dispatcher_code_changes_render_state_only_through_InvokeAsync()
    {
        var census = DispatcherCensus.Over(ComponentTrees());

        foreach (var group in census.Roots.GroupBy(r => r.Kind).OrderBy(g => g.Key, StringComparer.Ordinal))
            _out.WriteLine($"roots of kind '{group.Key}': {group.Count()}");
        Assert.True(census.Roots.Any(r => r.Kind == DispatcherCensus.EventHandler),
            "liveness: no component subscribes a named handler with +=, so the walk reads nothing");

        var seen = new HashSet<string>(census.Offences.Select(o => o.Key), StringComparer.Ordinal);
        var offences = census.Offences.Where(o => !Exempt.ContainsKey(o.Key))
            .OrderBy(o => o.File, StringComparer.Ordinal).ThenBy(o => o.Line)
            .Select(o => $"{o.File}:{o.Line} ({o.Member}) [{o.Kind}] {o.What}: {o.Statement}")
            .ToList();
        // Round A3-6 (ruling A36C-8): a row not seen is excused ONLY on the community leg and only when THE ONE RULE
        // (CommunityCompiledOut) proves the community build removes its component.
        var stale = Exempt.Keys
            .Where(k => !seen.Contains(k)
                && !(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(k.Substring(0, k.IndexOf(" | ", StringComparison.Ordinal)), _out)))
            .Select(k => "STALE EXEMPTION " + k).ToList();

        Assert.True(offences.Count == 0 && stale.Count == 0,
            "RENDER STATE IS CHANGED OFF THE DISPATCHER (K16). Each statement below runs in an event handler, a timer "
            + "callback, a Task.Run body or a ContinueWith body of a component, and calls StateHasChanged or changes a "
            + "member the markup reads, outside InvokeAsync. Blazor's renderer is not thread safe: the page can render "
            + "a half-written list or throw. WHAT TO DO: move the statement inside `await InvokeAsync(() => { ... })` "
            + "(compute off the dispatcher, assign on it).\n"
            + string.Join("\n", offences.Concat(stale)));
    }

    [Fact]
    public void A_component_that_reloads_on_a_server_switch_guards_against_a_stale_load()
    {
        var census = DispatcherCensus.Over(ComponentTrees());

        foreach (var s in census.ServerSwitchLoads)
            _out.WriteLine($"{(s.Guarded ? "guarded" : "UNGUARDED")}: {s.Site.File}:{s.Site.Line} {s.Site.Member} += {s.Site.Statement} ({s.Site.What})");

        var seen = new HashSet<string>(census.ServerSwitchLoads.Where(s => !s.Guarded).Select(s => s.Site.Key), StringComparer.Ordinal);
        var offences = census.ServerSwitchLoads.Where(s => !s.Guarded && !ExemptLoadRace.ContainsKey(s.Site.Key))
            .OrderBy(s => s.Site.File, StringComparer.Ordinal).ThenBy(s => s.Site.Line)
            .Select(s => $"{s.Site.File}:{s.Site.Line} ({s.Site.Member}) reloads on {s.Site.Statement}: {s.Site.What}")
            .ToList();
        // Round A3-6 (ruling A36C-8): a row not seen is excused ONLY on the community leg and only when THE ONE RULE
        // (CommunityCompiledOut) proves the community build removes its component (PainNowPanel, live-monitoring).
        // It is still stale on full and full+private, and on community when the component is kept, deleted or renamed.
        var stale = ExemptLoadRace.Keys
            .Where(k => !seen.Contains(k))
            .Where(k => !(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(k.Substring(0, k.IndexOf(" | ", StringComparison.Ordinal)), _out)))
            .Select(k => "STALE EXEMPTION " + k).ToList();

        Assert.True(offences.Count == 0 && stale.Count == 0,
            "A SERVER SWITCH CAN SHOW THE OLD SERVER'S ANSWER (K16). Each component below starts an async load when the "
            + "server changes and declares neither a generation counter nor a CancellationTokenSource, so a slow load "
            + "for server A can finish after the load for server B and overwrite it. WHAT TO DO: capture a generation "
            + "(`var myGen = ++_loadGen;`) before the first await and drop the result when it moved on, clearing the "
            + "loading flag on every early return; or cancel the previous load. A component whose handler cannot race "
            + "gets a row in ExemptLoadRace with the reason.\n"
            + string.Join("\n", offences.Concat(stale)));
    }

    // ── The detector proves itself on specimens (no product code) ────────────────────────────────────────

    private static DispatcherCensus.Result Specimen(string members)
        => DispatcherCensus.Over(new[]
        {
            ProductSyntaxTrees.Specimen($$"""
                using System; using System.Threading; using System.Threading.Tasks; using System.Collections.Generic;
                public partial class Page : ComponentBase
                {
                    protected override void BuildRenderTree(RenderTreeBuilder __builder)
                    {
                        __builder.AddContent(0, Messages.Count);
                        __builder.AddContent(1, _loading);
                    }
                    private List<string> Messages = new();
                    private bool _loading;
                    private bool _disposed;
                    {{members}}
                }
                """, "Pages/Page.razor", isRazor: true),
        });

    [Fact]
    public void Detector_flags_each_off_dispatcher_shape()
    {
        var infoMessage = Specimen("void Wire(SqlConnection conn) { conn.InfoMessage += (s, e) => Messages.Add(e.Message); }");
        var hit = Assert.Single(infoMessage.Offences);
        Assert.Equal(DispatcherCensus.EventLambda, hit.Kind);
        Assert.Equal("Page.Wire", hit.Member);
        Assert.Contains("Messages", hit.What, StringComparison.Ordinal);

        Assert.Single(Specimen("void Wire(Svc svc) { svc.Changed += (s, e) => StateHasChanged(); }").Offences);
        Assert.Single(Specimen("void Wire(Svc svc) { svc.Changed += OnChanged; } void OnChanged() { _loading = false; }").Offences);
        Assert.Single(Specimen("void Wire(Svc svc) { svc.Changed += OnChanged; } async void OnChanged() { await Task.Delay(1); StateHasChanged(); }").Offences);
        Assert.Single(Specimen("System.Threading.Timer _t; void Start() { _t = new System.Threading.Timer(_ => { _loading = true; }, null, 0, 500); }").Offences);
        Assert.Single(Specimen("void Go() { _ = Task.Run(() => { Messages.Clear(); }); }").Offences);
        Assert.Single(Specimen("void Go(Task t) { t.ContinueWith(_ => StateHasChanged()); }").Offences);
        Assert.Single(Specimen("System.Timers.Timer _t; void Start() { _t.Elapsed += async (_, _) => { if (_disposed) return; _loading = true; await Task.Delay(1); }; }").Offences);
    }

    [Fact]
    public void Detector_accepts_InvokeAsync_and_state_the_markup_does_not_read()
    {
        Assert.Empty(Specimen("void Wire(SqlConnection conn) { conn.InfoMessage += (s, e) => InvokeAsync(() => { Messages.Add(e.Message); StateHasChanged(); }); }").Offences);
        Assert.Empty(Specimen("void Wire(Svc svc) { svc.Changed += OnChanged; } void OnChanged() => _ = InvokeAsync(StateHasChanged);").Offences);
        Assert.Empty(Specimen("void Wire(Svc svc) { svc.Changed += OnChanged; } async void OnChanged() { await InvokeAsync(async () => { _loading = true; await Task.Delay(1); StateHasChanged(); }); }").Offences);
        // _disposed is not read by the markup: writing it off the dispatcher changes nothing the page renders.
        Assert.Empty(Specimen("void Go() { _ = Task.Run(() => { _disposed = true; }); }").Offences);
        // A compound assignment that is not a subscription is not a root.
        Assert.Empty(Specimen("int _n; void Go(int n) { _n += n; }").Roots);
        // An event the framework raises on the dispatcher.
        Assert.Empty(Specimen("void Wire(NavigationManager nav) { nav.LocationChanged += OnLocationChanged; } void OnLocationChanged(object s, EventArgs e) { _loading = true; StateHasChanged(); }").Offences);
    }

    [Fact]
    public void Detector_reads_the_stale_load_guard()
    {
        const string Subscribe = "void Wire(Ctx ctx) { ctx.OnServerChanged += OnServerChanged; } void OnServerChanged() => _ = InvokeAsync(ReloadAsync); ";

        var unguarded = Specimen(Subscribe + "async Task ReloadAsync() { _loading = true; await Task.Delay(1); _loading = false; }");
        Assert.False(Assert.Single(unguarded.ServerSwitchLoads).Guarded);

        var generation = Specimen(Subscribe + "long _reloadGen; async Task ReloadAsync() { var myGen = ++_reloadGen; await Task.Delay(1); if (myGen == _reloadGen) _loading = false; }");
        Assert.True(Assert.Single(generation.ServerSwitchLoads).Guarded);

        var cancels = Specimen(Subscribe + "CancellationTokenSource? _cts; async Task ReloadAsync() { await Task.Delay(1); }");
        Assert.True(Assert.Single(cancels.ServerSwitchLoads).Guarded);

        // The load is reached through a second method.
        var indirect = Specimen("void Wire(Ctx ctx) { ctx.OnInstanceChanged += OnChanged; } void OnChanged() { Kick(); } void Kick() { _ = LoadAsync(); } async Task LoadAsync() { await Task.Delay(1); }");
        Assert.False(Assert.Single(indirect.ServerSwitchLoads).Guarded);

        // A handler wired from the markup (no += anywhere) is found by its name.
        var markupWired = Specimen("async Task OnScdServerChanged(string? v) { _loading = true; await Task.Delay(1); _loading = false; }");
        var wired = Assert.Single(markupWired.ServerSwitchLoads);
        Assert.False(wired.Guarded);
        Assert.Equal("OnScdServerChanged", wired.Site.Statement);
        Assert.Equal("Page", wired.Site.Member);

        // A handler that only re-renders starts no load.
        Assert.Empty(Specimen("void Wire(Ctx ctx) { ctx.OnServerChanged += OnServerChanged; } void OnServerChanged() => _ = InvokeAsync(StateHasChanged);").ServerSwitchLoads);
    }
}

/// <summary>The detector of <see cref="EventSubscriptionDispatcherCensusTests"/>. Syntax only; its limits are in that class's comment.
/// It reads STRUCTURE: Roslyn syntax trees. Event, handler and generation-field NAMES are matched with regular
/// expressions: that part is a tripwire on names, as that comment says.</summary>
internal static class DispatcherCensus
{
    internal const string EventLambda = "event lambda";
    internal const string EventHandler = "event handler";
    internal const string TimerCallback = "timer callback";
    internal const string TaskRun = "Task.Run body";
    internal const string Continuation = "ContinueWith body";
    internal const string LoadRace = "load-race";

    /// <summary>
    /// Events the FRAMEWORK raises on the component's dispatcher, skipped by name (a tripwire on names):
    /// NavigationManager.LocationChanged is raised by the renderer on the circuit's own synchronization context.
    /// </summary>
    internal static readonly HashSet<string> DispatcherRaisedEvents = new(StringComparer.Ordinal) { "LocationChanged" };

    private static readonly HashSet<string> Mutators = new(StringComparer.Ordinal)
    {
        "Add", "AddRange", "Clear", "Remove", "RemoveAt", "RemoveAll", "RemoveRange", "Insert", "InsertRange", "Sort", "Reverse",
    };

    private static readonly Regex ServerSwitchEvent = new("^(On)?(Server|Instance|Connection)Changed$", RegexOptions.CultureInvariant);

    /// <summary>A component method that handles a server switch, whichever way it is wired (a <c>+=</c> or the markup's
    /// <c>@onchange</c> / <c>SelectedChanged</c>): OnServerChanged, OnScdServerChanged, HandleServerChangedAsync, OnSharedInstanceChanged.</summary>
    private static readonly Regex ServerSwitchHandler = new(@"^(On|Handle)\w*?(Server|Instance|Connection)(Id|Selection)?Changed(Async)?$", RegexOptions.CultureInvariant);

    private static readonly Regex GenerationName = new("(gen|generation|version|seq|sequence|epoch)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal sealed record Site(string File, int Line, string Member, string Kind, string Statement, string What)
    {
        public string Key => File + " | " + Member + " | " + Kind + " | " + Statement;
    }

    internal sealed record Root(string File, int Line, string Member, string Kind);

    internal sealed record ServerSwitchLoad(Site Site, bool Guarded);

    internal sealed record Result(IReadOnlyList<Root> Roots, IReadOnlyList<Site> Offences, IReadOnlyList<ServerSwitchLoad> ServerSwitchLoads);

    private sealed class Component
    {
        public List<(ProductTree Tree, ClassDeclarationSyntax Declaration)> Parts { get; } = new();
        public HashSet<string> Members { get; } = new(StringComparer.Ordinal);
        public HashSet<string> RenderState { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<MethodDeclarationSyntax>> Methods { get; } = new(StringComparer.Ordinal);
        public bool HasStaleLoadGuard { get; set; }
    }

    internal static Result Over(IEnumerable<ProductTree> componentTrees)
    {
        var components = new Dictionary<string, Component>(StringComparer.Ordinal);
        foreach (var tree in componentTrees)
            foreach (var declaration in tree.Root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                var name = declaration.Identifier.ValueText;
                if (!components.TryGetValue(name, out var component)) components[name] = component = new Component();
                component.Parts.Add((tree, declaration));
            }

        foreach (var component in components.Values) Describe(component);

        var roots = new List<Root>();
        var offences = new Dictionary<string, Site>(StringComparer.Ordinal);
        var loads = new List<ServerSwitchLoad>();
        foreach (var pair in components.OrderBy(p => p.Key, StringComparer.Ordinal))
            Walk(pair.Key, pair.Value, roots, offences, loads);

        return new Result(roots, offences.Values.ToList(), loads);
    }

    private static void Describe(Component component)
    {
        foreach (var (_, declaration) in component.Parts)
        {
            foreach (var field in declaration.Members.OfType<FieldDeclarationSyntax>())
            {
                var type = field.Declaration.Type.ToString();
                foreach (var variable in field.Declaration.Variables)
                {
                    var name = variable.Identifier.ValueText;
                    component.Members.Add(name);
                    if (type.Contains("CancellationTokenSource", StringComparison.Ordinal)) component.HasStaleLoadGuard = true;
                    if (type.TrimEnd('?') is "int" or "long" or "uint" or "ulong" && GenerationName.IsMatch(name)) component.HasStaleLoadGuard = true;
                }
            }

            foreach (var property in declaration.Members.OfType<PropertyDeclarationSyntax>())
            {
                component.Members.Add(property.Identifier.ValueText);
                if (property.Type.ToString().Contains("CancellationTokenSource", StringComparison.Ordinal)) component.HasStaleLoadGuard = true;
            }

            foreach (var method in declaration.Members.OfType<MethodDeclarationSyntax>())
            {
                var name = method.Identifier.ValueText;
                if (!component.Methods.TryGetValue(name, out var list)) component.Methods[name] = list = new List<MethodDeclarationSyntax>();
                list.Add(method);
            }
        }

        if (component.Methods.TryGetValue("BuildRenderTree", out var renderers))
            foreach (var renderer in renderers)
                foreach (var id in renderer.DescendantNodes().OfType<IdentifierNameSyntax>())
                    if (component.Members.Contains(id.Identifier.ValueText)) component.RenderState.Add(id.Identifier.ValueText);
    }

    private static SyntaxNode? BodyOf(MethodDeclarationSyntax method) => (SyntaxNode?)method.Body ?? method.ExpressionBody?.Expression;

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax p: expression = p.Expression; continue;
                case CastExpressionSyntax c: expression = c.Expression; continue;
                default: return expression;
            }
        }
    }

    /// <summary>The bodies a callback expression runs: the lambda's own body, or the bodies of the component method it names.</summary>
    private static IEnumerable<SyntaxNode> BodiesOf(ExpressionSyntax callback, Component component)
    {
        callback = Unwrap(callback);
        if (callback is ObjectCreationExpressionSyntax { ArgumentList.Arguments.Count: 1 } wrapped)
            callback = Unwrap(wrapped.ArgumentList!.Arguments[0].Expression);   // new EventHandler(OnChanged)

        if (callback is AnonymousFunctionExpressionSyntax lambda)
        {
            yield return lambda.Body;
            yield break;
        }

        var name = callback switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } m => m.Name.Identifier.ValueText,
            _ => null,
        };
        if (name != null && component.Methods.TryGetValue(name, out var methods))
            foreach (var method in methods)
            {
                var body = BodyOf(method);
                if (body != null) yield return body;
            }
    }

    private static void Walk(string className, Component component, List<Root> roots, Dictionary<string, Site> offences, List<ServerSwitchLoad> loads)
    {
        foreach (var (tree, declaration) in component.Parts)
        {
            // This declaration's own nodes: a nested class is a component of its own in the map.
            foreach (var node in declaration.DescendantNodes(n => n == declaration || n is not ClassDeclarationSyntax))
            {
                string? kind = null;
                ExpressionSyntax? callback = null;
                string eventName = "";

                switch (node)
                {
                    case AssignmentExpressionSyntax add when add.IsKind(SyntaxKind.AddAssignmentExpression):
                    {
                        var right = Unwrap(add.Right);
                        var isLambda = right is AnonymousFunctionExpressionSyntax;
                        if (!isLambda && !BodiesOf(right, component).Any()) break;   // a number or a string, not a subscription
                        eventName = CatchCensus.LastIdentifier(add.Left);
                        kind = isLambda ? EventLambda : EventHandler;
                        callback = right;
                        break;
                    }

                    case ObjectCreationExpressionSyntax creation
                        when CatchCensus.SimpleName(creation.Type) == "Timer" && creation.ArgumentList is { Arguments.Count: > 0 } timerArguments:
                        kind = TimerCallback;
                        callback = timerArguments.Arguments[0].Expression;
                        break;

                    case InvocationExpressionSyntax invocation when invocation.ArgumentList.Arguments.Count > 0:
                    {
                        var name = CatchCensus.InvokedName(invocation);
                        var receiver = CatchCensus.ReceiverName(invocation);
                        if (name == "Run" && receiver == "Task" || name == "StartNew" && receiver == "Factory") kind = TaskRun;
                        else if (name == "ContinueWith") kind = Continuation;
                        if (kind != null) callback = invocation.ArgumentList.Arguments[0].Expression;
                        break;
                    }
                }

                if (kind == null || callback == null) continue;

                var bodies = BodiesOf(callback, component).ToList();
                if (bodies.Count == 0) continue;   // a callback this component does not declare
                roots.Add(new Root(tree.Path, tree.LineOf(node), CatchCensus.MemberOf(node), kind));

                // A subscription whose handler is a server-switch method by name is reported once, at that method (below).
                var handlerName = CatchCensus.LastIdentifier(Unwrap(callback));
                var reportedAtMethod = kind == EventHandler && ServerSwitchHandler.IsMatch(handlerName);
                if (kind is EventLambda or EventHandler && !reportedAtMethod && ServerSwitchEvent.IsMatch(eventName) && StartsAsyncLoad(bodies, component))
                    loads.Add(new ServerSwitchLoad(
                        new Site(tree.Path, tree.LineOf(node), className, LoadRace, eventName,
                            component.HasStaleLoadGuard ? "declares a generation counter or a CancellationTokenSource" : "no generation counter and no CancellationTokenSource is declared"),
                        component.HasStaleLoadGuard));

                if (kind is EventLambda or EventHandler && DispatcherRaisedEvents.Contains(eventName)) continue;

                foreach (var body in bodies)
                    foreach (var offence in OffDispatcher(body, kind, component))
                        offences.TryAdd(offence.File + " @" + offence.Line + " " + offence.Statement + " " + offence.What, offence);   // one row per statement, whichever root reached it first
            }

            // Server-switch handlers by method name: wired with += or from the markup, the stale-load rule is the same.
            foreach (var method in declaration.Members.OfType<MethodDeclarationSyntax>().Where(m => ServerSwitchHandler.IsMatch(m.Identifier.ValueText)))
            {
                var body = BodyOf(method);
                if (body == null) continue;
                var startsLoad = method.Modifiers.Any(m => m.IsKind(SyntaxKind.AsyncKeyword)) && body.DescendantNodesAndSelf().OfType<AwaitExpressionSyntax>().Any()
                    || StartsAsyncLoad(new[] { body }, component);
                if (!startsLoad) continue;
                loads.Add(new ServerSwitchLoad(
                    new Site(tree.Path, tree.LineOf(method.Identifier), className, LoadRace, method.Identifier.ValueText,
                        component.HasStaleLoadGuard ? "declares a generation counter or a CancellationTokenSource" : "no generation counter and no CancellationTokenSource is declared"),
                    component.HasStaleLoadGuard));
            }
        }
    }

    /// <summary>Does a handler reach, through the component's own methods, one that awaits or returns a task?</summary>
    private static bool StartsAsyncLoad(IEnumerable<SyntaxNode> bodies, Component component)
    {
        var queue = new Queue<SyntaxNode>(bodies);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            var body = queue.Dequeue();
            if (body.DescendantNodesAndSelf().OfType<AwaitExpressionSyntax>().Any()) return true;
            foreach (var id in body.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            {
                var name = id.Identifier.ValueText;
                if (!component.Methods.TryGetValue(name, out var methods) || !visited.Add(name)) continue;
                foreach (var method in methods)
                {
                    var returns = method.ReturnType.ToString();
                    if (method.Modifiers.Any(m => m.IsKind(SyntaxKind.AsyncKeyword))
                        || returns.StartsWith("Task", StringComparison.Ordinal) || returns.StartsWith("ValueTask", StringComparison.Ordinal))
                        return true;
                    var next = BodyOf(method);
                    if (next != null) queue.Enqueue(next);
                }
            }
        }

        return false;
    }

    private static bool IsRenderState(ExpressionSyntax target, Component component, out string name)
    {
        target = Unwrap(target);
        while (target is ElementAccessExpressionSyntax element) target = Unwrap(element.Expression);
        name = target switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } m => m.Name.Identifier.ValueText,
            _ => "",
        };
        return name.Length > 0 && component.RenderState.Contains(name);
    }

    private static IEnumerable<Site> OffDispatcher(SyntaxNode body, string kind, Component component)
    {
        var tree = component.Parts.First(p => p.Tree.Tree == body.SyntaxTree).Tree;

        // Do not descend into the arguments of InvokeAsync(...): that code runs on the dispatcher.
        bool Descend(SyntaxNode n) => !(n is InvocationExpressionSyntax call && CatchCensus.InvokedName(call) == "InvokeAsync");

        foreach (var node in body.DescendantNodesAndSelf(Descend))
        {
            string? what = null;
            switch (node)
            {
                case InvocationExpressionSyntax call when CatchCensus.InvokedName(call) == "StateHasChanged"
                    && (call.Expression is IdentifierNameSyntax || call.Expression is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }):
                    what = "calls StateHasChanged outside InvokeAsync";
                    break;

                case InvocationExpressionSyntax call when call.Expression is MemberAccessExpressionSyntax access
                    && Mutators.Contains(access.Name.Identifier.ValueText) && IsRenderState(access.Expression, component, out var mutated):
                    what = "changes render state " + mutated + " (" + access.Name.Identifier.ValueText + ") outside InvokeAsync";
                    break;

                case AssignmentExpressionSyntax assignment when IsRenderState(assignment.Left, component, out var written):
                    what = "writes render state " + written + " outside InvokeAsync";
                    break;

                case PostfixUnaryExpressionSyntax postfix
                    when (postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression))
                        && IsRenderState(postfix.Operand, component, out var bumped):
                    what = "writes render state " + bumped + " outside InvokeAsync";
                    break;

                case PrefixUnaryExpressionSyntax prefix
                    when (prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression))
                        && IsRenderState(prefix.Operand, component, out var stepped):
                    what = "writes render state " + stepped + " outside InvokeAsync";
                    break;
            }

            if (what == null) continue;

            var statement = node.AncestorsAndSelf().OfType<StatementSyntax>().FirstOrDefault() ?? node;
            yield return new Site(tree.Path, tree.LineOf(node), CatchCensus.MemberOf(node), kind, CatchCensus.Normalize(statement.ToString()), what);
        }
    }
}
