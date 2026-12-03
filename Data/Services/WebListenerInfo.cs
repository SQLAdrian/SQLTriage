/* In the name of God, the Merciful, the Compassionate */

using System.Threading;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// The ports a web host actually bound. Each host (desktop server mode in
    /// <see cref="ServerModeService"/>, the service / <c>--server</c> host in
    /// <see cref="WindowsServiceHost"/>) registers ONE instance before <c>Build()</c> and sets
    /// <see cref="HttpsPort"/> inside the Kestrel callback where HTTPS binds, and nowhere else. Null
    /// means no HTTPS listener was bound (the certificate failed its handshake, or HTTPS is off).
    ///
    /// <para>INV-8f: the sign-in page reads it to send a network caller on plain HTTP to the HTTPS
    /// address instead of showing a password form (<see cref="SqlTriageAuth"/>). Guard:
    /// <c>LocalPasswordTransportTests</c>.</para>
    /// </summary>
    public sealed class WebListenerInfo
    {
        public int HttpPort { get; set; }

        /// <summary>The CONFIGURED HTTPS port: set where the HTTPS listener is configured. Configured is
        /// not serving; read <see cref="HttpsState"/> (or <see cref="IsHttpsLive"/>) for that.</summary>
        public int? HttpsPort { get; set; }

        private int _httpsState;   // HttpsListenerState, written by a probe thread, read per request

        /// <summary>
        /// Whether HTTPS is MEASURED to be serving (U8 stage 4b, C7.3, INV-8n). INVARIANT:
        /// <see cref="HttpsListenerState.Live"/> is set only after a real TLS handshake against the BOUND
        /// listener served the expected thumbprint (<see cref="SelfSignedTlsCertificate.MeasureHttps"/>, the one
        /// writer of Live on both hosts), and only when <see cref="HttpsPort"/> is set. Absent: no HTTPS listener,
        /// or the probe failed. Unknown: not yet measured (start-up), and what a host that never registered
        /// this reads as. Unknown and Absent are both "not Live" (SC-04). Volatile: set from the probe thread,
        /// read on every request by <see cref="LanTransportPolicy"/>. Guards: <c>HttpsListenerStateTests</c>,
        /// <c>LanTransportPolicyTests</c>.
        /// </summary>
        public HttpsListenerState HttpsState
        {
            get => (HttpsListenerState)Volatile.Read(ref _httpsState);
            set => Volatile.Write(ref _httpsState, (int)value);
        }

        /// <summary>INV-8n's one reading of "Live": measured Live AND a configured port to send a caller to.</summary>
        public bool IsHttpsLive => IsLive(HttpsState, HttpsPort);

        /// <summary>
        /// THE one reading of "HTTPS is Live" (generation rule 2a, lane bundle-u8-lan-sign-in C3-09): measured Live AND a
        /// port to send a caller to. Called by <see cref="IsHttpsLive"/>, by <see cref="LanTransportPolicy"/>'s per-request
        /// decision and by <see cref="HttpsRequirementNotice.ShouldWarn"/>; none of them spells the expression.
        /// </summary>
        internal static bool IsLive(HttpsListenerState state, int? port) => state == HttpsListenerState.Live && port is int;

        /// <summary>
        /// The operator's <c>RequireHttpsFromOtherMachines</c> setting (Adrian 2026-10-14, default OFF), read ONCE at
        /// host start by <see cref="LanTransportPolicy.ReadRequireHttpsFromOtherMachines"/> from the same configuration
        /// the host reads <c>ServicePort</c> / <c>ServiceBindAddress</c> from, by BOTH hosts. Captured by the policy at
        /// install; changing it needs a restart. Guard: <c>LanTransportPolicyTests</c>.
        /// </summary>
        public bool RequireHttpsFromOtherMachines { get; init; }
    }

    /// <summary>The measured HTTPS state of a host (see <see cref="WebListenerInfo.HttpsState"/>).</summary>
    public enum HttpsListenerState
    {
        /// <summary>Not measured yet, or no <see cref="WebListenerInfo"/> registered. Not Live.</summary>
        Unknown = 0,
        /// <summary>A TLS handshake against the bound listener served the expected certificate.</summary>
        Live = 1,
        /// <summary>No HTTPS listener, or the probe against it failed. Not Live.</summary>
        Absent = 2,
    }
}
