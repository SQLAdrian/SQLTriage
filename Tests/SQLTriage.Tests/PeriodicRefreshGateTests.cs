/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    // BM:PeriodicRefreshGateTests - a timer tick never starts a second load; a user reload always wins
    /// <summary>
    /// <see cref="PeriodicRefreshGate"/> driven the way <c>DynamicDashboard</c> drives it: the load
    /// method marks itself in flight with <c>EnterLoad</c>, the timer's entry (<c>OnAutoRefresh</c>)
    /// asks <c>DecideTick</c>, and a user reload goes through <c>BeginUserLoad</c>.
    ///
    /// <para><b>Why the class and not the component is tested.</b> This repo has no bUnit and no
    /// interactive renderer in the suite (the static <c>HtmlRenderer</c> never runs a refresh), so the
    /// decision was extracted into a plain class, the house shape of <c>DashboardInitGate</c>. The
    /// wiring (the component really asks the gate) is proved live on a throwaway <c>--server</c>, and
    /// pinned as a character tripwire in <see cref="PeriodicRefreshGateSiteTests"/>.</para>
    ///
    /// <para><b>The defect, measured 2026-09-11:</b> 8 <c>LoadData START</c> / 4 <c>LoadData COMPLETE</c>
    /// in about three minutes on a throwaway, two completions 2.26 s apart from concurrent loads,
    /// because the 15 s shared timer never asked whether the previous load had finished.</para>
    /// </summary>
    public class PeriodicRefreshGateTests
    {
        [Fact]
        public void A_tick_with_nothing_in_flight_loads()
        {
            using var gate = new PeriodicRefreshGate();
            gate.DecideTick().Should().Be(RefreshTickDecision.Load);
        }

        [Fact]
        public void A_tick_during_an_in_flight_load_starts_no_second_load()
        {
            using var gate = new PeriodicRefreshGate();
            using (gate.EnterLoad())
            {
                gate.LoadsInFlight.Should().Be(1);
                gate.DecideTick().Should().Be(RefreshTickDecision.SkipLoadInFlight,
                    "the running load delivers fresh data anyway; a second one doubles the work on the slow host that caused the overlap");
            }
        }

        [Fact]
        public void A_tick_after_the_load_completes_does_load()
        {
            using var gate = new PeriodicRefreshGate();
            using (gate.EnterLoad()) { }
            gate.LoadsInFlight.Should().Be(0);
            gate.DecideTick().Should().Be(RefreshTickDecision.Load, "skipping must end when the load ends, or refresh stops for good");
        }

        [Fact]
        public async Task A_load_that_throws_or_returns_early_still_clears_the_in_flight_mark()
        {
            using var gate = new PeriodicRefreshGate();

            async Task LoadThatThrows()
            {
                using var _ = gate.EnterLoad();
                await Task.Yield();
                throw new InvalidOperationException("panel load failed");
            }

            async Task LoadThatReturnsEarly()
            {
                using var _ = gate.EnterLoad();
                await Task.Yield();
                if (gate.LoadsInFlight > 0) return;
            }

            await FluentActions.Awaiting(LoadThatThrows).Should().ThrowAsync<InvalidOperationException>();
            await LoadThatReturnsEarly();

            gate.LoadsInFlight.Should().Be(0);
            gate.DecideTick().Should().Be(RefreshTickDecision.Load);
        }

        [Fact]
        public void Disposing_a_load_scope_twice_does_not_under_count()
        {
            using var gate = new PeriodicRefreshGate();
            var first = gate.EnterLoad();
            using var second = gate.EnterLoad();
            first.Dispose();
            first.Dispose();
            gate.LoadsInFlight.Should().Be(1, "the second load is still running");
            gate.DecideTick().Should().Be(RefreshTickDecision.SkipLoadInFlight);
        }

        /// <summary>
        /// C-H2 of the lane brief. Before this lane <c>OnAutoRefresh</c> ran its load on its own 30 s
        /// <c>CancellationTokenSource</c>, which a user reload (<c>StartLoad</c>, which cancelled only
        /// <c>_loadCts</c>) never touched - so a user reload during a timer load ran CONCURRENTLY with
        /// it. The assertion is that the timer load is CANCELLED, not merely that a second load began:
        /// a timer token source that is not linked to the generation (the old shape) fails here.
        /// </summary>
        [Fact]
        public void A_user_reload_during_a_timer_load_cancels_the_timer_load_and_starts_a_live_one()
        {
            using var gate = new PeriodicRefreshGate();
            using var timerLoad = gate.CreateTimerLoadSource(TimeSpan.FromMinutes(5));
            timerLoad.IsCancellationRequested.Should().BeFalse();

            var userLoad = gate.BeginUserLoad();

            timerLoad.IsCancellationRequested.Should().BeTrue("a user reload cancels and restarts ANY load, including the timer's");
            userLoad.IsCancellationRequested.Should().BeFalse("the user's own load must run");
        }

        [Fact]
        public void A_user_reload_is_never_skipped_even_while_a_load_is_in_flight()
        {
            using var gate = new PeriodicRefreshGate();
            var firstUser = gate.BeginUserLoad();
            using (gate.EnterLoad())
            {
                var secondUser = gate.BeginUserLoad();
                firstUser.IsCancellationRequested.Should().BeTrue("the user reload replaces the running load");
                secondUser.IsCancellationRequested.Should().BeFalse();
            }
        }

        [Fact]
        public void A_timer_load_created_after_a_user_reload_is_live_and_is_cancelled_by_the_next_reload()
        {
            using var gate = new PeriodicRefreshGate();
            gate.BeginUserLoad();
            using var timerLoad = gate.CreateTimerLoadSource(TimeSpan.FromMinutes(5));
            timerLoad.IsCancellationRequested.Should().BeFalse();
            gate.BeginUserLoad();
            timerLoad.IsCancellationRequested.Should().BeTrue();
        }

        [Fact]
        public async Task A_timer_load_still_times_out_on_its_own()
        {
            using var gate = new PeriodicRefreshGate();
            using var timerLoad = gate.CreateTimerLoadSource(TimeSpan.FromMilliseconds(20));
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!timerLoad.IsCancellationRequested && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            timerLoad.IsCancellationRequested.Should().BeTrue("the 30 s ceiling OnAutoRefresh always had must survive the linking");
        }

        [Fact]
        public void Cancelling_or_disposing_the_gate_cancels_the_running_load()
        {
            var gate = new PeriodicRefreshGate();
            var userLoad = gate.BeginUserLoad();
            gate.CancelCurrentLoad();
            userLoad.IsCancellationRequested.Should().BeTrue();

            var next = gate.BeginUserLoad();
            using var timerLoad = gate.CreateTimerLoadSource(TimeSpan.FromMinutes(5));
            gate.Dispose();
            next.IsCancellationRequested.Should().BeTrue("disposing the component cancels its in-flight load");
            timerLoad.IsCancellationRequested.Should().BeTrue();

            gate.BeginUserLoad().IsCancellationRequested.Should().BeTrue("a disposed component hands out no live token");
            using var late = gate.CreateTimerLoadSource(TimeSpan.FromMinutes(5));
            late.IsCancellationRequested.Should().BeTrue();
        }
    }
}
