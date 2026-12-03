/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-U6-3 (lane service-first-U6): an upload-path exception text reaches a person, a log or a store only through
/// <see cref="SasRedactor"/>, and no exception OBJECT is handed to ILogger by <see cref="AzureBlobExportService"/>,
/// because a blob request's message can carry the SAS-bearing URI.
///
/// <para><b>Structural, over IL.</b> The population is enumerated from the compiled product: every method of
/// AzureBlobExportService, plus every method of DiagnosticScriptRunner, ScheduledTaskEngine, SqlAssessmentService and
/// the Settings page that calls an AzureBlobExportService upload member (<see cref="UploadPathIl.UploadMembers"/>).
/// Compiler-generated state machines and lambda closures count as part of the method that declares them
/// (CredentialProtectionCallerCensusTests.Census.OwnerOf). Rule: a population method that calls
/// <c>Exception.get_Message</c> also calls a SasRedactor member.</para>
///
/// <para><b>Granularity, declared.</b> Per METHOD. <c>ScheduledTaskEngine.ExecuteOnServerAsync</c> mixes the upload
/// catch with non-upload catches (the e-mail leg and the outer failure), so for it this census is a TRIPWIRE: one
/// SasRedactor call satisfies it. The guard for that site is its per-catch fact below
/// (ScheduledTaskEngine_upload_catch_redacts), which reads the try regions. No non-upload message is edited or
/// demanded here. Pins no number: every assertion is a presence or an emptiness (its [PinsNoProductNumber] mark says so,
/// read by ProductCountGuardCensusTests).</para>
///
/// <para><b>The per-site facts</b> (Settings, DiagnosticScriptRunner, ScheduledTaskEngine) are a HAND LIST of the
/// clauses and asserts that the catch around the upload call reads a message only alongside a SasRedactor call, hands
/// no exception object to a logger, and hands every <c>Exception.Message</c> it reads STRAIGHT to SasRedactor (the next
/// call after the read is a SasRedactor member), so one redacted log line cannot clear a raw message sent to another
/// sink (fix round 1, G-01/V-03). The DiagnosticScriptRunner toast is also driven as behaviour
/// (AzureBlobExportSecretTwinTests.DiagnosticScriptRunner_upload_failure_reaches_the_toast_redacted). The
/// ScheduledTaskEngine deliveryIssues site has no behavioural fact: the task's query runs on an open SqlConnection
/// before the upload leg, so driving it needs a SQL server or a product seam; its guard is this per-sink fact.
/// Residual (re-gate 2, R2-03, recorded): the per-catch rule reads <c>Exception.Message</c> only, so an exception
/// OBJECT formatted into a sink (interpolated, <c>ToString</c>-ed or handed to <c>string.Format</c>) is not seen. The
/// gate's mutation GM-E, the deliveryIssues line interpolating the exception object, survives this census.</para>
///
/// <para><b>Logger calls, widened in fix round 1 (V-02).</b> A logger call is any method declared in the
/// Microsoft.Extensions.Logging namespace (every LoggerExtensions overload, <c>ILogger.Log&lt;TState&gt;</c>) or a
/// Serilog namespace (the static <c>Serilog.Log</c>) that takes an Exception in ANY parameter. Residual: a delegate
/// from <c>LoggerMessage.Define</c> is invoked through <c>System.Action</c> and is not seen.</para>
/// </summary>
// Decodes the IL of AzureBlobExportService and of every DiagnosticScriptRunner, ScheduledTaskEngine,
// SqlAssessmentService and Settings method that calls an upload member, plus their exception-handling clauses
// (lane service-first-U6, INV-U6-3). Every assertion is a presence, an emptiness or a boolean: the known upload
// paths are found, the offender lists are empty, each named catch exists and is clean, and no product code
// calls the three test seams. Deliberately NOT under Gated\, so it runs in both profiles.
[PinsNoProductNumber("pins no number: asserts the known upload paths are present, that the offender and seam-caller lists are "
    + "empty, and that each named catch exists and is clean. Counts are printed, never asserted. Nothing "
    + "frozen, nothing to invalidate.")]
public sealed class UploadSinkRedactionCensusTests
{
    private readonly ITestOutputHelper _out;
    public UploadSinkRedactionCensusTests(ITestOutputHelper output) => _out = output;

    private static readonly Type[] CallerRoots =
    {
        typeof(DiagnosticScriptRunner),
        typeof(ScheduledTaskEngine),
        typeof(SqlAssessmentService),
        typeof(SQLTriage.Pages.Settings),
    };

