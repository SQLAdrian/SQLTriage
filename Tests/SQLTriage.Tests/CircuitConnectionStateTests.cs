/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    // BM:CircuitConnectionStateTests - no periodic refresh for a circuit no browser is attached to
    /// <summary>
    /// The B half of lane <c>refresh-has-no-inflight-guard</c> (2026-09-22): <b>no refresh runs for a
    /// circuit no browser is attached to.</b> Measured 2026-09-11 on the installed service: after the
    /// browser closed, full 20-panel dashboard loads kept starting, because Blazor retains a
    /// disconnected circuit (three minutes by default) and its components stay subscribed to the
    /// refresh timer for that whole window.
    ///
    /// <para>The mechanism has three parts, each pinned here: <see cref="CircuitConnectionState"/>
    /// (scoped, default CONNECTED), <see cref="AppCircuitHandler"/> which flips it, and
    /// <see cref="PeriodicRefreshGate.DecideTick"/> which reads it. The last group builds BOTH Kestrel
    /// hosts' real containers and proves the handler and the components of one circuit share ONE
    /// state instance - before this lane <c>WindowsServiceHost</c> registered no circuit handler at
    /// all, so nothing could have flipped it on the installed service. That the framework really calls
    /// <c>OnConnectionDownAsync</c> when a browser goes away is proved live on a throwaway, not
    /// here.</para>
    /// </summary>
    public class CircuitConnectionStateTests
    {
        [Fact]
        public void A_new_circuit_state_reads_connected()
        {
            new CircuitConnectionState().IsConnected.Should().BeTrue(
                "the WPF desktop has no circuit and nothing ever flips this; it must keep refreshing");
        }

        [Fact]
        public void A_tick_for_a_circuit_whose_connection_is_down_starts_no_load()
        {
            var state = new CircuitConnectionState();
            using var gate = new PeriodicRefreshGate(state);
            state.MarkConnectionDown();
            gate.DecideTick().Should().Be(RefreshTickDecision.SkipDisconnected,
                "no browser is attached, so a full dashboard load would be work for nobody");
        }

        [Fact]
        public void When_the_connection_comes_back_the_next_tick_loads()
        {
            var state = new CircuitConnectionState();
            using var gate = new PeriodicRefreshGate(state);
            state.MarkConnectionDown();
            gate.DecideTick().Should().Be(RefreshTickDecision.SkipDisconnected);
            state.MarkConnectionUp();
            gate.DecideTick().Should().Be(RefreshTickDecision.Load, "a resumed circuit must refresh again");
        }

        [Fact]
        public void Disconnected_wins_over_in_flight_and_a_gate_with_no_state_reads_connected()
        {
            var state = new CircuitConnectionState();
            using var gate = new PeriodicRefreshGate(state);
            using (gate.EnterLoad())
            {
                state.MarkConnectionDown();
                gate.DecideTick().Should().Be(RefreshTickDecision.SkipDisconnected);
            }

            using var noHost = new PeriodicRefreshGate(null);
            noHost.IsConnected.Should().BeTrue();
            noHost.DecideTick().Should().Be(RefreshTickDecision.Load);
        }

        [Fact]
        public async Task The_circuit_handler_flips_the_state_down_and_back_up()
        {
            var state = new CircuitConnectionState();
            var handler = new AppCircuitHandler(NullLogger<AppCircuitHandler>.Instance, state);

            // Circuit has no public constructor; the handler reads circuit?.Id only for its log line.
            await handler.OnConnectionDownAsync(null!, CancellationToken.None);
            state.IsConnected.Should().BeFalse("OnConnectionDownAsync is the only signal the server gets that the browser went away");

            await handler.OnConnectionUpAsync(null!, CancellationToken.None);
            state.IsConnected.Should().BeTrue();
        }

        // ---- both Kestrel hosts, real containers ----

        private sealed class EmptyProvider : IServiceProvider
        {
            public object? GetService(Type serviceType) => null;
        }

        private static ServiceProvider ServiceHostContainer()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
            services.AddSingleton<IConfiguration>(configuration);
            WindowsServiceHost.RegisterAllServices(services, configuration);
            return services.BuildServiceProvider();
        }

        private static ServiceProvider DesktopBrowserLaneContainer()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            ServerModeService.RegisterSharedSingletons(services, new EmptyProvider());
            return services.BuildServiceProvider();
        }

        public static IEnumerable<object[]> Hosts() => new[]
        {
            new object[] { "WindowsServiceHost (--server / --service)" },
            new object[] { "ServerModeService (desktop browser lane)" },
        };

        private static ServiceProvider Build(string host) =>
            host.StartsWith("WindowsServiceHost", StringComparison.Ordinal) ? ServiceHostContainer() : DesktopBrowserLaneContainer();

        [Theory]
        [MemberData(nameof(Hosts))]
        public async Task Each_host_registers_exactly_one_app_circuit_handler_that_flips_the_state_its_circuit_reads(string host)
        {
            using var provider = Build(host);
            using var circuit = provider.CreateScope();

            var handlers = circuit.ServiceProvider.GetServices<CircuitHandler>().ToList();
            handlers.OfType<AppCircuitHandler>().Should().ContainSingle(
                $"{host} must run the handler that tells the circuit whether a browser is attached - and only once");

            var state = circuit.ServiceProvider.GetRequiredService<CircuitConnectionState>();
            state.IsConnected.Should().BeTrue();

            await handlers.OfType<AppCircuitHandler>().Single().OnConnectionDownAsync(null!, CancellationToken.None);
            state.IsConnected.Should().BeFalse("the handler and the circuit's components must share ONE scoped state instance");

            using var otherCircuit = provider.CreateScope();
            otherCircuit.ServiceProvider.GetRequiredService<CircuitConnectionState>().IsConnected.Should().BeTrue(
                "one browser leaving must not pause another circuit's refresh");
        }
    }
}
