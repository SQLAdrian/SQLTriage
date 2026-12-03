/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-RA, the text rule (lane handled-exception-text-in-results-and-api, 2026-10-27) ──────────────────────────────
//
// Text that is persisted, exported or served over HTTP is user-independent: SafeErrorText.ForResult (a FixHint, an
// authored refusal, else the house sentence; the whole text logged once under the reference). Old rows are never
// rewritten: their readers pass them through SafeErrorText.ForPersisted, an EXACT match against the closed set the
// DataExceptionTextCensusTests; this class pins the rule itself, the API mapper (over a real host), the audit page's
// old-row mask (Desktop vs HeadlessService; never BrowserHosted, TEST-ONLY by SC-15) and the component audit writes.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.PlanProbe;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    [PinsNoProductNumber("pins no number: its IL fact asserts that EVERY product call of CheckOutcome.Error's string overload passes two "
        + "literals (a universal, plus the PRESENCE of at least one such call); the rest are unit facts about strings.")]
    public sealed class ResultTextTests : IDisposable
    {
        private const string Canary = "SECRET-CANARY-result-text";
        private readonly ITestOutputHelper _out;
        private readonly LanErrorTextRig _rig = new();

        public ResultTextTests(ITestOutputHelper output) => _out = output;
        public void Dispose() => _rig.Dispose();

        private static string ReferenceOf(string houseSentence)
        {
            SafeErrorText.IsHouseSentence(houseSentence).Should().BeTrue("expected the house sentence, got: " + houseSentence);
            var at = SafeErrorText.HouseSentenceFormat.IndexOf("{0}", StringComparison.Ordinal);
            return houseSentence.Substring(at, 8);
        }

        // ── ForResult ────────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void ForResult_is_the_house_sentence_for_an_unknown_failure_and_logs_the_whole_text_under_its_reference()
        {
            var log = new ListLogger();
            var text = SafeErrorText.ForResult(new InvalidOperationException(Canary), log);
            text.Should().NotContain(Canary);
            var reference = ReferenceOf(text);
            log.Lines.Should().Contain(l => l.Contains(reference, StringComparison.Ordinal) && l.Contains(Canary, StringComparison.Ordinal),
                "the full text goes to the log once, under the reference the caller sees");
        }

        [Fact]
        public void ForResult_is_the_FixHint_sentence_when_one_is_known_whoever_asks()
        {
            var text = SafeErrorText.ForResult(new AuthenticationException(Canary), null);
            var hint = FixHints.For(new AuthenticationException(Canary), FixContext.CheckRun)!;
            text.Should().Be(hint.WhatHappened + " " + hint.TheFix);
            text.Should().NotContain(Canary);
        }

        // ── ForPersisted: an exact whitelist over a closed set ───────────────────────────────────────────────────

        [Fact]
        public void ForPersisted_passes_every_member_of_the_closed_set_unchanged()
        {
            var house = SafeErrorText.ForResult(new InvalidOperationException(Canary), null);
            var hint = FixHints.For(new AuthenticationException(Canary), FixContext.ConnectionTest)!;
            var members = new[]
            {
                house,
                CheckOutcome.ErrorPrefix + house,
                hint.WhatHappened + " " + hint.TheFix,
                CheckOutcome.IntegrityErrorText,
                CheckOutcome.IntegrityMessageText,
                PlanCacheReader.TimeoutSentence,
                CheckOutcome.ErrorPrefix + PlanCacheReader.TimeoutSentence,
            };
            foreach (var m in members)
                SafeErrorText.ForPersisted(m, SafeErrorText.CheckPhrase("CHK1")).Should().Be(m, "a composed sentence passes unchanged");
        }

        [Theory]
        [InlineData("A network-related or instance-specific error occurred while establishing a connection to SQL Server.")]
        [InlineData("Login failed for user 'sa'. " + Canary)]
        [InlineData("That did not work. The SQLTriage log has the details under reference 1234567.")]      // 7 hex
        [InlineData("That did not work. The SQLTriage log has the details under reference 1234ABCD.")]     // upper case
        [InlineData("That did not work. The SQLTriage log has the details under reference 1234abcd. " + Canary)]
        [InlineData(Canary + " That did not work. The SQLTriage log has the details under reference 1234abcd.")]
        [InlineData("Error: " + Canary)]
        public void ForPersisted_replaces_anything_else_with_the_stored_sentence(string stored)
        {
            var shown = SafeErrorText.ForPersisted(stored, SafeErrorText.CheckPhrase("CHK1"));
            shown.Should().Be("That did not work. The SQLTriage log has the details under check CHK1.");
        }

        [Fact]
        public void ForPersisted_keeps_null_and_empty()
        {
            SafeErrorText.ForPersisted(null, "check X").Should().BeNull();
            SafeErrorText.ForPersisted("", "check X").Should().Be("");
            SafeErrorText.ForExportMessage("3 rows found", null, "check X").Should().Be("3 rows found", "a row that did not error keeps its own message");
            SafeErrorText.ForExportMessage("Error: " + Canary, Canary, "check X").Should().NotContain(Canary);
        }

        [Fact]
        public void The_timeout_sentence_names_the_command_timeout()
            => PlanCacheReader.TimeoutSentence.Should().Contain(PlanCacheReader.CommandTimeoutSeconds + " s");

        // ── CheckOutcome.Error ───────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void CheckOutcome_Error_writes_the_same_safe_text_to_both_fields_and_logs_the_whole_text()
        {
            var log = new ListLogger();
            var r = new CheckResult { CheckId = "CHK-RA-1" };
            CheckOutcome.Error(r, new InvalidOperationException(Canary), log);

            r.Passed.Should().BeFalse();
            r.ErrorMessage.Should().NotContain(Canary);
            r.Message.Should().Be(CheckOutcome.ErrorPrefix + r.ErrorMessage);
            var reference = ReferenceOf(r.ErrorMessage!);
            log.Lines.Should().Contain(l => l.Contains(reference, StringComparison.Ordinal) && l.Contains(Canary, StringComparison.Ordinal)
                                            && l.Contains("check CHK-RA-1", StringComparison.Ordinal),
                "the log line carries the reference, the whole text and the check id (the stored sentence's phrase)");
            SafeErrorText.IsComposed(r.ErrorMessage).Should().BeTrue();
            SafeErrorText.IsComposed(r.Message).Should().BeTrue();
        }

        /// <summary>The string overload is fed LITERALS only, read from the product's IL (so ForPersisted's closed set is closed).</summary>
        [Fact]
        public void Every_product_call_of_the_string_overload_passes_two_literals()
        {
            var overload = typeof(CheckOutcome).GetMethod(nameof(CheckOutcome.Error), new[] { typeof(CheckResult), typeof(string), typeof(string) })!;
            overload.Should().NotBeNull();
            var calls = new List<string>();
            var offenders = new List<string>();
            foreach (var t in I1ConfigStoreAnalyzer.TypesOf(typeof(CheckOutcome).Assembly).Where(t => t != null))
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var il = I1ConfigStoreAnalyzer.IlOf(m);
                    if (il == null || il.Length == 0) continue;
                    var code = I1ConfigStoreAnalyzer.Decode(il);
                    for (var i = 0; i < code.Count; i++)
                    {
                        if (code[i].Op != OpCodes.Call) continue;
                        if (I1ConfigStoreAnalyzer.Resolve(m.Module, code[i].Token, m) is not MethodInfo c || c != overload) continue;
                        var key = (m.DeclaringType?.FullName ?? "?") + "." + m.Name;
                        calls.Add(key);
                        var literals = i >= 2 && code[i - 1].Op == OpCodes.Ldstr && code[i - 2].Op == OpCodes.Ldstr;
                        var inCorrupted = m.DeclaringType == typeof(CheckOutcome) && m.Name == nameof(CheckOutcome.Corrupted)
                                          && i >= 2 && code[i - 1].Op == OpCodes.Ldstr && code[i - 2].Op == OpCodes.Ldstr;
                        if (!literals && !inCorrupted) offenders.Add(key);
                    }
                }
            foreach (var c in calls) _out.WriteLine("string-overload call: " + c);
            calls.Should().NotBeEmpty("the plan-cache timeout and the integrity block use the string overload");
            offenders.Should().BeEmpty("CheckOutcome.Error(CheckResult, string, string) must be fed constants only; text from an "
                + "exception goes through CheckOutcome.Error(CheckResult, Exception, ILogger?): " + string.Join(" | ", offenders));
        }

        // ── The API mapper, over a real host ─────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task The_results_API_serves_an_old_raw_row_as_the_stored_sentence_and_a_new_row_unchanged()
        {
            await using var host = await ApiSurfaceHost.StartAsync();
            var exec = host.Service<CheckExecutionService>();
            var field = typeof(CheckExecutionService).GetField("_resultsByInstance", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var map = (ConcurrentDictionary<string, List<CheckResult>>)field.GetValue(exec)!;
            var house = SafeErrorText.ForResult(new InvalidOperationException("new row"), null);
            map["SRV-RA"] = new List<CheckResult>
            {
                new() { CheckId = "OLD-RAW", CheckName = "old", InstanceName = "SRV-RA", ErrorMessage = "Login failed for user 'x'. " + Canary, Message = "Error: " + Canary },
                new() { CheckId = "NEW-SAFE", CheckName = "new", InstanceName = "SRV-RA", ErrorMessage = house, Message = CheckOutcome.ErrorPrefix + house },
            };

            using var client = ApiSurfaceHost.Client(host.LoopbackBase);
            var body = await client.GetStringAsync("/api/v1/checks/results/SRV-RA");
            _out.WriteLine(body);
            body.Should().NotContain(Canary, "the API never serves an old row's driver text");
            using var doc = JsonDocument.Parse(body);
            var rows = doc.RootElement.GetProperty("results").EnumerateArray()
                .ToDictionary(e => e.GetProperty("checkId").GetString()!, e => e.GetProperty("errorMessage").GetString());
            rows["OLD-RAW"].Should().Be("That did not work. The SQLTriage log has the details under check OLD-RAW.");
            rows["NEW-SAFE"].Should().Be(house);
        }

        // ── The audit page's old-row mask (Adrian Q2 ruled A (risk accepted) 2026-10-27) ─────────────────────────────────────────────────

        private string RenderAuditRow(HostEnvironmentInfo host, AuditLogEntry entry)
        {
            using var provider = _rig.Provider(host);
            using var scope = provider.CreateScope();
            var state = scope.ServiceProvider.GetRequiredService<AppUserState>();
            if (host.IsBrowserHosted) state.SetRole("admin");
            var page = LanErrorTextRig.Create<SQLTriage.Pages.AuditLogViewer>(scope.ServiceProvider);
            LanErrorTextRig.SetField(page, "_loading", false);
            LanErrorTextRig.SetField(page, "_pagedEntries", new List<AuditLogEntry> { entry });
            LanErrorTextRig.SetField(page, "_filteredEntries", new List<AuditLogEntry> { entry });
            LanErrorTextRig.SetField(page, "_expandedEntries", new HashSet<AuditLogEntry> { entry });
            return LanErrorTextRig.Build(page).Text;
        }

        private static AuditLogEntry OldRawRow() => new()
        {
            EventType = AuditEventType.ExportOperation,
            Severity = AuditSeverity.Error,
            Message = "PDF export 'FullAudit' failed: " + Canary,
            Details = new Dictionary<string, string> { ["ExportType"] = "PDF", ["TargetName"] = "FullAudit", ["Success"] = "False", ["Error"] = Canary },
        };

        [Fact]
        public void The_desktop_window_reads_an_old_audit_rows_error()
        {
            var text = RenderAuditRow(HostEnvironmentInfo.Desktop, OldRawRow());
            text.Should().Contain("PDF export 'FullAudit' failed", "the row rendered");
            text.Should().Contain(Canary);
        }

        [Fact]
        public void A_lan_caller_reads_an_old_audit_row_with_its_error_masked_in_the_message_and_the_details()
        {
            var text = RenderAuditRow(HostEnvironmentInfo.HeadlessService, OldRawRow());
            _out.WriteLine(text);
            text.Should().Contain("PDF export 'FullAudit' failed", "the row rendered, so the absence below means something");
            text.Should().NotContain(Canary, "neither the Message sentence nor Details[\"Error\"] may show an old row's raw text");
            text.Should().Contain(SafeErrorText.AuditStoredSentence);
        }

        [Fact]
        public void A_lan_caller_reads_a_new_audit_rows_safe_error_unchanged()
        {
            var house = SafeErrorText.ForResult(new InvalidOperationException(Canary), null);
            var entry = OldRawRow();
            entry.Message = "PDF export 'FullAudit' failed: " + house;
            entry.Details["Error"] = house;
            var text = RenderAuditRow(HostEnvironmentInfo.HeadlessService, entry);
            text.Should().Contain(house);
            text.Should().NotContain(SafeErrorText.AuditStoredSentence);
        }

        /// <summary>
        /// Ruling R6: the mask is by FIELD. An old HMAC-key replacement row (AuditLogService.LogHmacKeyReplaced) stored
        /// "{Type}: " + the exception's message in Details["Reason"] and never in the Message, so a LAN caller reads the
        /// Reason masked and the Message whole; the desktop window reads both as stored.
        /// </summary>
        private static AuditLogEntry OldHmacKeyRow() => new()
        {
            EventType = AuditEventType.HmacKeyReplacedUnreadable,
            Severity = AuditSeverity.Critical,
            Message = "Audit HMAC signing key REPLACED: the existing key file could not be unwrapped under the current identity.",
            Details = new Dictionary<string, string>
            {
                ["KeyPath"] = "audit.key",
                [AuditLogService.HmacKeyReplacedRowMarker] = "64",
                ["PreservedPath"] = "audit.key.unreadable",
                ["Reason"] = "CryptographicException: " + Canary,
            },
        };

        [Fact]
        public void A_lan_caller_reads_an_old_hmac_key_row_with_its_reason_masked_and_its_message_intact()
        {
            var lan = RenderAuditRow(HostEnvironmentInfo.HeadlessService, OldHmacKeyRow());
            _out.WriteLine(lan);
            lan.Should().Contain("Audit HMAC signing key REPLACED", "the Message never held the reason, so it is not masked");
            lan.Should().Contain("audit.key.unreadable", "the row's details rendered, so the absence below means something");
            lan.Should().NotContain(Canary, "an old HMAC-key row's raw Details[\"Reason\"] is masked for a LAN caller");
            lan.Should().Contain(SafeErrorText.AuditStoredSentence);

            var desktop = RenderAuditRow(HostEnvironmentInfo.Desktop, OldHmacKeyRow());
            desktop.Should().Contain(Canary, "the desktop window reads the stored reason");
        }


        /// <summary>
        /// A component's audit write is served by /api/v1/audit-log to any view_audit_log holder, so it carries
        /// SafeErrorText.ForResult, never the caller-dependent SafeErrorText.For (full text when the desktop caused it).
        /// Read from the product's IL, state machines included.
        /// </summary>
        [Theory]
        [InlineData("SQLTriage.Pages.FullAudit", "ExportSummaryCsvAsync", true)]
        [InlineData("SQLTriage.Pages.FullAudit", "OnPdfConfirmed", true)]
        [InlineData("SQLTriage.Pages.ComplianceMap", "ExportReport", true)]
        [InlineData("SQLTriage.Pages.EnvironmentView", "ExportPngAsync", false)]   // also shows the desktop's full text on the page
        // C7 (lane bundle-operator-error-text): a DDL journal outcome (DdlJournal.RecordOutcomeAsync -> AuditLogService) is an
        // audit row too. BestPractice also shows the desktop's full text on the page (EnvironmentView's shape).
        [InlineData("SQLTriage.Pages.ScheduledTasks", "DeployOlaMaintenanceAsync", true)]
        [InlineData("SQLTriage.Pages.BestPractice", "ExecuteScript", false)]
        [InlineData("SQLTriage.Components.Shared.QueryPlanModal", "ExecuteSingleIndex", true)]
        public void Component_audit_writes_are_user_independent(string type, string method, bool noCallerDependentText)
        {
            var t = typeof(SafeErrorText).Assembly.GetType(type)!;
            // COMMUNITY LEG ONLY (lane community-ci-red-five-census-tests): a row whose type the community build compiles
            // out (EnvironmentView, a Content-Removed page) has nothing to judge there. Excused ONLY when the shared rule
            // SQLTriage.Tests.Build.CommunityCompiledOut proves it (one COMMUNITY-REMOVED line); the full leg excuses nothing.
            if (t is null && SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(type, _out))
                return;
            t.Should().NotBeNull(type);
            var m = t!.GetMethod(method, ProductIl.All)!;
            m.Should().NotBeNull(type + "." + method);
            var callees = ProductIl.WithStateMachine(m).SelectMany(ProductIl.Callees).ToList();
            // A DDL journal outcome is an audit row (DdlJournal.RecordOutcomeAsync writes AuditLogService.LogDdlCompleted), called
            // directly or through a private helper of the same component (QueryPlanModal.JournalOutcome): one level followed.
            static bool IsJournalOutcome(System.Reflection.MethodBase c) => c.DeclaringType == typeof(DdlJournal) && c.Name == "RecordOutcomeAsync";
            var writesAudit = callees.Any(c => c.DeclaringType == typeof(AuditLogService) && c.Name.StartsWith("Log", StringComparison.Ordinal))
                || callees.Any(IsJournalOutcome)
                || callees.Where(c => c.DeclaringType == t).Any(c => ProductIl.WithStateMachine(c).SelectMany(ProductIl.Callees).Any(IsJournalOutcome));
            if (!writesAudit)
            {
                _out.WriteLine($"{type}.{method} writes no audit row in this build profile (compiled out): nothing to judge");
                return;
            }
            callees.Should().Contain(c => c.DeclaringType == typeof(SafeErrorText) && c.Name == nameof(SafeErrorText.ForResult),
                $"{type}.{method} writes an audit row the LAN API serves, so its error text is SafeErrorText.ForResult");
            if (noCallerDependentText)
                callees.Should().NotContain(c => c.DeclaringType == typeof(SafeErrorText) && c.Name == nameof(SafeErrorText.For),
                    $"{type}.{method} must not write SafeErrorText.For(ex, UserState, ...) (the desktop's full text) into an audit row");
        }

        private sealed class ListLogger : ILogger
        {
            public readonly List<string> Lines = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => Lines.Add(formatter(state, exception));
        }
    }
}
