/* In the name of God, the Merciful, the Compassionate */

using System;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Marks a ROUTABLE page that renders a password input, directly or through a child component (such as
    /// <c>AdminGuard</c>'s recovery form). INV-8f (widened by Adrian's SA-07 answer, "Refuse those pages over LAN
    /// http", and on 2026-10-14 "it follows RequireHttpsFromOtherMachines"): a marked page, for a browser-hosted
    /// network caller on plain HTTP, is refused while the setting is on and shown under a not-encrypted warning while it
    /// is off (<see cref="SecretEntryPolicy.Decide(bool, bool, bool, bool, bool)"/>). The marks are not a
    /// list anybody maintains by hand: <c>SecretInputPageCensusTests</c> derives, from each profile's IL, the set
    /// of routable pages that reach a password input and fails unless it equals the set carrying this attribute
    /// (both directions). <c>SecretInputPageTripwireTests</c> is a character TRIPWIRE beside it, not the guard.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public sealed class CarriesSecretInputAttribute : Attribute
    {
    }

    /// <summary>What <c>SecretEntryGate</c> does with a routed page (<see cref="SecretEntryPolicy.Decide(bool, bool, bool, bool, bool)"/>).</summary>
    public enum SecretEntryDecision
    {
        /// <summary>Render the page.</summary>
        Render,
        /// <summary>Render the page with the not-encrypted warning ABOVE it (LAN http, setting off).</summary>
        RenderWithWarning,
        /// <summary>Render <c>SecretEntryRefused</c> instead of the page (LAN http, setting on).</summary>
        Refuse,
    }

    /// <summary>
    /// INV-8f (widened, as ruled by Adrian on 2026-10-14). A password typed into an app page travels over plain HTTP
    /// from the network ONLY when the operator left <c>RequireHttpsFromOtherMachines</c> off, and then never without a
    /// warning above the page. The ONE predicate, read at ONE place, <c>SecretEntryGate</c>, which <c>MainLayout</c>'s
    /// router <c>Found</c> template renders for every route (prerender AND every in-circuit navigation, which no
    /// request path check can see; SC-08). Built on <see cref="LocalPasswordTransport.Allowed"/>, the sign-in form's own
    /// predicate (the sign-in form itself is refused over LAN http whatever the setting says). RULE-6 SURFACE (32
    /// rows): not marked, or not browser hosted, or HTTPS, or loopback -> Render; else the setting on -> Refuse; else
    /// RenderWithWarning. Guards: <c>SecretEntryPolicyTests.Decide_matches_the_table</c>,
    /// <c>SecretEntryRefusalRenderTests</c>, <c>SecretInputPageCensusTests</c> (every password page is marked).
    /// </summary>
    public static class SecretEntryPolicy
    {
        /// <summary>Whether <paramref name="pageType"/> carries <see cref="CarriesSecretInputAttribute"/>. Null never does.</summary>
        public static bool IsMarked(Type? pageType)
            => pageType is not null && pageType.IsDefined(typeof(CarriesSecretInputAttribute), false);

        public static SecretEntryDecision Decide(bool marked, bool isBrowserHosted, bool loopback, bool isHttps, bool requireHttps)
        {
            if (!marked || !isBrowserHosted || LocalPasswordTransport.Allowed(isHttps, loopback)) return SecretEntryDecision.Render;
            return requireHttps ? SecretEntryDecision.Refuse : SecretEntryDecision.RenderWithWarning;
        }

        public static SecretEntryDecision Decide(Type? pageType, bool isBrowserHosted, bool loopback, bool isHttps, bool requireHttps)
            => Decide(IsMarked(pageType), isBrowserHosted, loopback, isHttps, requireHttps);
    }
}
