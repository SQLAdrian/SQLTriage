/* In the name of God, the Merciful, the Compassionate */

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Security.Principal;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Win32.SafeHandles;
using Serilog;

namespace SQLTriage.Data.Services
{
    // BM:LocalAdministratorProof.Class — proves BUILTIN\Administrators from a Windows sign-in, and carries the proof
    /// <summary>
    /// INV-8h. The proof that a browser caller on THIS machine is a member of BUILTIN\Administrators
    /// (<c>S-1-5-32-544</c>), read from the Windows sign-in token, and the cookie that carries it.
    ///
    /// <para><b>Read from TokenGroups, WHATEVER the group's attributes.</b> A UAC-filtered
    /// administrator's loopback Negotiate token carries 544 as DENY-ONLY (attributes 0x10), and both
    /// <c>WindowsIdentity.Groups</c> and <c>WindowsPrincipal.IsInRole</c> answer "not a member" for
    /// it. PROVED 2026-10-10 on this box
    /// (<c>evidence/service-first-u8-stage3-2026-10-10/critic-b/loopback-negotiate.out.txt</c>). The
    /// account IS an administrator of the machine; the filter only says this logon is not elevated.
    /// So this reads <c>GetTokenInformation(TokenGroups)</c> and counts 544 in any state. Never
    /// replace it with <c>IsInRole</c>: <c>LocalAdministratorProofTests</c> pins the deny-only row.</para>
    ///
    /// <para><b>The proof is its own cookie</b> (<see cref="Scheme"/>), never a claim on the session
    /// cookie, so it survives a store that refuses the user (break-glass needs it exactly then) and
    /// a sign-in that never creates an RBAC user (proof-only mode). It is only ever AUTHENTICATED,
    /// never challenged. The per-request middleware in <see cref="SqlTriageAuth.UseSqlTriageAuth"/>
    /// attaches it to the request as an identity with no authentication type (<see cref="StampLabel"/>),
    /// so a Blazor circuit sees it without the caller becoming "signed in" (ruling SC-05).</para>
    /// </summary>
    public static class LocalAdministratorProof
    {
        /// <summary>BUILTIN\Administrators.</summary>
        public const string AdministratorsSid = "S-1-5-32-544";

        /// <summary>The authentication scheme of the proof cookie. Registered only by a host that requires the proof.</summary>
        public const string Scheme = "SQLTriage.LocalAdminProof";

        /// <summary>The proof cookie's name before the host's tag.</summary>
        public const string CookieNamePrefix = ".SQLTriage.LocalAdminProof";

        /// <summary>
        /// The label of the identity the per-request middleware attaches. <see cref="FromPrincipal"/>
        /// counts ONLY an identity with this label, no authentication type, and the claim.
        /// </summary>
        internal const string StampLabel = "sqltriage:local-admin-proof";

        /// <summary>The proof cookie's name for a host tag (<c>Svc.{port}</c>, <c>Srv.{port}</c>).</summary>
        public static string CookieName(string? cookieTag)
            => string.IsNullOrEmpty(cookieTag) ? CookieNamePrefix : CookieNamePrefix + "." + cookieTag;

        // ── The pure decisions (RULE-6 SURFACES) ─────────────────────────────

        /// <summary>
        /// True when any row's SID is <c>S-1-5-32-544</c> (ordinal), WHATEVER its attributes: enabled
        /// (0x7), deny-only (0x10), both, or none. RULE-6 SURFACE; table in
        /// <c>LocalAdministratorProofTests</c>.
        /// </summary>
        public static bool ContainsAdministrators(IEnumerable<(string Sid, uint Attributes)> groups)
        {
            foreach (var group in groups)
                if (string.Equals(group.Sid, AdministratorsSid, StringComparison.Ordinal))
                    return true;
            return false;
        }

        /// <summary>A proof is minted only for a LOOPBACK caller who IS a member. RULE-6 SURFACE (4 rows).</summary>
        public static bool MayMint(bool loopback, bool isMember) => loopback && isMember;

        // ── Reading the token ────────────────────────────────────────────────

