/* In the name of God, the Merciful, the Compassionate */

using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services
{
    // BM:AppCircuitHandler.Class — monitors Blazor Server circuit lifecycle for diagnostics
    /// <summary>
    /// Monitors Blazor Server circuit lifecycle for diagnostics, and tells the circuit's
    /// <see cref="CircuitConnectionState"/> whether a browser is attached.
    ///
    /// <para><b>Registered SCOPED in BOTH Kestrel hosts</b> - <c>WindowsServiceHost.RegisterAllServices</c>
    /// (the <c>--server</c> and <c>--service</c> host) and <c>ServerModeService.RegisterSharedSingletons</c>
    /// (the desktop's browser lane). Until 2026-09-22 it was registered only in the second, so no
    /// circuit handler ran on the installed service at all. Blazor resolves circuit handlers from the
    /// circuit's own scope, so the <see cref="CircuitConnectionState"/> injected here is the same
    /// instance every component in that circuit reads. Both registrations are pinned by
    /// <c>CircuitConnectionStateTests</c>.</para>
    /// </summary>
    public class AppCircuitHandler : CircuitHandler
    {
        private readonly ILogger<AppCircuitHandler> _logger;
        private readonly CircuitConnectionState _connection;
        private static int _activeCircuits;

        public static int ActiveCircuits => _activeCircuits;

        public AppCircuitHandler(ILogger<AppCircuitHandler> logger, CircuitConnectionState connection)
        {
            _logger = logger;
            _connection = connection;
        }

        public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
        {
            var count = Interlocked.Increment(ref _activeCircuits);
            _logger.LogInformation("Blazor circuit opened: {CircuitId} (active: {Count})", circuit?.Id, count);
            return Task.CompletedTask;
        }

        public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
        {
            var count = Interlocked.Decrement(ref _activeCircuits);
            _logger.LogInformation("Blazor circuit closed: {CircuitId} (active: {Count})", circuit?.Id, count);
            return Task.CompletedTask;
        }

        public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
        {
            _connection.MarkConnectionUp();
            // Information, not Debug: the connection flips are what the periodic refreshes now obey,
            // so the server log must be able to show when each one happened.
            _logger.LogInformation("Blazor circuit connection up: {CircuitId} - periodic refresh enabled", circuit?.Id);
            return Task.CompletedTask;
        }

        public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
        {
            _connection.MarkConnectionDown();
            _logger.LogWarning("Blazor circuit connection lost: {CircuitId} - periodic refresh paused until it reconnects", circuit?.Id);
            return Task.CompletedTask;
        }
    }
}
