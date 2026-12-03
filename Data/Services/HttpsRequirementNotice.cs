/* In the name of God, the Merciful, the Compassionate */

using Serilog;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// I4 (lane bundle-u8-lan-sign-in): whenever "Require HTTPS from other machines" is ON while HTTPS is not Live, the host
    /// says so at start-up (<see cref="LogAtStartIfNeeded"/>, both hosts, the line before
    /// <c>SqlTriageAuth.WarnIfOAuthNeedsHttpsCallback</c>, where the HTTPS state is final on every path) and every routed
    /// page says so to a caller who may open Settings (MainLayout's RenderPageNotices; not while the probe is still running,
    /// HttpsState Unknown, and not in the desktop window, which has no WebListenerInfo). The reading of Live is
    /// <see cref="WebListenerInfo.IsLive"/>, the one LanTransportPolicy decides by, because text 5 describes that decision.
    /// Guard: <c>HttpsRequirementNoticeTests</c>.
    /// </summary>
    internal static class HttpsRequirementNotice
    {
        /// <summary>Approved text 5 (Adrian 2026-11-24), verbatim: the banner and the start-up warning.</summary>
        internal const string Text =
            "Require HTTPS from other machines is on, but HTTPS is not working on this server, so other machines can still "
            + "connect over plain HTTP. Check the server's certificate, then restart SQLTriage.";

        /// <summary>The setting is on AND HTTPS is not Live (<see cref="WebListenerInfo.IsLive"/>). Pure.</summary>
        internal static bool ShouldWarn(bool requireHttpsFromOtherMachines, HttpsListenerState state, int? httpsPort)
            => requireHttpsFromOtherMachines && !WebListenerInfo.IsLive(state, httpsPort);

        /// <summary>ONE Warning carrying <see cref="Text"/> when <see cref="ShouldWarn"/> holds for this host, else nothing.</summary>
        internal static void LogAtStartIfNeeded(WebListenerInfo info)
        {
            if (ShouldWarn(info.RequireHttpsFromOtherMachines, info.HttpsState, info.HttpsPort))
                Log.Warning("[HTTPS] {Notice}", Text);
        }
    }
}
