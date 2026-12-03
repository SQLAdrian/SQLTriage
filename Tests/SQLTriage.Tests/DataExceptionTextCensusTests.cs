/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-RA census (lane handled-exception-text-in-results-and-api, 2026-10-27) ─────────────────────────────────────
//
// INV-RA: no text read from an exception inside a NON-component product method reaches a value that can reach a page,
// an export or an HTTP body, a persisted row (audit log, task history, check results) or an HTTP response body, except
// through SafeErrorText (Data/Services/SafeErrorText.cs). Text that is persisted, exported or served is the user-
// independent SafeErrorText.ForResult; the whole text goes to the log once, under the reference.
//
// STRUCTURE, not characters: this census reads the PRODUCT assembly's IL, so it is a GUARANTEE over what it can see,
// not a tripwire. It is composed from two existing parts and adds no third walker:
//   (1) the READS: ExceptionTextIl.TextReads (ComponentExceptionTextCensusTests), the same offender set, over every
//       product type for which ComponentExceptionTextCensusTests.IsComponentType is false;
//   (2) the SINKS: ExceptionTextIl.FollowRead, the one sink walk ChannelBodyCensusTests also uses. Each read's value
//       is followed over the control-flow graph, through locals, hoisted fields and string builders, to every
//       consumer. Allowed: a Microsoft.Extensions.Logging or Serilog call, a SafeErrorText composer, a bool or int
//       classifier, a rethrow-wrap (a new exception: its catcher's read is a site of its own), a discard. Anything else
//       - a store, a return, a new object, any other call - is an offender. A slot the walk cannot follow fails closed.
// Exempt: the helpers whose job is to turn an exception into text (ExemptTypes, each with its reason).
// One allow-list by method key WITH reasons: Allowed (P3 local-only sites with the caller chain named, PROPAGATE,
// LOG, COVERED and FP). P2 page-only text goes through SafeErrorText.ForSharedStore(ex, log) and has no read, so it is
// never listed. Stage 2 of this lane emptied and DELETED the stage-1 Stage2Pending list. A key matches an owner
// "Namespace.Type.Method" by its "Type.Method" suffix.
//
// Declared blind spots (both parents' and this census's own):
//   * from ComponentExceptionTextCensusTests: a `dynamic` receiver; a SqlError's Message (ex.Errors[i].Message is not an
//     blind spot: the InfoMessage handlers in ServerConfigScriptService.RunAsync and RunScriptCoreAsync (the InfoMessage
//     text of the configuration script SQLTriage itself generated and the caller chose to run: the own-query rule's reasoning, a server's answer to the caller's
//     own batch, but SafeErrorText.ForOwnQuery takes an Exception and a SqlError is not one, so the lines stay as they
//     are and are named here) and HealthCheckService.ReasonFor (ReasonForServerError of a SqlError; the sibling's render
//     covers the page, BRIEF-v2 section 2);
//   * from ChannelBodyCensusTests and the shared walk (ExceptionTextIl.FollowRead's comment): an exception OBJECT handed
//     on is not followed (its own text reads are sites wherever they are); a reused interpolation-handler local stays
//     tracked (over-reports, never under); exception filters and handler entry are not edges of the walk;
//   * Razor components are not in this population: ComponentExceptionTextCensusTests owns them;
//   * a product static bool method named Is* is trusted as a classifier (it could store its argument; none does today
//     by the critic's syntax census, believe).
//
// gate1 G1-F1 (fix round 1): a SECOND source the TextReads cannot see, because it is a stream read and not an Exception
// member: PowerShellResult.Error, the powershell.exe error stream (dbatools, WinRM and SQL driver text). Every call of its
// getter in the product is a site, followed by the same walk (ExceptionTextIl.FollowRead) to every consumer
// (No_PowerShellResult_Error_read_reaches_a_result_a_row_or_an_HTTP_body). Allowed as above, plus StderrClassifiers (a
// product bool classifier the walk does not trust by name) and StderrPageOnly (owners proved to reach only their own page).
// Since lane bundle-operator-error-text M3 the three sinks read the stream through PowerShellResult.ErrorForOperator (the
// one ComposeText of it), so the liveness owners are RunGatedProbeAsync (its log line), ErrorForOperator and
// ExecuteViaDbatoolsAsync (its classifier); PreviewAsync no longer reads Error itself. The product's own sentences are in
// PowerShellResult.AuthoredError, which is not a stream and not a site.
// Not in it, declared: the raw Process.StandardError/StandardOutput reads (PowerShellService.ExecuteRawAsync stores the
// stream INTO PowerShellResult.Error, so the field's readers are the sites) and PowerShellResult.Output (stdout: a
// command's answer, shown by design).
//
// Pins no number: every assertion is a presence or an emptiness (its [PinsNoProductNumber] mark says so, read by ProductCountGuardCensusTests).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    // Lane handled-exception-text-in-results-and-api (2026-10-27, INV-RA): the IL census of exception text in non-component
    // methods, and the unit tests that read product IL for CheckOutcome.Error's constant-only callers.
    [PinsNoProductNumber("pins no number: asserts an EMPTINESS (non-component reads whose text reaches a sink other than a logger, a SafeErrorText "
        + "composer or a classifier, outside the allow-lists) and PRESENCES (the population is non-empty, AlertEvaluationService "
        + "is seen, a read reaches a logger, each specimen is seen and judged); the sites it prints are information.")]
    public sealed class DataExceptionTextCensusTests
    {
        private readonly ITestOutputHelper _out;
        public DataExceptionTextCensusTests(ITestOutputHelper output) => _out = output;

        private static Assembly Product => typeof(SafeErrorText).Assembly;

        internal sealed record Site(string Owner, string Method, int Offset, string What, IReadOnlyList<ExceptionTextIl.Sink> Sinks)
        {
            public IEnumerable<ExceptionTextIl.Sink> Offences => Sinks.Where(s => !s.Allowed);
            public override string ToString() => $"{Owner} [{Method} IL_{Offset:X4}] {What} -> "
                + string.Join("; ", Sinks.Select(s => (s.Allowed ? "" : "OFFENDER ") + s.Use));
        }

        /// <summary>Types whose job is to turn an exception into text; their callers' reads are the sites. Keyed by the outermost type.</summary>
        internal static readonly Dictionary<string, string> ExemptTypes = new(StringComparer.Ordinal)
        {
            ["SQLTriage.Data.Services.SafeErrorText"] =
                "the one composer: Compose/DetailFor/ForOwnQuery read the exception to log it under a reference and to show it "
                + "only to a full-text caller; guarded by SafeErrorTextTests and ResultTextTests",
            ["SQLTriage.Data.Services.SasRedactor"] =
                "Describe(ex) returns the redacted message: every CALL of it is a read site in TextReads, so the caller is judged",
        };

        /// <summary>
        /// Owner methods whose exception text may reach something other than a logger, each with the PROOF of its reader.
        /// Stage 2 of the lane emptied and deleted the stage-1 Stage2Pending list. P2 page-only text is NOT listed: it goes
        /// through SafeErrorText.ForSharedStore(ex, log), which takes the exception object, so there is no read. What is
        /// left: P3 (local only, the caller chain named), PROPAGATE (the text becomes another exception's message, whose
        /// catchers are sites of their own), LOG (a sink the walk does not classify as a logger), COVERED (BRIEF-v2 section 2
        /// keeps the sibling's render fix) and FP (classifiers). A reason without a proved chain is not P3: the site is P2.
        /// </summary>
        internal static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
        {
            // ── P3: the CLI console (the local operator), BRIEF-v2 section 1 ──
            ["AuditCliArgs.Parse"] = "P3: AuditCliArgsResult.Error is read only by CliAuditHost.Run (CliAuditHost.cs:250, 263 "
                + "Console.Error.WriteLine); no CLI output FILE carries it",
            ["EphemeralConnectionFactory.PreflightAsync"] = "P3: the tuple's Error is read only at CliAuditHost.cs:433-443 -> "
                + "PreflightFailureLine (CliAuditHost.cs:82-84) -> Console.Error",
            ["EphemeralConnectionFactory.PreflightWithIdentityAsync"] = "P3: the tuple's Error is read only at CliAuditHost.cs:614-625 "
                + "-> PreflightFailureLine -> Console.Error",
            ["ReleaseSeatCommand.Run"] = "P3: writes to its err TextWriter; the one product caller, CliAuditHost.cs:376, passes Console.Error",
            ["VerifyFreeBundleCommand.VerifyFile"] = "P3: writes to its e TextWriter; the product caller VerifyFreeBundleCommand.Run passes "
                + "Console.Error (:35) and is reached only from Program.cs:36 (--verify-free-bundle, then Environment.Exit)",
            ["CliAuditHost.Run"] = "P3: Console.Error.WriteLine of the CLI operator's own run (CliAuditHost.cs:96)",
            ["CliAuditHost.RunAsync"] = "P3: Console.Error.WriteLine (CliAuditHost.cs:359, 492); the CSV and evidence FILES take "
                + "result rows, which CheckOutcome.Error and SafeErrorText.ForExport make safe",
            ["CliAuditHost.RunAuditEvidenceReportAsync"] = "P3: Console.Error.WriteLine (CliAuditHost.cs:686, 739)",
            ["CliAuditHost.WriteOutputs"] = "P3: Console.Error.WriteLine when an output file cannot be written (CliAuditHost.cs:826, 842, 863)",
            ["CliImportHost.Run"] = "P3: Console.Error.WriteLine (CliImportHost.cs:56)",
            ["CliImportHost.RunAsync"] = "P3: Console.Error.WriteLine (CliImportHost.cs:157)",
            // ── P3: the WPF desktop window and its start-up ──
            ["WebView2Helper.CheckWebView2StatusAsync"] = "P3: WebView2Status.ErrorMessage is read only by the WPF start-up "
                + "(App.OnStartupAsync's WebView2Helper.CheckWebView2StatusAsync call, MainWindow.xaml.cs:841) and WebView2Helper.TryInstallWebView2Async (:212); no page, API or "
                + "export references WebView2Helper",
            ["WebView2Helper.TryInstallWebView2Async"] = "P3: InstallResult.ErrorMessage is read only by MainWindow.xaml.cs:815 "
                + "(the desktop's WebView2 install prompt)",
            ["MainWindow.AutoStartServerModeAsync"] = "P3: the desktop window's own error panel (ShowServerErrorState -> "
                + "WebView2ErrorMessage.Text, MainWindow.xaml.cs:362, 560-565)",
            ["MainWindow.OnServerModeClick"] = "P3: the desktop window's own error panel (MainWindow.xaml.cs:881)",
            ["MainWindow.OnInstallWebView2ClickAsync"] = "P3: a desktop MessageBox (MainWindow.xaml.cs:824)",
            ["App.IsWebView2Exception"] = "FP: walks InnerException to test type NAMES; returns bool (App.IsWebView2Exception itself)",
            ["App.ShowConfigurationErrorDialog"] = "P3 (build round 2): a WPF MessageBox on the interactive desktop of the process "
                + "whose start-up just failed to load config/appsettings.json; its one caller (App.OnStartupAsync's catch) calls "
                + "Environment.Exit(1) next, so no Blazor host, page, API, store or export exists to read it. Extracted from "
                + "OnStartupAsync so the allow-list names this dialog alone, not the whole start-up method",
            // ── P3: the developer bridge (critic: EXCLUDED) ──
            ["HotspotsCaptureBridgeExtension.HandleAsync"] = "P3: the developer bridge, registered only in a DEBUG build without "
                + "SQLT_NO_DEVTOOLS and only with --devbridge (App.OnStartupAsync: the DevBridgeService registration and its Start), "
                + "bound to loopback only "
                + "(DevBridgeService.cs:22); no shipped build serves it",
            ["StateBridgeExtension.HandleAsync"] = "P3: the developer bridge, as HotspotsCaptureBridgeExtension.HandleAsync",
            // ── LOG: a sink the walk does not classify as a logger ──
            ["UserSettingsService.SaveSettings"] = "LOG: System.Diagnostics.Debug.WriteLine (Conditional DEBUG: compiled out of Release)",
            ["UserSettingsService.ReloadForeignSections"] = "LOG: System.Diagnostics.Debug.WriteLine, as SaveSettings",
            ["UserSettingsLicenseExtensions.GetSavedLicense"] = "LOG: System.Diagnostics.Debug.WriteLine, as above",
            ["UserSettingsLicenseExtensions.ClearLicense"] = "LOG: System.Diagnostics.Debug.WriteLine, as above",
            ["UserSettingsLicenseExtensions.UpdateLicenseSection"] = "LOG: System.Diagnostics.Debug.WriteLine, as above",
            ["SelfSignedTlsCertificate.Describe"] = "LOG: a formatter whose only product caller after stage 2 is the log line "
                + "HttpsCertificateStore.cs:175 (log.Warning); its three detail outputs now go through SafeErrorText.ForSharedStore",
            // ── PROPAGATE: the text becomes another exception's message ──
            ["KeyAsideLifecycle.SetAside"] = "LOG (build round 2): KeyAsideResult.Detail is read only by KeyAsideLifecycle.RefusalNotPreserved, "
                + "whose three callers (CredentialProtector/SeatRegister/SqliteCipherHelper.RefuseUnlessPreserved) write it to the "
                + "log at Error and then throw KeyAsideRefusedException(atStake, aside.Obstruction): the exception's message is the "
                + "path-free CallerRefusalNotPreserved sentence and carries no Detail",
            ["KeyAsideLifecycle.ProveReplacement"] = "LOG (build round 2): ReplacementProof.Detail is read by RefusalNotProven, whose "
                + "three callers write it to the log at Error and then throw KeyAsideRefusedException(atStake) (the path-free "
                + "CallerRefusalNotProven sentence, no Detail), and by ReconcileAsides' log lines",
            ["AuthoredRefusalException.ToString"] = "PROPAGATE (build round 2): the override appends the write-only LogDetail to "
                + "Exception.ToString for the LOG; ToString of an exception IS exception text, so every caller of it is a read site "
                + "of its own (ExceptionTextIl.TextReads flags any ToString on an exception), and this adds no escape",
            ["AuthoredInvalidOperationException.ToString"] = "PROPAGATE (build round 3): the same override as "
                + "AuthoredRefusalException.ToString on the registered InvalidOperationException subtype (one base class only, so "
                + "it is written again): base ToString plus the write-only LogDetail, for the LOG; every caller is a read site",
            ["AuthoredArgumentException.ToString"] = "PROPAGATE (build round 4): the same override on the registered "
                + "ArgumentException subtype (written again for the same reason): base ToString plus the write-only LogDetail, "
                + "for the LOG; every caller is a read site",
            ["AuthoredNotSupportedException.ToString"] = "PROPAGATE (lane bundle-operator-error-text M4, C17): the same override "
                + "on the registered NotSupportedException subtype: base ToString plus the write-only LogDetail, for the LOG; "
                + "every caller is a read site",
            ["QueryExecutor.ScrubException"] = "PROPAGATE: the scrubbed message becomes a new InvalidOperationException that is "
                + "thrown (QueryExecutor.cs:454-459); its catchers' reads are sites of their own",
            // ── COVERED: BRIEF-v2 section 2 keeps the sibling's render fix for the health stores ──
            ["ConnectionHealthService.CheckServerAsync"] = "COVERED (BRIEF-v2 section 2): HealthEntry's error is in-memory and pages "
                + "render it through SafeErrorText.ForStored(..., ServerPhrase); no API or export reader found (believe, critic)",
            ["HealthCheckService.ApplyPollOutcome"] = "COVERED (BRIEF-v2 section 2): ServerHealthStatus.ErrorMessage, as "
                + "ConnectionHealthService.CheckServerAsync",
            ["HealthCheckService.ReasonFor"] = "COVERED (BRIEF-v2 section 2): the health reason, as ConnectionHealthService.CheckServerAsync",
            // ── FP: classifiers over SqlException.Errors (numbers and classes; no text leaves) ──
            ["AlertQueryBudget.IsCommandTimeout"] = "FP: classifier over SqlException.Errors numbers; returns bool",
            ["AvailabilityGroupReadability.IsNotReadableOnThisReplica"] = "FP: classifier over SqlException.Errors numbers; returns bool",
            ["CheckExecutionService.TryMapExpectedConditionSkip"] = "FP: classifier over SqlException.Errors numbers",
            ["HealthCheckService.FirstNumber"] = "FP: returns the first SqlError's Number (an int)",
            ["HealthCheckService.HasFatalError"] = "FP: classifier over SqlError classes; returns bool",
            ["ResilienceService.DescribeOutcome"] = "FP: classifier over SqlException.Errors numbers",
            ["RestoreVerifyService.Classify"] = "FP: classifier over SqlException.Errors numbers",
            ["ServerAnswerClassifier.ConnectionLost"] = "FP: classifier over SqlException.Errors numbers; returns bool",
            ["ServerAnswerClassifier.ServerAnswered"] = "FP: classifier over SqlException.Errors numbers; returns bool",
        };

        internal static bool Matches(string owner, string key)
            => owner == key || owner.EndsWith("." + key, StringComparison.Ordinal) || owner.EndsWith("+" + key, StringComparison.Ordinal);

        private static bool IsExempt(Type t)
        {
            var root = t;
            while (root.DeclaringType != null) root = root.DeclaringType;
            return root.FullName is { } n && ExemptTypes.ContainsKey(n);
        }

        [Fact]
        public void No_non_component_method_lets_exception_text_reach_a_result_a_row_or_an_HTTP_body()
        {
            var population = I1ConfigStoreAnalyzer.TypesOf(Product)
                .Where(t => t != null && !ComponentExceptionTextCensusTests.IsComponentType(t) && !IsExempt(t)).ToList();
            population.Should().NotBeEmpty("the census must see the product's non-component types, or its silence means nothing");

            var sites = Sites(population);
            foreach (var s in sites) _out.WriteLine(s.ToString());

            // Liveness: the walk reads Data IL and follows values to their sinks at all.
            sites.Should().Contain(s => s.Owner.StartsWith("SQLTriage.Data.Services.AlertEvaluationService.", StringComparison.Ordinal),
                "AlertEvaluationService logs exception text at Debug, so the census must see a read there");
            sites.Should().Contain(s => s.Sinks.Any(k => k.Allowed && k.Use.StartsWith("logger ", StringComparison.Ordinal)),
                "some read reaches a logger, or the sink walk follows nothing");

            foreach (var k in Allowed.Keys.Where(k => !sites.Any(s => Matches(s.Owner, k))))
                _out.WriteLine("allow-list entry with no site (information): " + k);

            var offenders = sites
                .Where(s => s.Offences.Any()
                            && !Allowed.Keys.Any(k => Matches(s.Owner, k)))
                .Select(s => s.ToString()).ToList();
            offenders.Should().BeEmpty("exception text in these methods reaches a result, a stored row, an export or an HTTP "
                + "body that every caller (the LAN API included) can read: " + string.Join(" | ", offenders)
                + ". WHAT TO CHECK: write SafeErrorText.ForResult(ex, logger) there (the FixHint or the house sentence; the "
                + "whole text goes to the log under its reference), or, for a page-only value, prove its readers and add the "
                + "owner to Allowed with that proof.");
        }

        [Fact]
        public void Specimens_prove_the_walk_flags_each_escape_and_passes_each_safe_use()
        {
            var types = ExceptionTextIl.WithNested(typeof(DataCensusSpecimens)).ToList();
            var sites = Sites(types);
            foreach (var s in sites) _out.WriteLine(s.ToString());

            foreach (var name in new[] { "InterpolatedIntoReturn", "ConcatIntoField", "IntoResultObject", "ThroughAHelper",
                         "HoistedThenReturned", "IntoAnArray", "BuilderIntoField" })
            {
                var mine = sites.Where(s => s.Owner.EndsWith("+Bad." + name, StringComparison.Ordinal)).ToList();
                mine.Should().NotBeEmpty($"specimen Bad.{name} reads exception text and the census must see the read");
                mine.Should().Contain(s => s.Offences.Any(), $"specimen Bad.{name} lets the text escape and must be flagged");
            }

            foreach (var name in new[] { "LogThroughRedact", "InterpolatedIntoLog", "Serilog", "Classifies", "NullCoalesceIntoLog",
                         "WrapsIntoNewException", "HoistedThenLogged", "BuilderIntoLog" })
            {
                var mine = sites.Where(s => s.Owner.EndsWith("+Good." + name, StringComparison.Ordinal)).ToList();
                mine.Should().NotBeEmpty($"specimen Good.{name} reads exception text and the census must see the read");
                mine.SelectMany(s => s.Offences).Select(o => o.Use).Should().BeEmpty($"specimen Good.{name} uses the text safely");
            }

            // The P1 fix shape: the exception OBJECT goes to SafeErrorText, so there is no read at all.
            sites.Should().NotContain(s => s.Owner.EndsWith("+Good.UsesForResult", StringComparison.Ordinal),
                "SafeErrorText.ForResult(ex, log) hands over the exception object, not its text");
        }

        /// <summary>
        /// gate1 G1-F1: sinks of a PowerShellResult.Error read that are classifiers the shared walk does not trust by name
        /// (it trusts a product static bool only when it is named Is*). Keyed by the sink's Use text, each with its proof.
        /// </summary>
        internal static readonly Dictionary<string, string> StderrClassifiers = new(StringComparer.Ordinal)
        {
            ["DbatoolsRemediationExecutor.LooksLikePermissionDenied"] = "FP: private static bool over the raw stderr (Contains of "
                + "five constant markers); the text goes no further, and ExecuteViaDbatoolsAsync composes the same text for the "
                + "row through SafeErrorText.ComposeText",
        };

        /// <summary>
        /// gate1 G1-F1: owners whose PowerShellResult.Error read reaches only a field their own component renders: never a
        /// result, a stored row, an export or an HTTP body. Each with the proof. Fix round 1 did not change these pages
        /// (the brief scoped the fix to results, rows, exports and HTTP bodies); they are listed so the census names them.
        /// </summary>
        internal static readonly Dictionary<string, string> StderrPageOnly = new(StringComparer.Ordinal)
        {
            ["DbaTools.RunCommand"] = "PAGE: the /dbatools console (Operator or Admin, run_scripts) shows the standard error of "
                + "the command the operator typed, in the operator's own circuit (_errorOutput, _diagnosticOutput), beside the "
                + "standard output it shows raw by design; nothing stores, exports or serves either field",
            ["DbaTools.DownloadDbatools"] = "PAGE: the /dbatools Download button's Save-Module standard error, in the clicking "
                + "operator's own circuit (_downloadMsg); nothing stores, exports or serves it",
        };

        [Fact]
        public void No_PowerShellResult_Error_read_reaches_a_result_a_row_or_an_HTTP_body()
        {
            var population = I1ConfigStoreAnalyzer.TypesOf(Product).Where(t => t != null).ToList();
            var sites = StderrSites(population);
            foreach (var s in sites) _out.WriteLine(s.ToString());

            // Liveness: the walk sees the three sinks gate1 G1-F1 named, and at least one is composed. The owners are
            // QUALIFIED (Matches accepts owner == key) so the shared rule SQLTriage.Tests.Build.CommunityCompiledOut can
            // resolve them: on the COMMUNITY leg an owner it proves compiled out (the two Dbatools owners, whose folder the
            // community build Compile-Removes) is excused with one COMMUNITY-REMOVED line; at least one owner must stay
            // live on every leg. The full leg excuses nothing.
            var liveness = new[]
            {
                "SQLTriage.Data.Services.HostProbe.HostProbeService.RunGatedProbeAsync",
                "SQLTriage.Data.Services.PowerShellResult.ErrorForOperator",
                "SQLTriage.Data.Services.Remediation.DbatoolsRemediationExecutor.ExecuteViaDbatoolsAsync",
            };
            var required = liveness
                .Where(owner => !(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(owner, _out)))
                .ToList();
            required.Should().NotBeEmpty("a census must keep at least one live entry on every leg, or its liveness check passes over nothing");
            foreach (var owner in required)
                sites.Should().Contain(s => Matches(s.Owner, owner), $"the census must see the PowerShellResult.Error read in {owner}");
            sites.Should().Contain(s => s.Sinks.Any(k => k.Allowed && k.Use == "SafeErrorText.ComposeText"),
                "at least one stderr read is composed through SafeErrorText.ComposeText, or the sink walk follows nothing");

            foreach (var k in StderrPageOnly.Keys.Where(k => !sites.Any(s => Matches(s.Owner, k))))
                _out.WriteLine("page-only entry with no site (information): " + k);

            var offenders = sites
                .Where(s => StderrOffences(s).Any() && !StderrPageOnly.Keys.Any(k => Matches(s.Owner, k)))
                .Select(s => s.ToString()).ToList();
            offenders.Should().BeEmpty("raw powershell.exe standard error (dbatools, WinRM or driver text) reaches a result, a "
                + "stored row, an export or an HTTP body here: " + string.Join(" | ", offenders)
                + ". WHAT TO CHECK: classify on the raw text first if needed, then write SafeErrorText.ComposeText(error, "
                + "fullText: false, logger, member, out _) (the house sentence; the whole text goes to the log under its "
                + "reference), or, for a page-only value, prove its readers and add the owner to StderrPageOnly with that proof.");
        }

        [Fact]
        public void Stderr_specimens_prove_the_walk_flags_a_raw_error_stream_and_passes_a_logged_or_composed_one()
        {
            var sites = StderrSites(ExceptionTextIl.WithNested(typeof(DataCensusSpecimens)).ToList());
            foreach (var s in sites) _out.WriteLine(s.ToString());

            foreach (var name in new[] { "IntoResultObject", "Interpolated" })
            {
                var mine = sites.Where(s => s.Owner.EndsWith("+StderrBad." + name, StringComparison.Ordinal)).ToList();
                mine.Should().NotBeEmpty($"specimen StderrBad.{name} reads PowerShellResult.Error and the census must see the read");
                mine.Should().Contain(s => StderrOffences(s).Any(), $"specimen StderrBad.{name} lets the text escape and must be flagged");
            }

            foreach (var name in new[] { "Logged", "ComposedAfterAClassifier" })
            {
                var mine = sites.Where(s => s.Owner.EndsWith("+StderrGood." + name, StringComparison.Ordinal)).ToList();
                mine.Should().NotBeEmpty($"specimen StderrGood.{name} reads PowerShellResult.Error and the census must see the read");
                mine.SelectMany(s => StderrOffences(s)).Select(o => o.Use).Should().BeEmpty($"specimen StderrGood.{name} uses the text safely");
            }
        }

        private static IEnumerable<ExceptionTextIl.Sink> StderrOffences(Site s)
            => s.Sinks.Where(k => !k.Allowed && !StderrClassifiers.ContainsKey(k.Use));

        /// <summary>Every call of PowerShellResult.Error's getter in <paramref name="types"/>, followed to its sinks.</summary>
        internal static List<Site> StderrSites(IReadOnlyCollection<Type> types)
        {
            var machines = ExceptionTextIl.Machines(types);
            var list = new List<Site>();
            foreach (var t in types)
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var il = I1ConfigStoreAnalyzer.IlOf(m);
                    if (il == null || il.Length == 0) continue;
                    var code = I1ConfigStoreAnalyzer.Decode(il);
                    for (var i = 0; i < code.Count; i++)
                    {
                        if (code[i].Op != OpCodes.Call && code[i].Op != OpCodes.Callvirt) continue;
                        if (I1ConfigStoreAnalyzer.Resolve(m.Module, code[i].Token, m) is not MethodInfo { Name: "get_Error" } c
                            || c.DeclaringType != typeof(PowerShellResult)) continue;
                        list.Add(new Site(ExceptionTextIl.OwnerKey(m, machines), (m.DeclaringType?.Name ?? "?") + "::" + m.Name,
                            code[i].Offset, "PowerShellResult.Error", ExceptionTextIl.FollowRead(m, il, code, i)));
                    }
                }
            return list;
        }

        internal static List<Site> Sites(IReadOnlyCollection<Type> types)
        {
            var machines = ExceptionTextIl.Machines(types);
            var list = new List<Site>();
            foreach (var t in types)
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var reads = ExceptionTextIl.TextReads(m).ToList();
                    if (reads.Count == 0) continue;
                    var il = I1ConfigStoreAnalyzer.IlOf(m)!;
                    var code = I1ConfigStoreAnalyzer.Decode(il);
                    foreach (var (offset, what) in reads)
                    {
                        var i = code.FindIndex(c => c.Offset == offset);
                        var sinks = i < 0
                            ? new List<ExceptionTextIl.Sink> { new(false, "the read's instruction was not found (fails closed)") }
                            : ExceptionTextIl.FollowRead(m, il, code, i);
                        list.Add(new Site(ExceptionTextIl.OwnerKey(m, machines), (m.DeclaringType?.Name ?? "?") + "::" + m.Name,
                            offset, what, sinks));
                    }
                }
            return list;
        }
    }

    /// <summary>Specimens for DataExceptionTextCensusTests. Never called; only their IL is read. Not components.</summary>
    internal static class DataCensusSpecimens
    {
#pragma warning disable CS0169, CS0414, CS1998, CA1822, CA2254
        internal sealed class SpecimenResult { public string? Error { get; set; } }

        internal sealed class Bad
        {
            private string? _text;
            private static void Work() => throw new InvalidOperationException("specimen");
            private static string Shorten(string s) => s;

            internal static string InterpolatedIntoReturn(Exception ex) => $"failed: {ex.Message}";
            internal void ConcatIntoField(Exception ex) { _text = "failed: " + ex.Message; }
            internal static SpecimenResult IntoResultObject(Exception ex) => new SpecimenResult { Error = ex.Message };
            internal static SpecimenResult ThroughAHelper(Exception ex) => new SpecimenResult { Error = Shorten(ex.Message) };
            internal static async Task<string> HoistedThenReturned()
            {
                string? m = null;
                try { await Task.Yield(); Work(); }
                catch (Exception ex) { m = ex.Message; }
                await Task.Yield();
                return m ?? "";
            }
            internal static object[] IntoAnArray(Exception ex) => new object[] { "failed", ex.Message };
            internal void BuilderIntoField(Exception ex)
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("failed: ").Append(ex.Message);
                _text = sb.ToString();
            }
        }

        internal sealed class Good
        {
            private static void Work() => throw new InvalidOperationException("specimen");

            internal static void LogThroughRedact(ILogger log, Exception ex) => log.LogWarning("failed: {Error}", SasRedactor.Redact(ex.Message));
            internal static void InterpolatedIntoLog(ILogger log, Exception ex) => log.LogWarning($"failed: {ex.Message}");
            internal static void Serilog(Exception ex) => global::Serilog.Log.Warning("failed: {Error}", ex.Message);
            internal static string Classifies(Exception ex) => ex.Message.Contains("deadlock", StringComparison.Ordinal) ? "deadlock" : "other";
            internal static void NullCoalesceIntoLog(ILogger log, Exception? ex) => log.LogWarning("failed: {Error}", ex?.Message ?? "none");
            internal static string WrapsIntoNewException(Exception ex) => throw new InvalidOperationException("wrapped: " + ex.Message, ex);
            internal static async Task HoistedThenLogged(ILogger log)
            {
                string? m = null;
                try { await Task.Yield(); Work(); }
                catch (Exception ex) { m = ex.Message; }
                await Task.Yield();
                log.LogWarning("failed: {Error}", m);
            }
            internal static void BuilderIntoLog(ILogger log, Exception ex)
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("failed: ").Append(ex.Message);
                log.LogWarning("{Text}", sb.ToString());
            }
            internal static string UsesForResult(ILogger log, Exception ex) => SafeErrorText.ForResult(ex, log);
        }

        /// <summary>gate1 G1-F1: PowerShellResult.Error (raw powershell.exe stderr) into a result, the shape fixed at three sinks.</summary>
        internal sealed class StderrBad
        {
            internal static SpecimenResult IntoResultObject(PowerShellResult r) => new SpecimenResult { Error = r.Error ?? "failed" };
            internal static string Interpolated(PowerShellResult r) => $"failed: {r.Error}";
        }

        internal sealed class StderrGood
        {
            internal static void Logged(ILogger log, PowerShellResult r) => log.LogWarning("failed: {Error}", r.Error);
            internal static SpecimenResult ComposedAfterAClassifier(ILogger log, PowerShellResult r) => new SpecimenResult
            {
                Error = string.IsNullOrWhiteSpace(r.Error) ? "failed" : SafeErrorText.ComposeText(r.Error, fullText: false, log, "specimen", out _),
            };
        }
#pragma warning restore CS0169, CS0414, CS1998, CA1822, CA2254
    }
}
