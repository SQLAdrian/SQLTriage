/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Licensing;
using Xunit;
using static SQLTriage.Tests.SqldbaUploadTestKit;

namespace SQLTriage.Tests;

/// <summary>
/// The Settings page's WIRING of the SQLDBA.ORG panel's Review button (lane service-first-U6, re-gate 2, R2-04; E13
/// change 4). The panel's own render is SettingsSqldbaDefaultRenderTests.A_stale_consent_shows_the_reason_and_Review.
/// It reads the compiled page's IL to find the handler, so it is its own class: it pins no number (a presence of the one
/// binding and a boolean after running it), and its [PinsNoProductNumber] mark (read by ProductCountGuardCensusTests) says so. Deliberately NOT
/// under Gated\: both profiles. Every token here is synthetic.
/// </summary>
// Decodes the compiled Settings page (lane service-first-U6, re-gate 2, R2-04) for the delegate bound to
// SqldbaDefaultPanel.OnReview, then RUNS it on a page and asserts the consent window is open. The binding is
// asserted PRESENT once (ContainSingle) and the outcome is a boolean. Deliberately NOT under Gated\.
[PinsNoProductNumber("pins no number: asserts that one handler is PRESENT for SqldbaDefaultPanel.OnReview in the compiled "
    + "Settings page and that running it opens the consent window (a boolean). Nothing frozen, nothing to invalidate.")]
public sealed class SettingsSqldbaReviewWiringTests
{
    [Fact]
    public void Review_on_the_panel_opens_the_consent_window()
    {
        // Re-gate 2, R2-04 (E13 change 4). The panel's own render is A_stale_consent_shows_the_reason_and_Review; this is
        // the page's WIRING of it. The page is not rendered, so the handler Settings binds to SqldbaDefaultPanel.OnReview
        // is found by STRUCTURE in the compiled page: the one delegate (ldftn) built between the "OnReview" parameter name
        // (ldstr) and the AddComponentParameter/AddAttribute call that passes it, in any method of the page or its nested
        // compiler types. That handler is then RUN on a page in the paused state, and the window must be open after it.
        var bound = new List<MethodInfo>();
        foreach (var type in SelfAndNested(typeof(SQLTriage.Pages.Settings)))
        foreach (var m in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (m.GetMethodBody()?.GetILAsByteArray() is not { } il) continue;
            var ins = SessionSafetyAnalyzer.Decode(il);
            for (int i = 0; i < ins.Count; i++)
            {
                if (ins[i].Op != OpCodes.Ldstr || m.Module.ResolveString(ins[i].Token) != nameof(SqldbaDefaultPanel.OnReview)) continue;
                for (int j = i + 1; j < ins.Count; j++)
                {
                    if (ins[j].Op == OpCodes.Ldftn && SessionSafetyAnalyzer.Resolve(m.Module, ins[j].Token, m) is MethodInfo target)
                        bound.Add(target);
                    if ((ins[j].Op == OpCodes.Call || ins[j].Op == OpCodes.Callvirt)
                        && SessionSafetyAnalyzer.Resolve(m.Module, ins[j].Token, m)?.Name is "AddComponentParameter" or "AddAttribute")
                        break;
                }
            }
        }
        var handler = bound.Should().ContainSingle("Settings binds SqldbaDefaultPanel.OnReview once, to one handler").Subject;

        var blob = MarkerService(Bundle(FullTierState.Available, PaidToken), consent: SqldbaDefaultUpload.CommunityContainer);
        blob.SqldbaConsentStale.Should().BeTrue("specimen: paused, so the panel shows Review");
        var page = new SQLTriage.Pages.Settings();
        Set(page, "BlobExport", blob);
        Set(page, "_azureAuthMode", SqldbaDefaultUpload.AuthModeMarker);
        Set(page, "_showSqldbaConsent", false);
        SuppressRender(page);

        // An instance handler on the page runs on the page; a capture-free lambda runs on its compiler cache instance.
        var receiver = handler.IsStatic ? null
            : handler.DeclaringType == typeof(SQLTriage.Pages.Settings) ? page
            : handler.DeclaringType!.GetField("<>9", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
        handler.Invoke(receiver, handler.GetParameters().Length == 0 ? null : new object?[handler.GetParameters().Length]);

        ((bool)Get(page, "_showSqldbaConsent")!).Should().BeTrue("Review opens the consent window");
    }

    private static IEnumerable<Type> SelfAndNested(Type t) =>
        new[] { t }.Concat(t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(SelfAndNested));
}
