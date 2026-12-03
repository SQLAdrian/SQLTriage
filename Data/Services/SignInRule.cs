/* In the name of God, the Merciful, the Compassionate */

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// I1 (lane bundle-u8-lan-sign-in, member 1): the 401 refusal body, the sign-in page's
    /// <c>signin_required</c> sentence and the admission log line's loopback clause come from this ONE
    /// host-aware class, and each is true for the host it runs on.
    ///
    /// <para>On every shipped host (<see cref="HostEnvironmentInfo.HeadlessService"/>,
    /// <see cref="HostEnvironmentInfo.DesktopServerMode"/>) <see cref="HostEnvironmentInfo.LoopbackRequiresLocalAdministrator"/>
    /// is true, so a caller on this server's own loopback address is admitted only with the
    /// local-administrator proof (<see cref="LoopbackTrust.Qualifies"/>). A sentence saying loopback is
    /// exempt, or that browsing on the server is unaffected, is false there. The false-flag sentences
    /// describe the test-only host model, where any loopback caller is admitted.</para>
    ///
    /// <para>Callers: <see cref="InteractiveAppAdmission.UseSqlTriageAdmission"/> (body and log line) and
    /// <c>SqlTriageAuth.DescribeError</c> (the sign-in page). Guard: <c>SignInRuleTests</c>, plus the socket
    /// case in <c>InteractiveAppAdmissionTests</c> and the page case in <c>SqlTriageAuthLoginPageTests</c>.
    /// The approved wording (texts 1, 2 and 2b) is Adrian's ruling of 2026-11-24; change it only with a new ruling.</para>
    /// </summary>
    internal static class SignInRule
    {
        /// <summary>The body of a non-navigation refusal (401, text/plain, one line).</summary>
        internal static string RefusalBody(bool requiresLocalAdministrator)
            => requiresLocalAdministrator
                ? "SQLTriage requires sign-in. Open " + InteractiveAppAdmission.SignInPath
                    + " in a browser on this address and sign in. On the server itself, a member of its "
                    + "Administrators group can sign in with Windows there."
                : "SQLTriage requires sign-in for requests from another machine. Open " + InteractiveAppAdmission.SignInPath
                    + " in a browser on this address and sign in; requests from this machine are admitted without sign-in.";

        /// <summary>
        /// The sign-in page's sentence for <see cref="InteractiveAppAdmission.SignInRequiredError"/>.
        /// <paramref name="anyMethodOffered"/> false (the page offers no sign-in method, so it says "There is no
        /// way to sign in") drops "Pick a sign-in method below.": on a shipped host that is approved text 2b
        /// (Adrian 2026-11-24 ~19:0x), else text 2.
        /// </summary>
        internal static string SignInRequiredSentence(bool requiresLocalAdministrator, bool anyMethodOffered)
            => "SQLTriage needs you to sign in before it will open. "
               + (anyMethodOffered ? "Pick a sign-in method below. " : "")
               + (requiresLocalAdministrator
                   ? "On the server itself, a member of its Administrators group can sign in with Windows."
                   : "Requests from this machine are admitted without sign-in.");

        /// <summary>The loopback clause of the admission refusal's log line (an operator reads it, not a client).</summary>
        internal static string LoopbackLogClause(bool requiresLocalAdministrator)
            => requiresLocalAdministrator
                ? "on this machine, a member of the Administrators group signs in with Windows there."
                : "loopback is exempt.";
    }
}
