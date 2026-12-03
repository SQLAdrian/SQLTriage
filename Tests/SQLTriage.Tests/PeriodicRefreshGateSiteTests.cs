/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace SQLTriage.Tests
{
    // BM:PeriodicRefreshGateSiteTests - every periodic trigger that can start a load consults the shared gate
    /// <summary>
    /// The SET half of lane <c>refresh-has-no-inflight-guard</c> (2026-09-22). The set is every
    /// PERIODIC TRIGGER in a component that can start a data load: component-owned timers and delay
    /// loops AND subscriptions to the process-wide <c>AutoRefreshService.OnRefresh</c>. The shared
    /// guard is <c>SQLTriage.Data.PeriodicRefreshGate</c>; its behaviour is exercised in
    /// <see cref="PeriodicRefreshGateTests"/>. This class pins that each IN site actually asks it.
    ///
    /// <para>⚠ <b>THIS IS A CHARACTER TRIPWIRE, NOT A STRUCTURAL CENSUS.</b> It reads the source as
    /// text, finds a method by its signature and brace-matches its body. It does not enumerate the
    /// set from the code: the set was derived by hand in the lane's builder report (IN:
    /// DynamicDashboard's OnRefresh subscription, HealthBadge's 30 s timer, and Sessions' delay loop
    /// with its own <c>_loadLock.Wait(0)</c> guard; OUT: timers that only re-render or read in-memory
    /// state). A NEW periodic loader is invisible to this test. A reformatting that renames or wraps
    /// a signature turns it red, which is the safe direction. The test project has no Roslyn, which is
    /// why it is a tripwire (generation rule 2, ruled 2026-09-11).</para>
    ///
    /// <para><see cref="The_checker_goes_red_on_the_pre_fix_shape"/> is the specimen control: the
    /// checker is run over the OLD <c>OnAutoRefresh</c> and must report it, or it has stopped being
    /// able to see anything.</para>
    /// </summary>
    public class PeriodicRefreshGateSiteTests
    {
        private static string Source(params string[] relative) =>
            File.ReadAllText(Path.Combine(new[] { RawPassedScan.RepoRoot().FullName }.Concat(relative).ToArray()));

        private static string Dashboard() => Source("Components", "Shared", "DynamicDashboard.razor");
        private static string HealthBadge() => Source("Components", "Shared", "HealthBadge.razor");
        private static string Sessions() => Source("Pages", "Sessions.razor");

        /// <summary>
        /// The body of the first method whose declaration contains <paramref name="signature"/>, found
        /// by brace matching from the first <c>{</c> after it. Null when the signature is absent.
        /// </summary>
        internal static string? MethodBody(string code, string signature)
        {
            var at = code.IndexOf(signature, StringComparison.Ordinal);
            if (at < 0) return null;
            var open = code.IndexOf('{', at);
            if (open < 0) return null;
            var depth = 0;
            for (var i = open; i < code.Length; i++)
            {
                if (code[i] == '{') depth++;
                else if (code[i] == '}' && --depth == 0) return code.Substring(open, i - open + 1);
            }
            return null;
        }

        /// <summary>Every token in <paramref name="required"/> that the method body lacks (or the signature itself, if absent).</summary>
        internal static List<string> Missing(string code, string signature, params string[] required)
        {
            var body = MethodBody(code, signature);
            if (body is null) return new List<string> { "signature not found: " + signature };
            return required.Where(t => !body.Contains(t, StringComparison.Ordinal)).ToList();
        }

        [Fact]
        public void The_dashboards_timer_entry_asks_the_gate_and_takes_a_linked_token()
        {
            Missing(Dashboard(), "void OnAutoRefresh()", "RefreshGate.DecideTick()", "RefreshGate.CreateTimerLoadSource(", "LoadData(")
                .Should().BeEmpty("OnAutoRefresh is the timer's only entry: it must skip while a load is in flight, and its load must be cancellable by a user reload");
        }

        [Fact]
        public void The_dashboards_load_marks_itself_in_flight_and_does_not_skip()
        {
            var body = MethodBody(Dashboard(), "Task LoadData(CancellationToken");
            body.Should().NotBeNull();
            body!.Should().Contain("RefreshGate.EnterLoad()", "LoadData owns the in-flight state the timer reads");
            body.Should().NotContain("DecideTick", "a skip in LoadData would skip user reloads too");
        }

        [Fact]
        public void Every_user_reload_cancels_and_restarts_and_the_config_change_goes_through_it()
        {
            Missing(Dashboard(), "Task StartLoad()", "RefreshGate.BeginUserLoad()").Should().BeEmpty();

            var config = MethodBody(Dashboard(), "void OnConfigChanged()");
            config.Should().NotBeNull();
            config!.Should().Contain("StartLoad", "a config change is a cancel-and-restart, never a third concurrent entry");
            config.Should().NotContain("LoadData(", "calling LoadData directly bypasses the cancellation");
            config.Should().Contain("catch (Exception", "an async void handler must observe its own exceptions");
        }

        [Fact]
        public void The_health_badges_timer_asks_the_gate()
        {
            Missing(HealthBadge(), "protected override async Task OnInitializedAsync()", "_refreshGate.DecideTick()", "_refreshGate.EnterLoad()")
                .Should().BeEmpty("HealthBadge renders on every page and runs its own 30 s async refresh");
        }

        [Fact]
        public void The_sessions_page_keeps_its_own_in_flight_guard()
        {
            // Already guarded before this lane (brief C-M1); pinned so losing it is loud.
            Missing(Sessions(), "private async Task LoadSessions(bool forceRender)", "_loadLock.Wait(0)").Should().BeEmpty();
        }

        /// <summary>
        /// Invariant half B: every IN site's gate reads the circuit's connection state, so no
        /// periodic load runs for a circuit no browser is attached to. A gate built without it reads
        /// CONNECTED forever - the silent failure this pins against.
        /// </summary>
        [Theory]
        [InlineData("Components/Shared/DynamicDashboard.razor")]
        [InlineData("Components/Shared/HealthBadge.razor")]
        [InlineData("Pages/Sessions.razor")]
        [InlineData("Components/Dashboards/PainNowPanel.razor")]
        public void Every_in_site_builds_its_gate_over_the_circuit_connection_state(string relative)
        {
            var code = Source(relative.Split('/'));
            code.Should().Contain("CircuitConnectionState CircuitState", $"{relative} must inject the circuit's connection state");
            code.Should().Contain("PeriodicRefreshGate(CircuitState)", $"{relative}'s gate must read it");
        }

        [Fact]
        public void The_what_hurts_now_panel_asks_the_gate_on_every_tick()
        {
            // IN site added 2026-09-27 (lane live-pain-now): PainNowPanel subscribes to AutoRefreshService.OnRefresh
            // and samples the server, so it must skip while a sample is in flight or the circuit is gone.
            Missing(Source("Components", "Dashboards", "PainNowPanel.razor"), "private async void OnAutoRefresh()",
                    "RefreshGate.DecideTick()", "RefreshGate.EnterLoad()", "InvokeAsync(", "catch (Exception")
                .Should().BeEmpty("the panel's tick is its only periodic entry, and an async void handler must observe its own exceptions");
        }

        [Fact]
        public void The_sessions_delay_loop_asks_the_gate_before_each_load()
        {
            Missing(Sessions(), "private async Task RunRefreshLoopAsync(", "RefreshGate.DecideTick()", "LoadSessions(false)")
                .Should().BeEmpty("the Sessions loop keeps ticking in a retained, disconnected circuit unless it asks");
        }

        /// <summary>
        /// True when the timer path in <paramref name="signature"/>'s body renders after its LAST load: the
        /// <paramref name="render"/> token must follow the last <paramref name="load"/> token and come before the next
        /// <c>catch (</c> (a render only on the failure path does not count). A CHARACTER tripwire like the rest of
        /// this class, not a structural census.
        /// </summary>
        internal static bool RendersAfterLoad(string code, string signature, string load, string render)
        {
            var body = MethodBody(code, signature);
            if (body is null) return false;
            var at = body.LastIndexOf(load, StringComparison.Ordinal);
            if (at < 0) return false;
            var next = body.IndexOf("catch (", at, StringComparison.Ordinal);
            var window = next < 0 ? body.Substring(at) : body.Substring(at, next - at);
            return window.Contains(render, StringComparison.Ordinal);
        }

        /// <summary>
        /// INV-F4 (lane live-pain-now fix round 1, 2026-09-28): every IN site's timer load is followed by a render. A
        /// load that runs outside a Blazor event handler renders nothing by itself: /sessions showed "Last: 10:13:09"
        /// until 10:26 with auto refresh on (PROVED in the orchestrator's demo; the same code at 40c2026). The four IN
        /// sites are the ones this class already names: DynamicDashboard (its LoadDataCore renders itself), HealthBadge's
        /// timer, the Sessions delay loop, and PainNowPanel's tick. At fix round 1 only Sessions lacked the render.
        /// </summary>
        [Theory]
        [InlineData("Components/Shared/HealthBadge.razor", "protected override async Task OnInitializedAsync()", "RefreshAsync()", "StateHasChanged()")]
        [InlineData("Pages/Sessions.razor", "private async Task RunRefreshLoopAsync(", "LoadSessions(false)", "InvokeAsync(StateHasChanged)")]
        [InlineData("Components/Dashboards/PainNowPanel.razor", "private async void OnAutoRefresh()", "LoadAsync(", "StateHasChanged()")]
        public void Every_timer_load_is_followed_by_a_render(string relative, string signature, string load, string render)
        {
            RendersAfterLoad(Source(relative.Split('/')), signature, load, render)
                .Should().BeTrue($"{relative}: the timer path must render after a successful load ({load} then {render} before any catch)");
        }

        [Fact]
        public void The_dashboards_timer_load_renders_itself()
        {
            Missing(Dashboard(), "void OnAutoRefresh()", "LoadData(").Should().BeEmpty();
            Missing(Dashboard(), "Task LoadDataCore(CancellationToken", "SafeStateHasChanged()").Should().BeEmpty(
                "DynamicDashboard's timer calls LoadData, and LoadDataCore renders as panels arrive and once at the end");
        }

        [Fact]
        public void The_render_checker_goes_red_on_the_pre_fix_sessions_loop()
        {
            const string preFix = @"
    private async Task RunRefreshLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (AutoRefresh && RefreshGate.DecideTick() == RefreshTickDecision.Load)
            {
                try
                {
                    await LoadSessions(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    ErrorMessage = $""Refresh error: {ex.Message}"";
                    await InvokeAsync(StateHasChanged);
                }
            }
        }
    }";
            RendersAfterLoad(preFix, "private async Task RunRefreshLoopAsync(", "LoadSessions(false)", "InvokeAsync(StateHasChanged)")
                .Should().BeFalse("a render only on the failure path is not a render after the load");
        }

        [Fact]
        public void The_checker_goes_red_on_the_pre_fix_shape()
        {
            const string preFix = @"
    private async void OnAutoRefresh()
    {
        if (!AutoRefresh) { return; }
        try
        {
            using var cts = new System.Threading.CancellationTokenSource();
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            await InvokeAsync(async () => await LoadData(cts.Token));
        }
        catch (Exception ex) { }
    }";
            Missing(preFix, "void OnAutoRefresh()", "RefreshGate.DecideTick()", "RefreshGate.CreateTimerLoadSource(", "LoadData(")
                .Should().BeEquivalentTo(new[] { "RefreshGate.DecideTick()", "RefreshGate.CreateTimerLoadSource(" });
            Missing(preFix, "void NoSuchMethod()", "x").Should().ContainSingle().Which.Should().StartWith("signature not found");
        }
    }
}
