/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-LE, the text rule (lane bundle-lan-error-text, 2026-10-26) ────────────────────────────────────────────────
//
// SafeErrorText decides what a page, a toast or task history may show for a handled failure. These facts pin the rule:
// a FixHint first for every caller; else the (SAS-redacted) message for a full-text caller (the desktop window, or a
// browser caller whose Windows sign-in proved local administrator); else the house sentence carrying a log reference
// that the log line also carries. The exception OBJECT never reaches the logger (INV-U6-3), only its redacted text.
//
// ToastService (reshaped at the merge with lane toast-broadcast-to-every-circuit, 2026-10-27): a toast reaches only its
// own circuit, so failure text shows in full only in the desktop window's circuit; an ENGINE toast is logged once by
// ToastBroadcast and composed by each receiving circuit for its own host. Text written to a PROCESS-SHARED store never
// carries full text, whoever wrote it and whenever (lane bundle-operator-error-text M5 deleted the toast overload of
// ForSharedStore and the one-way browser mark it read; SharedStoreBeforeMarkTests pins the rows X1-X3).

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Authentication;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class SafeErrorTextTests : IDisposable
    {
        private const string Canary = "SECRET-CANARY-lan-error-text";
        private const string FakeSig = "sig=abcDEF123%2Bzz";
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "_sqlt_safeerr_" + Guid.NewGuid().ToString("N"));

        public SafeErrorTextTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        internal static AppUserState State(HostEnvironmentInfo host, string dir, bool loopbackTrusted = false)
        {
            var rbac = new RbacService(NullLogger<RbacService>.Instance,
                Path.Combine(dir, "rbac-config.json"), Path.Combine(dir, "rbac-users.json"));
            var state = new AppUserState(host, rbac, new ServiceCollection().BuildServiceProvider(), NullLogger<AppUserState>.Instance);
            if (loopbackTrusted)
                typeof(AppUserState).GetProperty(nameof(AppUserState.IsLoopbackTrusted))!.SetValue(state, true);
            return state;
        }

        [Fact]
        public void Who_reads_full_text_is_the_desktop_or_a_proved_administrator_and_nobody_else()
        {
            SafeErrorText.ShowsFullText(null).Should().BeFalse("no caller state fails closed");
            SafeErrorText.ShowsFullText(State(HostEnvironmentInfo.Desktop, _dir)).Should().BeTrue("the desktop window");
            SafeErrorText.ShowsFullText(State(HostEnvironmentInfo.HeadlessService, _dir)).Should().BeFalse("a LAN browser caller");
            SafeErrorText.ShowsFullText(State(HostEnvironmentInfo.DesktopServerMode, _dir)).Should().BeFalse("a LAN caller of the desktop's server mode");
            SafeErrorText.ShowsFullText(State(HostEnvironmentInfo.HeadlessService, _dir, loopbackTrusted: true)).Should().BeTrue(
                "a browser caller whose Windows sign-in proved local administrator (INV-8h)");
        }

        [Fact]
        public void A_lan_caller_gets_the_house_sentence_and_the_log_gets_the_text_under_the_same_reference()
        {
            var log = new SqldbaUploadTestKit.RecordingLogger<SafeErrorTextTests>();
            var ex = new InvalidOperationException(Canary + " " + FakeSig);

            var text = SafeErrorText.For(ex, State(HostEnvironmentInfo.HeadlessService, _dir), log, out var reference);

            text.Should().Be(string.Format(SafeErrorText.HouseSentenceFormat, reference));
            text.Should().NotContain(Canary);
            reference.Should().MatchRegex("^[0-9a-f]{8}$");
            log.Entries.Should().ContainSingle();
            var entry = log.Entries.Single();
            entry.Exception.Should().BeNull("the exception OBJECT is never handed to ILogger (its message can carry a SAS URI)");
            entry.Message.Should().Contain(reference).And.Contain(Canary).And.Contain("sig=REDACTED").And.NotContain("abcDEF123");
        }

        [Fact]
        public void The_desktop_gets_the_redacted_message()
        {
            var text = SafeErrorText.For(new InvalidOperationException(Canary + " " + FakeSig), State(HostEnvironmentInfo.Desktop, _dir), null);
            text.Should().Contain(Canary).And.Contain("sig=REDACTED").And.NotContain("abcDEF123");
        }

        [Fact]
        public void A_known_connection_failure_gets_its_FixHint_for_every_caller()
        {
            var ex = new AuthenticationException(Canary);
            var hint = FixHints.For(ex, FixContext.ConnectionTest)!;
            hint.Should().NotBeNull();
            foreach (var host in new[] { HostEnvironmentInfo.Desktop, HostEnvironmentInfo.HeadlessService })
            {
                var text = SafeErrorText.For(ex, State(host, _dir), null, FixContext.ConnectionTest);
                text.Should().Be(hint.WhatHappened + " " + hint.TheFix);
                text.Should().NotContain(Canary);
            }
        }

        [Fact]
        public void The_callers_own_batch_error_shows_its_number_and_message_and_a_connection_failure_does_not()
        {
            var own = SqlExceptionTestFactory.Create(208, errorClass: 16, state: 1, lineNumber: 1, server: "srv", message: "Invalid object name 'dbo.typo'.");
            SafeErrorText.ForOwnQuery(own, State(HostEnvironmentInfo.HeadlessService, _dir), null)
                .Should().Be("SQL error 208: Invalid object name 'dbo.typo'.");

            var severe = SqlExceptionTestFactory.Create(823, errorClass: 24, state: 1, lineNumber: 1, server: "srv", message: Canary);
            SafeErrorText.ForOwnQuery(severe, State(HostEnvironmentInfo.HeadlessService, _dir), null)
                .Should().NotContain(Canary, "class 17 and above is not the caller's own mistake");

            var login = SqlExceptionTestFactory.Create(18456, errorClass: 14, state: 1, lineNumber: 0, server: "srv", message: Canary);
            SafeErrorText.ForOwnQuery(login, State(HostEnvironmentInfo.HeadlessService, _dir), null)
                .Should().NotContain(Canary, "a login failure is a connection failure: it gets its FixHint");
        }

        [Fact]
        public void Stored_text_is_capped_redacted_and_shown_in_full_only_to_a_full_text_caller()
        {
            var stored = SafeErrorText.ToStore(new string('x', 5000) + FakeSig)!;
            stored.Length.Should().BeLessOrEqualTo(SafeErrorText.StoredMaxChars);
            SafeErrorText.ToStore("upload failed " + FakeSig).Should().Contain("sig=REDACTED").And.NotContain("abcDEF123");

            SafeErrorText.ForStored(Canary, State(HostEnvironmentInfo.Desktop, _dir), SafeErrorText.RunPhrase("42")).Should().Be(Canary);
            SafeErrorText.ForStored(Canary, State(HostEnvironmentInfo.HeadlessService, _dir), SafeErrorText.RunPhrase("42"))
                .Should().Be("That did not work. The SQLTriage log has the details under run 42.");
            SafeErrorText.ForStored(null, State(HostEnvironmentInfo.HeadlessService, _dir), SafeErrorText.RunPhrase("42")).Should().BeEmpty();
        }
    }

    [PinsNoProductNumber("pins no number: one of its facts reads product IL (R2-5) and asserts a PRESENCE only (the one ShowEngineToast "
        + "call in DispatchAndSurfaceAsync passes the constant true); the ShowLoggedError fact counts log lines of one call.")]
    public sealed class ToastFailureTextTests
    {
        private const string Canary = "SECRET-CANARY-toast";

        private static string? Shown(ToastService toast, Action<ToastService> raise)
        {
            string? message = null;
            toast.OnShow += n => message = n.Title + " | " + n.Message;
            raise(toast);
            return message;
        }

        private static ToastService Circuit(HostEnvironmentInfo host, ToastBroadcast? bus = null)
            => new(bus ?? new ToastBroadcast(), host: host);

        [Fact]
        public void A_desktop_circuits_toast_service_shows_the_message()
            => Shown(Circuit(HostEnvironmentInfo.Desktop), t => t.ShowError("Export failed", new IOException(Canary)))
                .Should().Contain(Canary);

        [Fact]
        public void A_browser_hosted_or_unknown_toast_service_never_shows_the_message()
        {
            foreach (var toast in new[] { Circuit(HostEnvironmentInfo.HeadlessService), Circuit(HostEnvironmentInfo.DesktopServerMode), new ToastService() })
            {
                var shown = Shown(toast, t => t.ShowError("Export failed", new IOException(Canary), context: "On srv1"));
                shown.Should().NotBeNull().And.NotContain(Canary).And.Contain("On srv1: That did not work.");
                Shown(toast, t => t.ShowWarning("Not added", new IOException(Canary))).Should().NotContain(Canary);
                Shown(toast, t => t.ShowErrorDetail("Alert delivery failed", "Webhook: HTTP 500: " + Canary, suffix: "Community line."))
                    .Should().NotContain(Canary).And.EndWith("Community line.");
            }
        }

        [Fact]
        public void A_toast_names_the_FixHint_for_a_known_connection_failure()
        {
            var hint = FixHints.For(new AuthenticationException(Canary), FixContext.ConnectionTest)!;
            Shown(Circuit(HostEnvironmentInfo.HeadlessService),
                    t => t.ShowError("Quick Check failed", new AuthenticationException(Canary), ctx: FixContext.ConnectionTest))
                .Should().Contain(hint.WhatHappened).And.NotContain(Canary);
        }

        [Fact]
        public void A_process_shared_store_gets_the_process_rule_not_the_callers()
        {
            // R2-4: QuickCheckStateService and ReportBundleService are read by every circuit, so what a component writes
            // there never carries full text, whoever caused the failure: the desktop circuit included, before or after
            // server mode starts (lane bundle-operator-error-text M5, row X1; the toast overload that read the desktop
            // flag is deleted, so a component calls the one overload every store uses).
            var ex = new IOException(Canary);
            SafeErrorText.ForSharedStore(ex, (Microsoft.Extensions.Logging.ILogger?)null).Should().NotContain(Canary).And.StartWith("That did not work.");
        }

        [Fact]
        public void ShowLoggedError_composes_under_the_callers_reference_and_writes_no_log_line()
        {
            // C6 (lane bundle-operator-error-text M1): a catch composes ONCE with an out-reference overload (one log line)
            // and hands the exception and that reference to the toast; the toast composes for its own circuit and logs
            // nothing, so the page, the journal and the toast name one reference.
            // Read by reflection so this class compiles on the lane's base, where the members do not exist (RED there).
            var logged = typeof(ToastService).GetMethod("ShowLoggedError");
            var warned = typeof(ToastService).GetMethod("ShowLoggedWarning");
            logged.Should().NotBeNull("ToastService.ShowLoggedError is the one shared member a catch toasts through (C6)");
            warned.Should().NotBeNull("ToastService.ShowLoggedWarning, its warning twin");
            var log = new SqldbaUploadTestKit.RecordingLogger<SafeErrorTextTests>();
            var ex = new IOException(Canary);
            var text = SafeErrorText.ForResult(ex, log, out var reference);
            text.Should().Be(string.Format(SafeErrorText.HouseSentenceFormat, reference));
            foreach (var host in new[] { HostEnvironmentInfo.HeadlessService, HostEnvironmentInfo.Desktop })
            {
                var toast = new ToastService(new ToastBroadcast(), host: host);
                var shown = Shown(toast, t => logged!.Invoke(t, new object?[] { "Maintenance", ex, reference, "Deployment failed", FixContext.CheckRun, null, 5000 }));
                shown.Should().StartWith("Maintenance | Deployment failed: ");
                if (host.IsBrowserHosted) shown.Should().Contain(reference).And.NotContain(Canary);
                else shown.Should().Contain(Canary);
                Shown(toast, t => warned!.Invoke(t, new object?[] { "Maintenance", ex, reference, null, FixContext.CheckRun, null, 4000 })).Should().NotBeNull();
            }
            log.Entries.Should().ContainSingle("the catch's own compose is the one log line; ShowLoggedError/ShowLoggedWarning log nothing");
        }

        [Fact]
        public void An_engine_failure_toast_is_logged_once_and_composed_by_each_receiving_circuit_for_its_own_host()
        {
            // INV-LE x INV-T2 (merge of the two lanes): ToastBroadcast carries the RAW failure; the desktop circuit shows
            // the message, a LAN circuit the house sentence, and a direct subscriber to the bus gets the safe text.
            var bus = new ToastBroadcast();
            var desktop = Circuit(HostEnvironmentInfo.Desktop, bus);
            var lan = Circuit(HostEnvironmentInfo.DesktopServerMode, bus);
            string? onDesktop = null, onLan = null, raw = null;
            desktop.OnShow += n => onDesktop = n.Message;
            lan.OnShow += n => onLan = n.Message;
            bus.OnShow += n => raw = n.Message;

            bus.ShowError("Scheduled report", new IOException(Canary), context: "Failed on srv1", duration: 6000);
            onDesktop.Should().NotBeNull().And.StartWith("Failed on srv1: ").And.Contain(Canary);
            onLan.Should().NotBeNull().And.NotContain(Canary).And.StartWith("Failed on srv1: That did not work.");
            raw.Should().Be(onLan, "the raw payload's Message is the safe text, under the one reference the log line names");

            bus.ShowErrorDetail("Alert delivery failed", "Webhook: HTTP 500: " + Canary, suffix: "Community line.");
            onDesktop.Should().Contain(Canary).And.EndWith("Community line.");
            onLan.Should().NotContain(Canary).And.EndWith("Community line.");
            raw.Should().NotContain(Canary);

            // A receiving circuit's copy never carries the raw failure on to its container.
            ToastNotification? copy = null;
            lan.OnShow += n => copy = n;
            bus.ShowError("Scheduled assessment", new IOException(Canary));
            copy.Should().NotBeNull();
            copy!.Failure.Should().BeNull();
        }

        // ── R2-5 (fix round 2): the two toast wiring legs, read from the product's IL ──────────────────────────────

        private static System.Collections.Generic.List<(MethodBase Called, int Index, System.Collections.Generic.List<I1ConfigStoreAnalyzer.Instr> Code)> CallsIn(MethodBase m)
        {
            var list = new System.Collections.Generic.List<(MethodBase, int, System.Collections.Generic.List<I1ConfigStoreAnalyzer.Instr>)>();
            var il = I1ConfigStoreAnalyzer.IlOf(m);
            if (il == null) return list;
            var code = I1ConfigStoreAnalyzer.Decode(il);
            for (var i = 0; i < code.Count; i++)
                if (code[i].Op == System.Reflection.Emit.OpCodes.Call || code[i].Op == System.Reflection.Emit.OpCodes.Callvirt)
                    if (I1ConfigStoreAnalyzer.Resolve(m.Module, code[i].Token, m) is { } c) list.Add((c, i, code));
            return list;
        }

        [Fact]
        public void The_alert_delivery_toast_is_raised_as_remote_failure_text()
        {
            // AlertEvaluationService.DispatchAndSurfaceAsync raises the delivery-failure toast through ShowEngineToast with
            // remoteFailureText: true (its last argument), so a channel's detail follows the toast rule (gate G6).
            var outer = typeof(AlertEvaluationService).GetMethod("DispatchAndSurfaceAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            outer.Should().NotBeNull();
            var machine = outer!.GetCustomAttribute<System.Runtime.CompilerServices.AsyncStateMachineAttribute>()?.StateMachineType;
            var body = machine?.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) ?? (MethodBase)outer;
            var sites = CallsIn(body).Where(c => c.Called.DeclaringType == typeof(AlertEvaluationService) && c.Called.Name == "ShowEngineToast").ToList();
            sites.Should().ContainSingle("the delivery-failure toast is the one ShowEngineToast call in DispatchAndSurfaceAsync");
            var (called, index, code) = sites[0];
            called.GetParameters().Last().Name.Should().Be("remoteFailureText");
            code[index - 1].Op.Should().Be(System.Reflection.Emit.OpCodes.Ldc_I4_1, "remoteFailureText must be the constant true");
        }
    }
}