    [Fact]
    public void Every_upload_path_method_that_reads_an_exception_message_redacts()
    {
        var population = new Dictionary<string, List<UploadPathIl.Holder>>(StringComparer.Ordinal);
        foreach (var kv in UploadPathIl.ByOwner(typeof(AzureBlobExportService))) population[kv.Key] = kv.Value;
        foreach (var root in CallerRoots)
            foreach (var kv in UploadPathIl.ByOwner(root))
                if (kv.Value.Any(h => h.Callees.Any(UploadPathIl.IsUploadMember)))
                    population[kv.Key] = kv.Value;

        foreach (var key in population.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var hs = population[key];
            _out.WriteLine($"{key}: readsMessage={hs.Any(h => h.Callees.Any(UploadPathIl.IsGetMessage))} "
                + $"redacts={hs.Any(h => h.Callees.Any(UploadPathIl.IsRedactor))}");
        }

        // Liveness: the walk must see the upload paths it exists for, or its silence means nothing.
        foreach (var known in new[]
        {
            "SQLTriage.Data.Services.AzureBlobExportService.UploadCsvAsync",
            "SQLTriage.Data.Services.ScheduledTaskEngine.ExecuteOnServerAsync",
            "SQLTriage.Data.DiagnosticScriptRunner.ExportScriptToCsv",
            "SQLTriage.Data.Services.SqlAssessmentService.SaveCsvToOutputFolderAsync",
            "SQLTriage.Pages.Settings.TestAzureConnection",
            "SQLTriage.Pages.Settings.ConfirmUploadOutput",
        })
            population.Should().ContainKey(known, "the walk must find this upload path. WHAT TO CHECK: the owner folding "
                + "of state machines and lambdas, and the upload member list");

        var offenders = population
            .Where(kv => kv.Value.Any(h => h.Callees.Any(UploadPathIl.IsGetMessage))
                      && !kv.Value.Any(h => h.Callees.Any(UploadPathIl.IsRedactor)))
            .Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        offenders.Should().BeEmpty("these upload-path methods read an exception's Message and never call SasRedactor, so a "
            + "SAS-bearing message can reach a log, a page or a store: " + string.Join(", ", offenders)
            + ". WHAT TO CHECK: pass the text through SasRedactor.Redact, or log SasRedactor.Describe(ex).");
    }

    [Fact]
    public void AzureBlobExportService_never_hands_an_exception_object_to_ILogger()
    {
        var calls = UploadPathIl.ByOwner(typeof(AzureBlobExportService))
            .SelectMany(kv => kv.Value.SelectMany(h => h.Callees.Where(UploadPathIl.IsLoggerWithException)
                .Select(c => kv.Key + " -> " + c!.Name)))
            .ToList();
        UploadPathIl.ByOwner(typeof(AzureBlobExportService)).Should().NotBeEmpty("the walk must read the class's IL");
        UploadPathIl.ByOwner(typeof(AzureBlobExportService)).Values.SelectMany(h => h)
            .Any(h => h.Callees.Any(c => c?.DeclaringType?.FullName == "Microsoft.Extensions.Logging.LoggerExtensions"))
            .Should().BeTrue("specimen: the class logs through LoggerExtensions, so the detector has something to read");
        calls.Should().BeEmpty("an exception object handed to ILogger is rendered with its message, which can carry the "
            + "SAS-bearing URI: " + string.Join(", ", calls) + ". WHAT TO CHECK: log SasRedactor.Describe(ex) as a "
            + "message argument instead.");
    }


    private void AssertSite(Type root, string method, bool innermostOnly)
    {
        var catches = UploadPathIl.UploadCatches(root, method, innermostOnly);
        foreach (var c in catches) _out.WriteLine(c.ToString());
        catches.Should().NotBeEmpty($"{root.Name}.{method} must hold a catch around an upload call, or this fact checks nothing");
        catches.Where(c => !c.Clean).Should().BeEmpty(
            $"the catch around {root.Name}.{method}'s upload call must read the exception message only through "
            + "SasRedactor (the next call after each Message read is a SasRedactor member) and hand no exception object "
            + "to a logger");
    }

    [Fact]
    public void Settings_TestAzureConnection_redacts_its_failure_text() => AssertSite(typeof(SQLTriage.Pages.Settings), "TestAzureConnection", false);

    [Fact]
    public void Settings_SaveAzureConfig_redacts_its_failure_text() => AssertSite(typeof(SQLTriage.Pages.Settings), "SaveAzureConfig", false);

    [Fact]
    public void Settings_ConfirmUploadOutput_redacts_both_failure_texts()
    {
        AssertSite(typeof(SQLTriage.Pages.Settings), "ConfirmUploadOutput", false);
        UploadPathIl.UploadCatches(typeof(SQLTriage.Pages.Settings), "ConfirmUploadOutput", false)
            .Select(c => c.HandlerOffset).Distinct().Skip(1).Any()
            .Should().BeTrue("the per-file catch and the outer 'Upload failed' catch both enclose the upload");
    }

