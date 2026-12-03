/* In the name of God, the Merciful, the Compassionate */

namespace SQLTriage.Data.Services
{
    // BM:HostEnvironmentInfo.Class — tells a circuit which host it is running under
    /// <summary>
    /// Which host a DI container belongs to. Registered once per container, so a process
    /// running BOTH the WPF shell and a Kestrel listener answers differently on each side.
    ///
    /// <para>This replaces reading <c>ServerModeService.IsRunning</c> to decide whether auth
    /// applies, which was wrong in both directions:</para>
    /// <list type="bullet">
    /// <item><b>False negative.</b> The headless host (<c>--server</c> / the installed Windows
    /// service) never calls <c>ServerModeService.StartAsync</c>, so <c>IsRunning</c> was false
    /// and every browser circuit took the "WPF desktop, single user" branch and resolved to
    /// <b>admin</b>. On a listener bound to 0.0.0.0 that made every page — /settings, /query,
    /// /server-configuration — reachable as admin by any unauthenticated client on the network.</item>
    /// <item><b>False positive.</b> In the WPF process, turning server mode ON flipped
    /// <c>IsRunning</c> true for the DESKTOP container too, demoting the desktop user's own
    /// circuits to viewer.</item>
    /// </list>
    ///
    /// <para>The flag is a property of the container, not of the process, so neither confusion
    /// is expressible.</para>
    /// </summary>
    public class HostEnvironmentInfo
    {
        /// <summary>
        /// True when circuits from this container are served to a BROWSER over Kestrel and are
        /// therefore subject to RBAC. False for the WPF BlazorWebView, which is a single-user
        /// desktop surface with no network listener and no authentication.
        /// </summary>
        public bool IsBrowserHosted { get; init; }

        /// <summary>
        /// INV-8h. True on every SHIPPED browser host (the Windows service, <c>--server</c>, and the
        /// desktop's server mode): a loopback-only privilege (the bootstrap hatch, break-glass, the
        /// REST API's loopback hatch) is granted only to a caller whose Windows sign-in PROVED
        /// membership of BUILTIN\Administrators. Being on loopback alone grants nothing there. Read
        /// only through <see cref="LoopbackTrust.Qualifies"/>. Guards: <c>LoopbackTrustDecisionTableTests</c>,
        /// <c>LoopbackTrustCensusTests</c>, <c>HostFlagCensusTests</c>.
        /// </summary>
        public bool LoopbackRequiresLocalAdministrator { get; init; }

        /// <summary>
        /// True only for the desktop's server mode, whose browser host shares a process with the
        /// WPF window. DISPLAY ONLY: it picks the not-an-administrator refusal text (the window is
        /// the way in there). Never a safety input.
        /// </summary>
        public bool SharesProcessWithDesktopWindow { get; init; }

        /// <summary>The WPF desktop container: single user, always admin. Not a network caller.</summary>
        public static HostEnvironmentInfo Desktop => new() { IsBrowserHosted = false };

        /// <summary>
        /// TEST-ONLY MODEL: a Kestrel host that does NOT require a local administrator on loopback.
        /// No shipped host registers it (ruling SC-15, 2026-10-12; the name was kept instead of a
        /// 23-file rename). <c>HostFlagCensusTests.No_shipped_host_registers_BrowserHosted</c> reads
        /// the app assembly's IL and goes red if any product method calls this getter.
        /// </summary>
        public static HostEnvironmentInfo BrowserHosted => new() { IsBrowserHosted = true };

        /// <summary>The Windows service and <c>--server</c>: a proved local administrator is required on loopback.</summary>
        public static HostEnvironmentInfo HeadlessService => new()
        {
            IsBrowserHosted = true,
            LoopbackRequiresLocalAdministrator = true,
        };

        /// <summary>The desktop's server mode: as <see cref="HeadlessService"/>, plus the shared-process display flag.</summary>
        public static HostEnvironmentInfo DesktopServerMode => new()
        {
            IsBrowserHosted = true,
            LoopbackRequiresLocalAdministrator = true,
            SharesProcessWithDesktopWindow = true,
        };
    }
}