        /// <summary>What one read of a token found. <see cref="Attributes"/> is null when 544 is absent.</summary>
        public readonly record struct Reading(bool IsMember, uint? Attributes, string? Error);

        /// <summary>
        /// The production probe: is the signed-in Windows account a member of BUILTIN\Administrators?
        /// Reads TokenGroups by P/Invoke. A failure to read is "not a member" (the safe direction).
        /// </summary>
        public static bool IsMember(WindowsIdentity identity) => Read(identity).IsMember;

        /// <summary>
        /// <see cref="IsMember"/> with the attributes 544 carried, for the proof log line. Fails CLOSED:
        /// a token that cannot be read is not a member.
        /// </summary>
        public static Reading Read(WindowsIdentity identity)
        {
            try
            {
                var rows = ReadTokenGroups(identity.AccessToken);
                uint? attributes = null;
                foreach (var row in rows)
                    if (string.Equals(row.Sid, AdministratorsSid, StringComparison.Ordinal)) { attributes = row.Attributes; break; }
                return new Reading(ContainsAdministrators(rows), attributes, null);
            }
            catch (Exception ex)
            {
                return new Reading(false, null, ex.GetType().Name + ": " + SafeErrorText.ForSharedStore(ex, null));
            }
        }

        /// <summary>
        /// Every (SID, attributes) row of the token's TokenGroups, deny-only rows included. Two-call
        /// size pattern; the buffer is freed in a finally.
        /// </summary>
        internal static IReadOnlyList<(string Sid, uint Attributes)> ReadTokenGroups(SafeAccessTokenHandle token)
        {
            GetTokenInformation(token, TokenGroupsClass, IntPtr.Zero, 0, out var needed);
            if (needed <= 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetTokenInformation(TokenGroups) returned no size");

            var buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (!GetTokenInformation(token, TokenGroupsClass, buffer, needed, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GetTokenInformation(TokenGroups) failed");

                // TOKEN_GROUPS = { DWORD GroupCount; SID_AND_ATTRIBUTES Groups[]; }. The array is
                // aligned to a pointer, so it starts at IntPtr.Size on both x86 and x64.
                var count = Marshal.ReadInt32(buffer);
                var size = Marshal.SizeOf<SidAndAttributes>();
                var rows = new List<(string, uint)>(count);
                for (var i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<SidAndAttributes>(buffer + IntPtr.Size + i * size);
                    rows.Add((new SecurityIdentifier(row.Sid).Value, row.Attributes));
                }
                return rows;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private const int TokenGroupsClass = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct SidAndAttributes
        {
            public IntPtr Sid;
            public uint Attributes;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(
            SafeAccessTokenHandle tokenHandle, int tokenInformationClass, IntPtr tokenInformation,
            int tokenInformationLength, out int returnLength);

        /// <summary>
        /// ONE line per proof attempt. The live gate (L8-6) reads it, and SA-18 wants the attributes on
        /// the record: <c>[Auth] Local administrator proof for {Principal}: {Result} (S-1-5-32-544 attributes {Attributes})</c>.
        /// </summary>
        public static void LogTokenGroups(string principal, Reading reading)
        {
            var attributes = reading.Attributes is uint a ? "0x" + a.ToString("X") : "none";
            if (reading.Error != null)
                Log.Warning("[Auth] Local administrator proof for {Principal}: {Result} (S-1-5-32-544 attributes {Attributes}) token read failed: {Error}",
                    principal, "not proved", attributes, reading.Error);
            else
                Log.Information("[Auth] Local administrator proof for {Principal}: {Result} (S-1-5-32-544 attributes {Attributes})",
                    principal, reading.IsMember ? "member" : "not a member", attributes);
        }

        // ── The cookie ───────────────────────────────────────────────────────

        /// <summary>
        /// The proof cookie's options. Fixed values; <c>CompleteWindowsSignInTests.Proof_cookie_options_are_the_ruled_ones</c>
        /// asserts each.
        /// </summary>
        internal static void ConfigureCookie(CookieAuthenticationOptions options, string? cookieTag)
        {
            options.Cookie.Name = CookieName(cookieTag);
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;

            // SB-06 c): 8 h SLIDING proof. A local user who captures an administrator's proof cookie through
            // a page on another localhost port keeps it while it is used. Not re-probed per request, by ruling.
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = true;

            // Only ever AUTHENTICATED, never challenged: it is not the default scheme and nothing names it
            // in a challenge. ASP.NET fills in a LoginPath default regardless, so a challenge that ever did
            // reach it answers a bare status instead of redirecting to a page that does not exist.
            options.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
            options.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };

            // I3 (lane bundle-u8-lan-sign-in): a proof issued before its holder signed out (in any browser) is refused.
            // The SAME static as the session cookie; never a lambda. The 8 h sliding lifetime above is unchanged.
            options.Events.OnValidatePrincipal = SignOutGenerations.ValidateTicketAsync;
        }

        /// <summary>
        /// Mints the proof: the Windows user's SID, <c>LocalAdministrator=true</c> and the sign-out stamp, nothing else
        /// (<see cref="NewTicket"/>). Callers mint ONLY when <see cref="MayMint"/> holds. <paramref name="rbac"/> is the
        /// pipeline's RbacService (its sign-out store); nothing is resolved from DI.
        /// </summary>
        internal static Task MintAsync(HttpContext ctx, string? sid, RbacService rbac)
            => ctx.SignInAsync(Scheme, NewTicket(sid, rbac));

        /// <summary>
        /// THE builder of a proof ticket (generation rule 2a, lane bundle-u8-lan-sign-in 2d): <c>LocalAdministrator=true</c>,
        /// the SID when there is one, and the <see cref="SqlTriageAuthClaims.SignOutGeneration"/> stamp for
        /// <see cref="SignOutGenerations.KeyFor"/> of the identity (a proof with no SID is keyed
        /// <see cref="SignOutGenerations.NoSidProofKey"/>). <see cref="MintAsync"/> and every test that needs a proof
        /// build it here.
        /// </summary>
        internal static ClaimsPrincipal NewTicket(string? sid, RbacService rbac)
        {
            var claims = new List<Claim> { new(SqlTriageAuthClaims.LocalAdministrator, "true") };
            if (!string.IsNullOrEmpty(sid)) claims.Add(new Claim(ClaimTypes.PrimarySid, sid));
            var identity = new ClaimsIdentity(claims, Scheme);
            identity.AddClaim(new Claim(SqlTriageAuthClaims.SignOutGeneration,
                rbac.SignOutGenerations.Stamp(SignOutGenerations.KeyFor(identity)!)));
            return new ClaimsPrincipal(identity);
        }

        /// <summary>
        /// INVARIANT I2: expires the proof cookie when THIS request carries a proof that authenticates
        /// (<see cref="AuthenticateAsync"/> is not null), and does nothing otherwise: no Set-Cookie for a
        /// request that holds no proof, and never a throw on a host that does not register the scheme
        /// (AuthenticateAsync is null there). "Carries" is read by AUTHENTICATING rather than by the
        /// cookie's name because only a proof that authenticates can admit anything, and the name is
        /// per-host (tagged) while the scheme is not. Called by SqlTriageAuth.CompleteWindowsSignIn when
        /// a Windows sign-in does not mint. One of exactly two SignOutAsync sites in the product
        /// (SignOutSiteCensusTests); the other is SqlTriageAuth.SignOutEverySchemeAsync.
        /// </summary>
        internal static async Task<bool> ClearIfCarriedAsync(HttpContext ctx)
        {
            if (await AuthenticateAsync(ctx) is null) return false;
            await ctx.SignOutAsync(Scheme);
            Log.Information("[Auth] Local administrator proof cleared: a Windows sign-in on this browser did not prove a local administrator");
            return true;
        }

        /// <summary>
        /// Authenticates the proof scheme for this request. A failure of any kind (no cookie, a cookie
        /// that will not decrypt, the scheme not registered on this host) is "no proof", never an
        /// exception: the same shape as admission's session-cookie read.
        /// </summary>
        public static async Task<ClaimsPrincipal?> AuthenticateAsync(HttpContext ctx)
        {
            try
            {
                var result = await ctx.AuthenticateAsync(Scheme);
                if (!result.Succeeded || result.Principal == null) return null;
                foreach (var identity in result.Principal.Identities)
                    if (identity.IsAuthenticated
                        && string.Equals(identity.AuthenticationType, Scheme, StringComparison.Ordinal)
                        && identity.HasClaim(SqlTriageAuthClaims.LocalAdministrator, "true"))
                        return result.Principal;
                return null;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[Auth] Local administrator proof did not authenticate for {Path}; treating as no proof", ctx.Request.Path);
                return null;
            }
        }

        /// <summary>
        /// The identity the per-request middleware attaches for an authenticated <paramref name="proof"/>. NO authentication
        /// type: it never signs anyone in. I3 (5a): besides <c>LocalAdministrator=true</c> it carries exactly two claims,
        /// the proof ticket's sign-out key (<see cref="SqlTriageAuthClaims.ProofSignOutKey"/>) and its generation
        /// (<see cref="SqlTriageAuthClaims.ProofSignOutGeneration"/>), under PRIVATE types. It NEVER copies
        /// <c>ClaimTypes.PrimarySid</c> or <see cref="SqlTriageAuthClaims.SignOutGeneration"/>: the circuit principal is
        /// the session identity plus this stamp, and PrimarySid is read off it as the session's (ApiAuthorization,
        /// AppUserState.InitAsync, /auth/me).
        /// </summary>
        internal static ClaimsIdentity StampIdentity(ClaimsPrincipal proof)
        {
            var (key, claim) = TicketOf(proof);
            var claims = new List<Claim> { new(SqlTriageAuthClaims.LocalAdministrator, "true") };
            if (key != null) claims.Add(new Claim(SqlTriageAuthClaims.ProofSignOutKey, key));
            if (claim != null) claims.Add(new Claim(SqlTriageAuthClaims.ProofSignOutGeneration, claim));
            return new ClaimsIdentity(claims) { Label = StampLabel };
        }

        /// <summary>
        /// The proof ticket's (sign-out key, SignOutGeneration value) in <paramref name="principal"/>: read from the stamp
        /// identity's two private claims when it carries the stamp, else computed from an AUTHENTICATED proof identity
        /// (<see cref="SignOutGenerations.KeyFor"/>), else (null, null).
        /// </summary>
        internal static (string? Key, string? Claim) TicketOf(ClaimsPrincipal? principal)
        {
            if (principal == null) return (null, null);
            foreach (var identity in principal.Identities)
                if (string.Equals(identity.Label, StampLabel, StringComparison.Ordinal)
                    && !identity.IsAuthenticated
                    && identity.HasClaim(SqlTriageAuthClaims.LocalAdministrator, "true"))
                    return (identity.FindFirst(SqlTriageAuthClaims.ProofSignOutKey)?.Value,
                            identity.FindFirst(SqlTriageAuthClaims.ProofSignOutGeneration)?.Value);
            foreach (var identity in principal.Identities)
                if (identity.IsAuthenticated
                    && string.Equals(identity.AuthenticationType, Scheme, StringComparison.Ordinal)
                    && identity.HasClaim(SqlTriageAuthClaims.LocalAdministrator, "true"))
                    return (SignOutGenerations.KeyFor(identity), identity.FindFirst(SqlTriageAuthClaims.SignOutGeneration)?.Value);
            return (null, null);
        }

        /// <summary>
        /// True only for a principal carrying the identity <see cref="StampIdentity(ClaimsPrincipal)"/> builds: the
        /// label, no authentication type, and the claim. A session cookie can never carry it
        /// (<c>CompleteWindowsSignInTests.The_session_cookie_never_carries_the_proof</c>).
        /// </summary>
        public static bool FromPrincipal(ClaimsPrincipal? principal)
        {
            if (principal == null) return false;
            foreach (var identity in principal.Identities)
                if (string.Equals(identity.Label, StampLabel, StringComparison.Ordinal)
                    && !identity.IsAuthenticated
                    && identity.HasClaim(SqlTriageAuthClaims.LocalAdministrator, "true"))
                    return true;
            return false;
        }
    }
}