    [Fact]
    public void DiagnosticScriptRunner_upload_catch_redacts() => AssertSite(typeof(DiagnosticScriptRunner), "ExportScriptToCsv", true);

    [Fact]
    public void ScheduledTaskEngine_upload_catch_redacts() => AssertSite(typeof(ScheduledTaskEngine), "ExecuteOnServerAsync", true);

    [Fact]
    public void No_product_code_calls_the_U6_test_seams()
    {
        var seams = new MethodBase[]
        {
            typeof(SqldbaDefaultUpload).GetMethod(nameof(SqldbaDefaultUpload.OverrideSigHashForThisAsyncFlow), BindingFlags.NonPublic | BindingFlags.Static)!,
            typeof(AzureBlobExportService).GetMethod(nameof(AzureBlobExportService.OverrideConfigPathForThisAsyncFlow), BindingFlags.NonPublic | BindingFlags.Static)!,
            typeof(AzureBlobExportService).GetMethod(nameof(AzureBlobExportService.OverrideTransportForThisAsyncFlow), BindingFlags.NonPublic | BindingFlags.Static)!,
        };
        seams.Should().NotContainNulls("the three seams are named here by nameof; a null means one was made public or renamed");

        var product = typeof(AzureBlobExportService).Assembly;
        var walk = CredentialProtectionCallerCensusTests.Census.Walk(I1ConfigStoreAnalyzer.TypesOf(product), seams, _ => null, null);
        walk.MethodsSeen.Should().BeTrue("the walk must have read product IL before an empty result means anything");
        walk.Sites.Select(s => s.ToString()).Should().BeEmpty("a test seam called by product code is a back door");
    }
}

/// <summary>
/// IL helpers for the upload-path censuses (UploadSinkRedactionCensusTests, AzureBlobExportSecretTwinTests). They read
/// structure: decoded instructions with resolved call targets, and the method body's exception-handling clauses.
/// </summary>
internal static class UploadPathIl
{
    /// <summary>The AzureBlobExportService members that upload, write its config, or talk to the service.</summary>
    internal static readonly string[] UploadMembers =
    {
        "UploadLocalCsvAsync", "UploadOutputFolderCsvsAsync", "ExportRawCsvAsync", "ExportDataTableAsync",
        "ExportKeyValueResultsAsync", "TestConnectionAsync", "ListExportsAsync", "DeleteExportAsync", "SaveToConfig",
        "UseSqldbaDefault",
    };

    internal sealed record Holder(MethodBase Method, List<I1ConfigStoreAnalyzer.Instr> Code, List<MethodBase?> Callees);

    private static IEnumerable<Type> WithNested(Type t)
    {
        yield return t;
        foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            foreach (var x in WithNested(n)) yield return x;
    }

    /// <summary>Every method body under <paramref name="root"/> (nested types included), keyed by the method a person wrote.</summary>
    internal static Dictionary<string, List<Holder>> ByOwner(Type root)
    {
        var types = WithNested(root).ToList();
        var machines = new Dictionary<Type, MethodBase>();
        foreach (var t in types)
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                try
                {
                    if (m.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType is { } a) machines[a] = m;
                    if (m.GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType is { } i) machines[i] = m;
                }
                catch { /* an attribute that does not load is not a state machine we can fold */ }
            }

