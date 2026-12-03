/* In the name of God, the Merciful, the Compassionate */

// ── I1/I2 census: every SignOutAsync in the product sits in one of TWO named helpers (STRUCTURE: IL) ──
//
// Lane u8-logout-clears-admin-proof (G1-04 / G2-06). A sign-out that names one scheme by hand left the
// local-administrator proof cookie behind, and the proof alone admitted the browser in posture Off. The
// fix routes every sign-out through SqlTriageAuth.SignOutEverySchemeAsync (enumerates the scheme
// registry) and the one non-logout clear through LocalAdministratorProof.ClearIfCarriedAsync (a Windows
// sign-in that does not mint clears a proof the request carries).
//
// This reads the PRODUCT assembly's IL through LoopbackTrustIl.CallsTo (call/callvirt/newobj with
// resolved method tokens, not characters), so a reformatted or line-wrapped call cannot hide from it.
// A callee counts when its NAME is SignOutAsync, whatever declares it: every overload of
// AuthenticationHttpContextExtensions.SignOutAsync, IAuthenticationService.SignOutAsync and a handler's
// own IAuthenticationSignOutHandler.SignOutAsync. Lambdas and state machines fold into the method a
// developer wrote (LoopbackTrustIl.KeyOf).
//
// WHAT IT GUARANTEES: no third SignOutAsync site appears unlisted, and each helper keeps exactly its
// classified site count; the logout endpoint and the Windows completion are wired to their helper.
// WHAT IT DOES NOT GUARANTEE: a NEW path that ought to sign out but calls nothing is invisible to it,
// and a call through a delegate or reflection is not a call site. The behaviour of POST /auth/logout is
// guarded by LogoutIsPostTests, and I2's by CompleteWindowsSignInTests.

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    // Lane u8-logout-clears-admin-proof (2026-10-13, I1/I2): IL reads that assert sets, presences and emptiness.
    [PinsNoProductNumber("asserts that the set of product methods calling any SignOutAsync equals the classified set of two helpers "
        + "(unclassified and stale lists empty), and that the callers of each helper are exactly one named method (a set "
        + "compared as a rendered string). Like LoopbackTrustCensusTests it pins the SignOutAsync call-site count per "
        + "authored method, read from IL call instructions (structure, not characters), as a review trigger for a second "
        + "sign-out inside a listed helper, not a product claim; every site it prints is information.")]
    public sealed class SignOutSiteCensusTests
    {
        private readonly ITestOutputHelper _out;
        public SignOutSiteCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>The ONLY methods allowed to call SignOutAsync, each pinned by site count (LoopbackTrustCensusTests' Classified shape).</summary>
        private static readonly Dictionary<string, (int Sites, string Class)> Classified = new(StringComparer.Ordinal)
        {
            ["SqlTriageAuth::SignOutEverySchemeAsync"] = (1, "I1: signs out every scheme the registry can sign out (session + proof)"),
            ["LocalAdministratorProof::ClearIfCarriedAsync"] = (1, "I2: expires a CARRIED proof when a Windows sign-in does not mint"),
        };

        private Dictionary<string, int> Census(Func<System.Reflection.MethodBase, bool> callee, string label)
        {
            var sites = LoopbackTrustIl.CallsTo(callee);
            foreach (var s in sites.OrderBy(s => s.Key, StringComparer.Ordinal))
                _out.WriteLine($"{label}: {s.Key} <- {s.Method.DeclaringType?.FullName}::{s.Method.Name} @IL_{s.Il[s.Index].Offset:x4} calls {s.Callee.DeclaringType?.FullName}::{s.Callee.Name}");
            return sites.GroupBy(s => s.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        }

        [Fact]
        public void Every_SignOutAsync_call_sits_in_a_classified_helper()
        {
            var callers = Census(m => m.Name == "SignOutAsync", "SignOutAsync");

            var unclassified = callers.Keys.Except(Classified.Keys).ToList();
            var stale = Classified.Keys.Except(callers.Keys).ToList();
            var moved = callers.Where(r => Classified.TryGetValue(r.Key, out var c) && c.Sites != r.Value)
                .Select(r => $"{r.Key} has {r.Value} SignOutAsync site(s), classified {Classified[r.Key].Sites}").ToList();

            Assert.True(unclassified.Count == 0,
                "SignOutAsync called outside the two sign-out helpers: " + string.Join(", ", unclassified)
                + ". A sign-out must call SqlTriageAuth.SignOutEverySchemeAsync (I1: every scheme, from the registry), never name a scheme by hand.");
            Assert.True(moved.Count == 0, "The SignOutAsync site count in a helper changed: " + string.Join("; ", moved));
            Assert.True(stale.Count == 0, "Classified sign-out helpers no longer call SignOutAsync: " + string.Join(", ", stale));
        }

        [Fact]
        public void The_logout_endpoint_and_the_Windows_completion_are_wired_to_their_helper()
        {
            // Rendered as "Key=sites" sets and compared as strings: a set equality, not a frozen magnitude.
            static string Render(Dictionary<string, int> d) => string.Join("; ", d.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value));

            var shared = Render(Census(m => LoopbackTrustIl.Is(m, typeof(SqlTriageAuth), nameof(SqlTriageAuth.SignOutEverySchemeAsync)), "SignOutEverySchemeAsync"));
            Assert.True(shared == "SqlTriageAuth::MapAuthEndpoints=1",
                "I1: POST /auth/logout (in MapAuthEndpoints) must call SqlTriageAuth.SignOutEverySchemeAsync exactly once, and nothing else is classified to; found: [" + shared + "]");

            var clear = Render(Census(m => LoopbackTrustIl.Is(m, typeof(LocalAdministratorProof), nameof(LocalAdministratorProof.ClearIfCarriedAsync)), "ClearIfCarriedAsync"));
            Assert.True(clear == "SqlTriageAuth::CompleteWindowsSignIn=1",
                "I2: CompleteWindowsSignIn must call LocalAdministratorProof.ClearIfCarriedAsync exactly once (when it does not mint); found: [" + clear + "]");
        }
    }
}
