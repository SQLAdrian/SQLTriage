/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Pages;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// T7 (lane code-hotspots-treemap-overflows-the-stack-on-many-tiles, 2026-11-19; rows 8, 9, 13-15). The REAL Code
/// Hotspots page, mounted in a renderer that runs its lifecycle (OnAfterRenderAsync included), with a scripted
/// <see cref="IJSRuntime"/>. Invariant: a failure of the call that DRAWS the map (any exception from the script call or
/// from building its nodes) shows "Could not draw the map. ..." and never "Live query failed", and the script's text and
/// stack reach the log only; a failure of the QUERY still shows "Live query failed: ...".
///
/// <para>This repo has no bUnit (the critic's F17 assumed it), so the page runs in the house shape of a component test:
/// a <see cref="Renderer"/> subclass that writes no HTML (as AlertsPagerAndRoutedQueryRenderTests' ClickRenderer and
/// IndexDdlExecuteLiveTests' RootRenderer), with every child component replaced by an inert stub (the shallow render
/// bUnit's ComponentFactories.AddStub gives), so the page needs only its own injected services. The banner is read from
/// the page's rendered text frames.</para>
/// </summary>
public sealed class CodeHotspotsDrawFailureRenderTests : IDisposable
{
    private const string DrawBanner = "Could not draw the map.";
    private const string QueryBanner = "Live query failed:";
    private const string ScriptText = "x\n    at worstRatio (codeHotspots.js:1:1)";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "chdf-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _dispose = new();

    public CodeHotspotsDrawFailureRenderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        for (var i = _dispose.Count - 1; i >= 0; i--) { try { _dispose[i].Dispose(); } catch { /* best effort */ } }
        try { Directory.Delete(_dir, true); } catch { /* best effort: the cache file may still be held */ }
    }

    // (a) row 8: the script throws a JSException -> the drawing banner, no script text, stack in the log.
    [Fact]
    public async Task A_script_failure_on_the_mock_draw_shows_the_drawing_banner_and_logs_the_script_text()
    {
        var rig = await MountAsync();
        rig.Js.RenderFault = () => new JSException(ScriptText);

        await rig.InvokeAsync("ToggleMockAsync");

        var text = rig.PageText();
        Assert.True(text.Contains(DrawBanner, StringComparison.Ordinal), "the drawing banner is missing; page text: " + text);
        Assert.False(text.Contains(QueryBanner, StringComparison.Ordinal), "a drawing failure was labelled a query failure: " + text);
        Assert.False(text.Contains("worstRatio", StringComparison.Ordinal), "the script's stack reached the page: " + text);
        var banner = rig.ErrorMessage();
        Assert.StartsWith(DrawBanner, banner, StringComparison.Ordinal);
        Assert.False(banner.Contains(" at ", StringComparison.Ordinal) || banner.Contains('\n'),
            "a stack frame reached the banner: " + banner);
        Assert.Contains(rig.Log.All(), l => l.Contains("worstRatio", StringComparison.Ordinal));
        Assert.Empty(rig.Renderer.Errors);
    }

    // (b) row 9: the QUERY throws (a SQL Server login with no user name fails before any connection is opened)
    // -> "Live query failed: ..." exactly as before, and nothing was drawn.
    [Fact]
    public async Task A_query_failure_still_shows_live_query_failed()
    {
        var rig = await MountAsync();
        var drawsBefore = rig.Js.RenderCalls;

        await rig.InvokeAsync("OnHotServerChanged", (object?)(ConnId + "|" + ServerName));

        Assert.StartsWith(QueryBanner, rig.ErrorMessage(), StringComparison.Ordinal);
        Assert.Contains("Username is required", rig.ErrorMessage(), StringComparison.Ordinal);
        Assert.Contains(QueryBanner, rig.PageText(), StringComparison.Ordinal);
        Assert.Equal(drawsBefore, rig.Js.RenderCalls);
        Assert.Empty(rig.Renderer.Errors);
    }

    // (c) row 13: the draw call throws something that is not a JSException (an interop timeout) -> the drawing banner.
    [Fact]
    public async Task A_non_script_exception_from_the_draw_call_shows_the_drawing_banner()
    {
        var rig = await MountAsync();
        rig.Js.RenderFault = () => new TaskCanceledException("interop timed out");

        await rig.InvokeAsync("ToggleMockAsync");

        Assert.StartsWith(DrawBanner, rig.ErrorMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain(QueryBanner, rig.PageText(), StringComparison.Ordinal);
        Assert.Empty(rig.Renderer.Errors);
    }

    // (d) row 14: a failed draw, then a good draw (a metric switch) clears the drawing banner.
    [Fact]
    public async Task A_good_draw_after_a_failed_one_clears_the_drawing_banner()
    {
        var rig = await MountAsync();
        rig.Js.RenderFault = () => new JSException(ScriptText);
        await rig.InvokeAsync("ToggleMockAsync");
        Assert.StartsWith(DrawBanner, rig.ErrorMessage(), StringComparison.Ordinal);

        rig.Js.RenderFault = null;
        var drawsBefore = rig.Js.RenderCalls;
        await rig.InvokeAsync("SetMetric", (object?)"reads");

        Assert.Equal(drawsBefore + 1, rig.Js.RenderCalls);
        Assert.Equal("", rig.ErrorMessage());
        Assert.DoesNotContain(DrawBanner, rig.PageText(), StringComparison.Ordinal);
        Assert.Empty(rig.Renderer.Errors);
    }

    // Row 15: the first draw, on the no-server path (OnAfterRenderAsync -> ReloadCurrentLevelAsync), fails -> the
    // drawing banner, not an unhandled render error.
    [Fact]
    public async Task A_failed_first_draw_with_no_server_selected_shows_the_drawing_banner()
    {
        var rig = await MountAsync(js => js.RenderFault = () => new JSException(ScriptText));

        Assert.True(rig.Js.RenderCalls >= 1, "the first render did not draw");
        Assert.StartsWith(DrawBanner, rig.ErrorMessage(), StringComparison.Ordinal);
        Assert.Contains(DrawBanner, rig.PageText(), StringComparison.Ordinal);
        Assert.Empty(rig.Renderer.Errors);
    }

    // A closed circuit is not an error: no banner.
    [Fact]
    public async Task A_disconnected_circuit_shows_no_banner()
    {
        var rig = await MountAsync();
        rig.Js.RenderFault = () => new JSDisconnectedException("circuit gone");

        await rig.InvokeAsync("ToggleMockAsync");

        Assert.Equal("", rig.ErrorMessage());
        Assert.Empty(rig.Renderer.Errors);
    }

    // G1 (lane bundle-code-hotspots-and-plan-viewer, INV-H2; brief 3.3 row "Delta selected, ReadHasDelta fails"): in
    // Delta mode a cache store that cannot be read shows HistoryRead.CouldNotReadText in the banner. It never falls back
    // to the live Cumulative query (which on this rig fails with "Live query failed"), and no figures are drawn: the
    // left rail shows "No data yet.". The store is corrupted only in the pages its two snapshots took, as
    // CodeHotspotsCacheCouldNotReadTests (b) does, so the read fails and the store is not re-initialised.
    [Fact]
    public async Task A_failed_cache_read_in_Delta_mode_shows_could_not_read_and_no_cumulative_figures()
    {
        var storeDir = Path.Combine(_dir, "corrupt");
        Directory.CreateDirectory(storeDir);
        var path = Path.Combine(storeDir, "code-hotspots-cache.db");
        var cache = new CodeHotspotsCacheService(NullLogger<CodeHotspotsCacheService>.Instance, path);
        _dispose.Add(cache);
        var t0 = new DateTimeOffset(2026, 11, 20, 1, 0, 0, TimeSpan.Zero);
        var first = CodeHotspotsCacheCouldNotReadTests.PageCount(path) + 1;
        cache.InsertTestSnapshot(ServerName, t0.ToUnixTimeMilliseconds(), CodeHotspotsCacheCouldNotReadTests.Rows(600));
        cache.InsertTestSnapshot(ServerName, t0.AddHours(12).ToUnixTimeMilliseconds(), CodeHotspotsCacheCouldNotReadTests.Rows(600));
        var last = CodeHotspotsCacheCouldNotReadTests.PageCount(path);
        Assert.True(last >= first + 3, $"control: the snapshots took only {last - first + 1} pages");
        HistoryReadCouldNotReadTests.CorruptPages(path, first, last);

        var rig = await MountAsync(cache: cache);
        await rig.InvokeAsync("ToggleViewModeAsync");   // Delta, with no server selected yet
        await rig.InvokeAsync("OnHotServerChanged", (object?)(ConnId + "|" + ServerName));

        var text = rig.PageText();
        Assert.Equal(HistoryRead.CouldNotReadText, rig.ErrorMessage());
        Assert.False(text.Contains(QueryBanner, StringComparison.Ordinal),
            "a failed cache read fell back to the live Cumulative query: " + text);
        Assert.True(text.Contains("No data yet.", StringComparison.Ordinal),
            "figures were drawn after a failed cache read (the left rail is not empty): " + text);
        Assert.Empty(rig.Renderer.Errors);
    }

    // ── the rig ──────────────────────────────────────────────────────────────────────────────

    private const string ConnId = "hot-t7";
    private const string ServerName = "t7-unreachable-by-design";

    private sealed record Rig(PageRenderer Renderer, CodeHotspots Page, int PageId, ScriptedJs Js, U3CapturingLogger<CodeHotspots> Log)
    {
        public Task InvokeAsync(string method, params object?[] args)
        {
            var m = typeof(CodeHotspots).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                ?? throw new InvalidOperationException("CodeHotspots has no method " + method);
            return Renderer.Dispatcher.InvokeAsync(() => (Task)m.Invoke(Page, args)!);
        }

        public string ErrorMessage() =>
            (string)typeof(CodeHotspots).GetField("_errorMessage", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Page)!;

        public string PageText() => Renderer.TextOf(PageId);
    }

    private async Task<Rig> MountAsync(Action<ScriptedJs>? arrange = null, CodeHotspotsCacheService? cache = null)
    {
        var js = new ScriptedJs();
        arrange?.Invoke(js);
        var log = new U3CapturingLogger<CodeHotspots>();

        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null,
            Path.Combine(_dir, "no-such-connections.json"));
        // A SQL Server login with no user name: GetConnectionString refuses it before any connection is opened, so the
        // query fails on this box with no server and no network.
        var conn = new ServerConnection
        {
            Id = ConnId, ServerNames = ServerName, UseWindowsAuthentication = false,
            AuthenticationType = AuthenticationTypes.SqlServer, Username = "", IsEnabled = true,
        };
        typeof(ServerConnectionManager).GetField("_connections", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, new List<ServerConnection> { conn });

        if (cache is null)
        {
            cache = new CodeHotspotsCacheService(NullLogger<CodeHotspotsCacheService>.Instance, Path.Combine(_dir, "hot-" + Guid.NewGuid().ToString("N") + ".db"));
            _dispose.Add(cache);
        }
        var user = new AppUserState(HostEnvironmentInfo.Desktop,
            new RbacService(NullLogger<RbacService>.Instance, Path.Combine(_dir, "rbac-config.json"), Path.Combine(_dir, "rbac-users.json")),
            new ServiceCollection().BuildServiceProvider(), NullLogger<AppUserState>.Instance);

        var services = new ServiceCollection();
        services.AddSingleton<IJSRuntime>(js);
        services.AddSingleton(manager);
        services.AddSingleton(new CodeHotspotsService());
        services.AddSingleton(cache);
        services.AddSingleton(user);
        services.AddSingleton<ILogger<CodeHotspots>>(log);
        var provider = services.BuildServiceProvider();
        _dispose.Add(provider);

        var renderer = new PageRenderer(provider);
        _dispose.Add(renderer);
        var (page, id) = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var p = (CodeHotspots)renderer.Instantiate(typeof(CodeHotspots));
            var pid = renderer.Attach(p);
            await renderer.RenderRoot(pid);
            return (p, pid);
        });
        await renderer.Dispatcher.InvokeAsync(() => { });   // let OnAfterRenderAsync's first draw finish
        Assert.Contains("codeHotspots.init", js.Calls);
        return new Rig(renderer, page, id, js, log);
    }

    /// <summary>An <see cref="IJSRuntime"/> whose <c>codeHotspots.render</c> fails on demand; every other call succeeds.
    /// A fault is returned as a faulted task, as a real runtime returns it.</summary>
    private sealed class ScriptedJs : IJSRuntime
    {
        public List<string> Calls { get; } = new();
        public Func<Exception>? RenderFault { get; set; }
        public int RenderCalls { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Calls.Add(identifier);
            if (identifier == "codeHotspots.render")
            {
                RenderCalls++;
                if (RenderFault is { } fault) return ValueTask.FromException<TValue>(fault());
            }
            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<TValue>(identifier, args);
    }

    /// <summary>Replaces every child component (ServerSelector, LoadingSpinner, PageTitle): accepts any parameters,
    /// renders nothing.</summary>
    private sealed class InertStub : IComponent
    {
        public void Attach(RenderHandle renderHandle) { }
        public Task SetParametersAsync(ParameterView parameters) => Task.CompletedTask;
    }

    private sealed class ShallowActivator : IComponentActivator
    {
        public IComponent CreateInstance(Type componentType) =>
            componentType == typeof(CodeHotspots) ? new CodeHotspots() : new InertStub();
    }

    /// <summary>The smallest renderer that runs a page's lifecycle and keeps its frames. It writes no HTML.</summary>
    private sealed class PageRenderer : Renderer
    {
        public PageRenderer(IServiceProvider sp) : base(sp, NullLoggerFactory.Instance, new ShallowActivator()) { }
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        public List<Exception> Errors { get; } = new();
        protected override void HandleException(Exception exception) => Errors.Add(exception);
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public IComponent Instantiate(Type type) => InstantiateComponent(type);
        public int Attach(IComponent component) => AssignRootComponentId(component);
        public Task RenderRoot(int id) => RenderRootComponentAsync(id);

        /// <summary>Every text and markup frame the component rendered, in order, one per line.</summary>
        public string TextOf(int componentId)
        {
            var frames = GetCurrentRenderTreeFrames(componentId);
            var sb = new StringBuilder();
            for (var i = 0; i < frames.Count; i++)
            {
                var f = frames.Array[i];
                if (f.FrameType == RenderTreeFrameType.Text) sb.AppendLine(f.TextContent);
                else if (f.FrameType == RenderTreeFrameType.Markup) sb.AppendLine(f.MarkupContent);
            }
            return sb.ToString();
        }
    }
}
