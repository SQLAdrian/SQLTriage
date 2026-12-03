/* In the name of God, the Merciful, the Compassionate */

namespace SQLTriage.Data.Services
{
    // BM:CircuitConnectionState - is a browser attached to THIS circuit right now?
    /// <summary>
    /// Whether a browser is currently attached to this Blazor circuit. Registered SCOPED (one per
    /// circuit, in <c>AddSharedServices</c>) and flipped by <see cref="AppCircuitHandler"/>, which both
    /// Kestrel hosts register (<c>WindowsServiceHost.RegisterAllServices</c> for <c>--server</c> and
    /// <c>--service</c>, <c>ServerModeService.RegisterSharedSingletons</c> for the desktop's browser
    /// lane). Read by <see cref="SQLTriage.Data.PeriodicRefreshGate"/>, so every periodic refresh in a
    /// component skips while no browser is attached. Exercised in <c>CircuitConnectionStateTests</c>.
    ///
    /// <para><b>Why.</b> Measured 2026-09-11 on the installed service: after the browser closed it kept
    /// starting full 20-panel dashboard loads, because Blazor RETAINS a disconnected circuit (three
    /// minutes by default) so the user can resume it, and the component stays alive and subscribed to
    /// the refresh timer for that whole window. Shortening the retention would change what a user sees
    /// when a connection blips; knowing the connection is down changes nothing a connected user
    /// sees.</para>
    ///
    /// <para><b>The default is CONNECTED</b>, and that is the fail-safe direction. The WPF desktop has
    /// no circuit and nothing ever flips this, so it refreshes exactly as before; a Kestrel circuit
    /// starts connected, and only a real <c>OnConnectionDownAsync</c> stops its refreshes, until
    /// <c>OnConnectionUpAsync</c> resumes them.</para>
    /// </summary>
    public sealed class CircuitConnectionState
    {
        private volatile bool _connected = true;

        /// <summary>True unless the circuit handler has seen the connection go down (and not come back).</summary>
        public bool IsConnected => _connected;

        /// <summary>Called by the circuit handler when the browser's connection drops.</summary>
        public void MarkConnectionDown() => _connected = false;

        /// <summary>Called by the circuit handler when a browser (re)connects to this circuit.</summary>
        public void MarkConnectionUp() => _connected = true;
    }
}
