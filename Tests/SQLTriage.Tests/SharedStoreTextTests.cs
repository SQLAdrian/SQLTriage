/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-RA stage 2 (lane handled-exception-text-in-results-and-api, 2026-10-27) ──────────────────────────────────────
// Pins three stage-2 rules:
//   1. SafeErrorText.ForSharedStore(ex, log), the P2 composer for values a singleton service writes outside any circuit,
//      NEVER carries full text (fix round 1, gate1 G1-F3): the process-wide desktop flag that let a desktop-only process
//      store full text is deleted, because the same singleton is later handed to the browser container and text written
//      before that hand-over reached a LAN caller. The FixHint or the house sentence, as ForResult; the full text is in
//      the log under the reference.
//   2. Ruling 4 kept the type prefix of an alert-evaluation failure reason ("SqlException: " + text, because
//      EvalFailureReasonReadableTests pins the type as that lane's contract). SafeErrorText.IsComposed now accepts
//      "{TypeName}Exception: " + an exact closed-set member, so the audit page no longer masks those new, safe rows.
//   3. Container-rule toasts at the F8 / RG-2 component readers: the toast that shows failure text a service handed
//      back (FullAudit's PDF export, ServerConfiguration's test notification) goes through ShowErrorDetail or the
//      exception overload, never the one-string ShowError, read from the component's IL.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class SharedStoreTextTests
    {
        private readonly ITestOutputHelper _out;
        public SharedStoreTextTests(ITestOutputHelper output) => _out = output;

        // Neutral wording on purpose: no FixHint may match it, so the composer's answer is the house sentence.
        private const string Secret = @"The file C:\ProgramData\SQLTriage\secret-folder\key.bin is in an unexpected state";

        [Fact]
        public void A_shared_store_never_carries_full_text_even_when_only_a_desktop_toast_exists()
        {
            // gate1 G1-F3: before fix round 1 a desktop toast with no browser host let this text be the full message, and
            // the singleton holding it was later handed to the browser container. A desktop toast changes nothing now.
            _ = new ToastService(new ToastBroadcast(), host: HostEnvironmentInfo.Desktop);

            var text = SafeErrorText.ForSharedStore(new InvalidOperationException(Secret), (ILogger?)null);
            _out.WriteLine(text);
            text.Should().NotContain("secret-folder");
            SafeErrorText.IsHouseSentence(text).Should().BeTrue("no FixHint matches, so the caller gets the house sentence: " + text);
        }

        [Fact]
        public void A_typed_eval_failure_reason_is_a_closed_set_member_and_raw_text_behind_a_type_is_not()
        {
            var reason = AlertEvaluationService.DescribeEvaluationFailure(new InvalidOperationException(Secret));
            _out.WriteLine(reason);
            reason.Should().StartWith("InvalidOperationException: ");
            SafeErrorText.IsComposed(reason).Should().BeTrue("type name + house sentence is user-independent text");

            var house = string.Format(SafeErrorText.HouseSentenceFormat, "0123abcd");
            SafeErrorText.IsComposed("SqlException: " + house).Should().BeTrue();
            SafeErrorText.IsComposed("SqlException: " + Secret).Should().BeFalse("raw text behind a type name is still raw");
            SafeErrorText.IsComposed("Not an exception: " + house).Should().BeFalse("the prefix must be one identifier");
            // gate1 G1-F4: 10 or more identifier characters, so the length guard passes and only the "ends in Exception"
            // test can refuse it (the old "SqlError: " case was refused by the length guard alone, which left S2-M12 green).
            SafeErrorText.IsComposed("ServerReplyText: " + house).Should().BeFalse("the prefix must name an exception type");
            SafeErrorText.IsComposed("Exception: " + house).Should().BeTrue(
                "a bare System.Exception's type name is still a type name (gate1 G1-F4's tightening of the length guard)");

            var details = new Dictionary<string, string> { ["Category"] = AlertEvaluationService.EvalFailureAuditCategory, ["Reason"] = reason };
            SafeErrorText.ForStoredAuditDetail("Reason", reason, details, null).Should().Be(reason,
                "a new, safe alert-evaluation row is shown as written, not masked");
            var old = new Dictionary<string, string> { ["Category"] = AlertEvaluationService.EvalFailureAuditCategory, ["Reason"] = "SqlException: " + Secret };
            SafeErrorText.ForStoredAuditDetail("Reason", old["Reason"], old, null).Should().Be(SafeErrorText.AuditStoredSentence,
                "an old row's raw text is still masked for a caller without full-text rights");
        }

        [Theory]
        [InlineData("FullAudit", "PDF export failed")]
        [InlineData("ServerConfiguration", "Test notification refused")]
        public void A_component_toast_of_service_failure_text_uses_the_container_rule(string page, string title)
        {
            // Build round 2: this fact reads PRODUCT IL, so it asks which build produced it first (ProductCountGuardCensusTests).
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
                typeof(SafeErrorText).Assembly, _out, "the toast calls in " + page + " that carry '" + title
                + "' are read off the built product's IL (a set: every one goes through the container rule; a presence: at least one)");
            var type =I1ConfigStoreAnalyzer.TypesOf(typeof(SafeErrorText).Assembly)
                .Where(t => t != null && t.Name == page && t.DeclaringType == null
                            && typeof(Microsoft.AspNetCore.Components.ComponentBase).IsAssignableFrom(t))
                .ToList();
            // COMMUNITY LEG ONLY (lane community-ci-red-five-census-tests): a page the community build Content-Removes
            // (ServerConfiguration) is absent there by design. Excused ONLY when no type matched AND the shared rule
            // SQLTriage.Tests.Build.CommunityCompiledOut resolves the bare name to exactly one compiled-out page (one
            // COMMUNITY-REMOVED line); any other count still fails. The full leg excuses nothing.
            if (type.Count == 0 && SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(page, _out))
                return;
            type.Should().ContainSingle($"the page {page} must exist exactly once");

            var calls = new List<(bool Safe, string What)>();
            var methodsWithTitle = 0;
            foreach (var t in ExceptionTextIl.WithNested(type[0]))
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var il = I1ConfigStoreAnalyzer.IlOf(m);
                    if (il is null) continue;
                    var code = I1ConfigStoreAnalyzer.Decode(il);
                    if (!code.Any(c => c.Op == OpCodes.Ldstr && StringAt(m, c.Token) == title)) continue;
                    methodsWithTitle++;
                    foreach (var c in code.Where(c => c.Op == OpCodes.Call || c.Op == OpCodes.Callvirt))
                    {
                        var called = I1ConfigStoreAnalyzer.Resolve(m.Module, c.Token, m);
                        if (called?.DeclaringType != typeof(ToastService)) continue;
                        // ShowLoggedError/ShowLoggedWarning (lane bundle-operator-error-text M1): the exception overload
                        // under a reference the catch already logged; it composes for the circuit, so it is the container rule.
                        if (called.Name is not ("ShowError" or "ShowWarning" or "ShowErrorDetail" or "ShowLoggedError" or "ShowLoggedWarning")) continue;
                        var safe = called.Name == "ShowErrorDetail"
                                   || called.GetParameters().Any(p => typeof(Exception).IsAssignableFrom(p.ParameterType));
                        calls.Add((safe, t.Name + "::" + m.Name + " -> " + called));
                    }
                }
            foreach (var c in calls) _out.WriteLine((c.Safe ? "" : "ONE-STRING ") + c.What);

            methodsWithTitle.Should().BeGreaterThan(0, $"{page} must still raise the '{title}' toast, or this test proves nothing");
            calls.Should().Contain(c => c.What.Contains("ShowErrorDetail"), $"'{title}' shows service failure text through ShowErrorDetail");
            calls.Where(c => !c.Safe).Select(c => c.What).Should().BeEmpty(
                "a toast is broadcast to every circuit, so failure text a service handed back goes through the container rule "
                + "(ShowErrorDetail or the exception overload), never the one-string ShowError. WHAT TO CHECK: the toast in "
                + page + " that carries '" + title + "'.");
        }

        private static string? StringAt(MethodBase m, int token)
        {
            try { return m.Module.ResolveString(token); } catch { return null; }
        }
    }
}