        var result = new Dictionary<string, List<Holder>>(StringComparer.Ordinal);
        foreach (var t in types)
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il == null || il.Length == 0) continue;
                var code = I1ConfigStoreAnalyzer.Decode(il);
                var callees = code.Select(ins => ins.Op.OperandType == OperandType.InlineMethod
                    ? I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m) : null).ToList();
                var owner = CredentialProtectionCallerCensusTests.Census.OwnerOf(m, machines);
                var key = (owner.DeclaringType?.FullName ?? "?") + "." + owner.Name;
                if (!result.TryGetValue(key, out var list)) result[key] = list = new List<Holder>();
                list.Add(new Holder(m, code, callees));
            }
        return result;
    }

    internal static bool IsGetMessage(MethodBase? m) =>
        m is { Name: "get_Message" } && m.DeclaringType != null && typeof(Exception).IsAssignableFrom(m.DeclaringType);

    internal static bool IsRedactor(MethodBase? m) => m?.DeclaringType == typeof(SasRedactor);

    internal static bool IsUploadMember(MethodBase? m) =>
        m?.DeclaringType == typeof(AzureBlobExportService) && UploadMembers.Contains(m.Name);

    /// <summary>
    /// A logger call that receives an Exception: any method of the Microsoft.Extensions.Logging namespace or a Serilog
    /// namespace with an Exception-typed parameter in ANY position (LogX(ILogger, EventId, Exception, ...),
    /// ILogger.Log&lt;TState&gt;, Serilog.Log.Error(Exception, ...)). Widened in fix round 1 (V-02): the first version
    /// read only LoggerExtensions parameter [1].
    /// </summary>
    internal static bool IsLoggerWithException(MethodBase? m) =>
        m?.DeclaringType?.Namespace is { } ns
        && (ns == "Microsoft.Extensions.Logging" || ns == "Serilog" || ns.StartsWith("Serilog.", StringComparison.Ordinal))
        && m.GetParameters().Any(p => typeof(Exception).IsAssignableFrom(p.ParameterType));

    internal sealed record Catch(string Holder, int TryOffset, int HandlerOffset, bool ReadsMessage, bool CallsRedactor, bool LogsException,
        bool RawMessage)
    {
        public bool Clean => (!ReadsMessage || CallsRedactor) && !LogsException && !RawMessage;
        public override string ToString() =>
            $"{Holder} try@IL_{TryOffset:X4} handler@IL_{HandlerOffset:X4} readsMessage={ReadsMessage} redacts={CallsRedactor} "
            + $"logsException={LogsException} rawMessage={RawMessage}";
    }

    /// <summary>
    /// True when a handler reads <c>Exception.Message</c> and the next call after that read is not a SasRedactor
    /// member, so the raw text can reach a sink (string building, a list, a callback) before any redaction.
    /// </summary>
    private static bool HandsARawMessageOn(List<MethodBase?> calleesInHandler)
    {
        for (var i = 0; i < calleesInHandler.Count; i++)
        {
            if (!IsGetMessage(calleesInHandler[i])) continue;
            var next = calleesInHandler.Skip(i + 1).FirstOrDefault(c => c != null);
            if (!IsRedactor(next)) return true;
        }
        return false;
    }

    /// <summary>
    /// The catch handlers whose try region holds a call to an upload member, in the method <paramref name="method"/> of
    /// <paramref name="root"/> (its state machines and lambdas included). <paramref name="innermostOnly"/> keeps only the
    /// innermost such catch per call, for a method whose outer catch is not an upload catch. In an async state machine
    /// the builder's own outermost catch of Exception is never a user catch (CredentialProtectionCallerCensusTests'
    /// rule).
    /// </summary>
    internal static List<Catch> UploadCatches(Type root, string method, bool innermostOnly)
    {
        var key = root.FullName + "." + method;
        var found = new List<Catch>();
        if (!ByOwner(root).TryGetValue(key, out var holders)) return found;
        foreach (var h in holders)
        {
            IList<ExceptionHandlingClause> clauses;
            try { clauses = h.Method.GetMethodBody()?.ExceptionHandlingClauses ?? new List<ExceptionHandlingClause>(); }
            catch { clauses = new List<ExceptionHandlingClause>(); }
            var typed = clauses.Where(c => c.Flags == ExceptionHandlingClauseOptions.Clause).ToList();
            if (typeof(IAsyncStateMachine).IsAssignableFrom(h.Method.DeclaringType))
            {
                var builder = typed.Where(c => c.CatchType == typeof(Exception)).OrderByDescending(c => c.TryLength).Take(1).ToList();
                typed = typed.Except(builder).ToList();
            }

            var chosen = new HashSet<ExceptionHandlingClause>();
            for (var i = 0; i < h.Code.Count; i++)
            {
                if (!IsUploadMember(h.Callees[i])) continue;
                var off = h.Code[i].Offset;
                var around = typed.Where(c => c.TryOffset <= off && off < c.TryOffset + c.TryLength).OrderBy(c => c.TryLength).ToList();
                foreach (var c in innermostOnly ? around.Take(1) : around) chosen.Add(c);
            }

            foreach (var c in chosen)
            {
                bool In(int o) => o >= c.HandlerOffset && o < c.HandlerOffset + c.HandlerLength;
                var inHandler = Enumerable.Range(0, h.Code.Count).Where(i => In(h.Code[i].Offset)).Select(i => h.Callees[i]).ToList();
                found.Add(new Catch((h.Method.DeclaringType?.Name ?? "?") + "." + h.Method.Name, c.TryOffset, c.HandlerOffset,
                    inHandler.Any(IsGetMessage), inHandler.Any(IsRedactor), inHandler.Any(IsLoggerWithException),
                    HandsARawMessageOn(inHandler)));
            }
        }
        return found;
    }
}
