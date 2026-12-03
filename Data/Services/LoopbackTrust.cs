/* In the name of God, the Merciful, the Compassionate */

namespace SQLTriage.Data.Services
{
    // BM:LoopbackTrust.Class — the ONE answer to "may this caller use a loopback-only privilege"
    /// <summary>
    /// INV-8h. The ONE answer to "may this caller use a loopback-only privilege": the bootstrap
    /// hatch (admission, <see cref="AppUserState"/>, <c>/auth/me</c>'s report of it, the REST API's
    /// tier-3 hatch) and break-glass (<see cref="AppUserState.IsAuthorizedWithBreakGlass"/>,
    /// <see cref="AppUserState.BreakGlassState"/>).
    ///
    /// <para>On a host that serves browsers (the Windows service, <c>--server</c>, the desktop's
    /// server mode) being on loopback is NOT enough: the caller's Windows sign-in must have proved
    /// membership of BUILTIN\Administrators (<see cref="LocalAdministratorProof"/>). Any local user
    /// can open a browser on the box, and on a terminal server or a shared jump host that is many
    /// people. The WPF desktop window (<see cref="HostEnvironmentInfo.Desktop"/>) is not a network
    /// caller and is unchanged.</para>
    ///
    /// <para>Every site that decides a loopback-only privilege calls this, INLINE, as the argument
    /// of the decision it feeds. Census (reads IL, not text):
    /// <c>LoopbackTrustCensusTests.Every_loopback_privilege_goes_through_LoopbackTrust</c> and
    /// <c>LoopbackTrustCensusTests.Every_loopback_read_is_classified</c>. Table:
    /// <c>LoopbackTrustDecisionTableTests.Qualifies_matches_the_table</c>.</para>
    ///
    /// <para>RULE-6 SURFACE: three inputs, eight rows. A fix round may delete, move, narrow or test
    /// this; a new input or branch is a brief change.</para>
    /// </summary>
    public static class LoopbackTrust
    {
        /// <param name="loopback">The caller's SOCKET address is a loopback address.</param>
        /// <param name="provenLocalAdministrator">A Windows sign-in on this machine proved membership of S-1-5-32-544.</param>
        /// <param name="host">The container's host flags.</param>
        public static bool Qualifies(bool loopback, bool provenLocalAdministrator, HostEnvironmentInfo host)
            => loopback && (!host.LoopbackRequiresLocalAdministrator || provenLocalAdministrator);
    }
}
