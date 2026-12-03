/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.SqlClient;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// GAP-1 (lane bundle-client-reported-sqltriage-bugs): a check that timed out says it timed out; a connect timeout keeps "could
/// not reach". Both are number -2 (PROVED: W65 live-new2022 tip.trx carried the sentence for a command timeout; FixHintsTests
/// and CliPreflightHintTests for the connect shape), so only the call site can tell them apart. The fixture is the shape the
/// client sends: Number -2, Class 11, State 0. The live proof is CheckTimeoutLiveTests.
/// </summary>
public class QueryTimeoutWordingTests
{
    private readonly ITestOutputHelper _out;

    public QueryTimeoutWordingTests(ITestOutputHelper output) => _out = output;

    private static SqlException Timeout() =>
        SqlExceptionTestFactory.Create(-2, errorClass: 11, state: 0, lineNumber: 0, server: "srv", message: "x");

    private static CompilationUnitSyntax Parse(string relative) =>
        CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, relative.Replace('/', Path.DirectorySeparatorChar))))
            .GetCompilationUnitRoot();

    [Theory]
    [InlineData(FixContext.CheckQuery)]
    [InlineData(FixContext.OwnLimitQuery)]
    public void A_command_timeout_says_it_timed_out(FixContext ctx)
    {
        var hint = FixHints.For(Timeout(), ctx)!;
        hint.Kind.Should().Be(FixHintKind.CommandTimedOut);
        hint.WhatHappened.Should().Contain("timed out").And.Contain("reached the server");
        hint.TheFix.Should().NotContain("firewall");
    }

    [Theory]
    [InlineData(FixContext.CheckRun)]
    [InlineData(FixContext.ConnectionTest)]
    [InlineData(FixContext.Cli)]
    public void A_timeout_with_no_open_connection_keeps_could_not_reach(FixContext ctx)
    {
        var hint = FixHints.For(Timeout(), ctx)!;
        hint.Kind.Should().Be(FixHintKind.ServerUnreachable);
        hint.WhatHappened.Should().Be("SQLTriage could not reach the server.");
    }

    [Theory]
    [InlineData(FixContext.CheckQuery)]
    [InlineData(FixContext.OwnLimitQuery)]
    public void Another_number_on_an_open_connection_keeps_its_own_hint(FixContext ctx) =>
        FixHints.For(SqlExceptionTestFactory.Create(53, errorClass: 20, state: 0, lineNumber: 0, server: "srv", message: "x"), ctx)!
            .Kind.Should().Be(FixHintKind.ServerUnreachable);

    /// <summary>Only the check's own limit is the Settings value, and a longer limit is not sold as coverage.</summary>
    [Fact]
    public void Only_a_check_query_points_at_the_setting_and_it_promises_nothing()
    {
        var check = FixHints.For(Timeout(), FixContext.CheckQuery)!.TheFix;
        check.Should().Contain("Query Timeout on the Settings page").And.Contain("does not promise");
        FixHints.For(Timeout(), FixContext.OwnLimitQuery)!.TheFix.Should().NotContain("Settings");
    }

    [Fact]
    public void A_check_result_carries_the_sentence_and_a_reader_of_stored_rows_passes_it_unchanged()
    {
        var r = new CheckResult { CheckId = "C1" };
        CheckOutcome.Error(r, Timeout(), null, FixContext.CheckQuery);
        r.ErrorMessage.Should().Contain("timed out").And.NotContain("could not reach");
        r.Message.Should().Be(CheckOutcome.ErrorPrefix + r.ErrorMessage);
        SafeErrorText.ForPersisted(r.ErrorMessage, "check C1").Should().Be(r.ErrorMessage, "the sentence is in the closed set");
    }

    [Fact]
    public void A_script_step_carries_the_sentence()
    {
        var text = SafeErrorText.ForResult(Timeout(), null, FixContext.OwnLimitQuery);
        text.Should().Contain("timed out").And.NotContain("could not reach");
    }

    /// <summary>STRUCTURE (Roslyn over the syntax tree): each step below runs on a connection opened before its try, so each
    /// passes a query context. Not listed, each with its reason: the runner's settings read and the clean-up's outer catch
    /// open a NEW connection inside their try, so -2 there can be either, and they keep the connect wording.</summary>
    [Fact]
    public void Every_query_step_says_its_connection_was_open()
    {
        static IEnumerable<InvocationExpressionSyntax> ForResultIn(CompilationUnitSyntax root, string member) =>
            root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: nameof(SafeErrorText.ForResult) }
                    && CheckTimeoutCensusTests.EnclosingMember(i) == member);
        static bool PassesQueryContext(InvocationExpressionSyntax i) =>
            i.ArgumentList.Arguments.Any(a => a.Expression.ToString().EndsWith("FixContext." + nameof(FixContext.OwnLimitQuery), System.StringComparison.Ordinal));

        // The settings read's own try holds that one statement; the run's outer try holds it too, among many.
        static bool IsSettingsRead(TryStatementSyntax t) =>
            t.Block.Statements.Count == 1 && t.Block.Statements[0].ToString().Contains("settingsGuard.ReadAsync", System.StringComparison.Ordinal);

        var runner = Parse("Data/DiagnosticScriptRunner.cs");
        var steps = ForResultIn(runner, nameof(DiagnosticScriptRunner.ExecuteScriptAsync))
            .Where(i => !IsSettingsRead(i.Ancestors().OfType<TryStatementSyntax>().First()))
            .ToList();
        steps.Count.Should().BeGreaterThanOrEqualTo(3, "the install batch, the EXEC and the output step");
        steps.Where(i => !PassesQueryContext(i)).Select(i => i.ToString()).Should().BeEmpty();

        PassesQueryContext(ForResultIn(Parse("Data/Services/DiagnosticProcedureInstallCheck.cs"), "DropAsync").Single()).Should().BeTrue();
        PassesQueryContext(ForResultIn(Parse("Data/Services/DiagnosticProcedureCleanup.cs"), "DropOneAsync").Single()).Should().BeTrue();
        PassesQueryContext(ForResultIn(Parse("Data/Services/SqlAssessmentService.cs"), "RunFallbackAsync").Single()).Should().BeTrue();

        var check = Parse("Data/CheckExecutionService.cs").DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: nameof(CheckOutcome.Error), Expression: IdentifierNameSyntax { Identifier.Text: nameof(CheckOutcome) } }
                && i.ArgumentList.Arguments.Count > 1 && i.ArgumentList.Arguments[1].ToString() == "ex"
                && CheckTimeoutCensusTests.EnclosingMember(i) == "ExecuteSingleCheckAsync");
        check.ArgumentList.Arguments.Last().ToString().Should().Be("commandTimeoutCapSeconds is null ? FixContext.CheckQuery : FixContext.OwnLimitQuery");
    }

    /// <summary>
    /// Call sites that pass a NUMBER with no exception and may keep a connect context, by
    /// <c>file::member</c>, with the reason the number can only come from a failed connect. One row (W2R1).
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> ConnectOnlyNumberCalls = new Dictionary<string, string>(System.StringComparer.Ordinal)
    {
        // W2R1 (lane antigravity-waves-1-7-land, brief "A2 wave 2 rulings").
        ["Pages/SessionsTimeline.razor::FormatGapBanner"] =
            "W2R1: the sampler drops the FixHints key for a -2 on a connection that had opened "
            + "(LiveSessionSampler.GapInfoOf(ex, connectionOpened); guard D2LiveGapConnectionOpenedTests), and that tick shows "
            + "the gap reason's own sentence. A -2 that reaches the banner with its key is a connect timeout, so the connect "
            + "wording is true there.",
    };

    /// <summary>
    /// W2-01 (K8). STRUCTURE (syntax trees of every product .cs file and of the Razor-generated C#): the entry points
    /// that take a bare NUMBER, <see cref="FixHints.ForSqlErrorNumber"/> and <see cref="FixHints.ForSqlError"/>, have no
    /// exception to tell a connect timeout from a command timeout, so each caller's context argument must be able to
    /// be a query context (it names CheckQuery or OwnLimitQuery), or the call is in
    /// <see cref="ConnectOnlyNumberCalls"/> with the reason. They were not in this census before, which is how the
    /// Live Timeline's gap banner came to say "could not reach the server" for a command timeout.
    /// <para>Pages/SessionsTimeline.razor::FormatGapBanner passes FixContext.CheckRun and holds the one row (W2R1).</para>
    /// </summary>
    [Fact]
    public void Every_number_only_hint_call_says_whether_its_connection_was_open()
    {
        var calls = new SortedSet<string>(System.StringComparer.Ordinal);
        var problems = new SortedSet<string>(System.StringComparer.Ordinal);
        foreach (var (path, text, symbols) in PageCsvCellCensusTests.ProductSources(_out, out _))
            foreach (var root in PageCsvCellCensusTests.SyntaxRoots(path, text, symbols))
                foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (call.Expression is not MemberAccessExpressionSyntax access) continue;
                    var name = access.Name.Identifier.Text;
                    if (name != nameof(FixHints.ForSqlErrorNumber) && name != nameof(FixHints.ForSqlError)) continue;
                    if (!access.Expression.ToString().EndsWith(nameof(FixHints), System.StringComparison.Ordinal)) continue;

                    var site = path + "::" + CheckTimeoutCensusTests.EnclosingMember(call);
                    calls.Add(site);
                    var args = call.ArgumentList.Arguments;
                    var contextArgument = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.Text == "ctx") ?? (args.Count > 1 ? args[1] : null);
                    var context = contextArgument?.Expression.ToString() ?? "";
                    var canBeAQuery = context.Contains(nameof(FixContext.OwnLimitQuery), System.StringComparison.Ordinal)
                        || context.Contains(nameof(FixContext.CheckQuery), System.StringComparison.Ordinal);
                    if (!canBeAQuery && !ConnectOnlyNumberCalls.ContainsKey(site))
                    {
                        var line = call.SyntaxTree.GetMappedLineSpan(call.Span).StartLinePosition.Line + 1;
                        problems.Add(path + ":" + line + " " + site + " passes `" + context + "` for every number: a command timeout (-2 on an open "
                            + "connection) will read \"could not reach the server\". Pass FixContext.OwnLimitQuery (or CheckQuery) when the connection had opened.");
                    }
                }

        foreach (var site in calls) _out.WriteLine("NUMBER-ONLY HINT CALL " + site);
        foreach (var stale in ConnectOnlyNumberCalls.Keys.Where(k => !calls.Contains(k))) problems.Add("STALE ROW " + stale);
        calls.Should().NotBeEmpty("liveness: the Live Timeline's banner calls FixHints.ForSqlErrorNumber");
        problems.Should().BeEmpty();
    }
}

/// <summary>
/// W2-12 (K8, lane antigravity-waves-1-7-land). INVARIANT: FixHints reads an exception chain in ONE place,
/// <see cref="FixHints.ErrorClassifierOf"/>; <see cref="FixHints.For"/> only words its answer. Two copies of the walk
/// could drift, and then the Live Timeline (which stores the key) and every other surface would disagree.
/// </summary>
public class FixHintsOneWalkTests
{
    /// <summary>STRUCTURE (syntax tree of Data/Services/FixHints.cs). Red at 1e948d59: For walked the chain itself.</summary>
    [Fact]
    public void For_reads_the_chain_only_through_ErrorClassifierOf()
    {
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(
            Path.Combine(RawPassedScan.RepoRoot().FullName, "Data", "Services", "FixHints.cs"))).GetCompilationUnitRoot();
        var methods = root.DescendantNodes().OfType<MethodDeclarationSyntax>().ToList();
        var forMethod = methods.Single(m => m.Identifier.Text == nameof(FixHints.For));

        forMethod.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Count(i => i.Expression is IdentifierNameSyntax { Identifier.Text: nameof(FixHints.ErrorClassifierOf) })
            .Should().Be(1, "For asks ErrorClassifierOf for the key");

        static bool Walks(MethodDeclarationSyntax m) =>
            m.DescendantNodes().OfType<IdentifierNameSyntax>().Any(i => i.Identifier.Text == nameof(System.Exception.InnerException));
        methods.Where(Walks).Select(m => m.Identifier.Text).Should().Equal(new[] { nameof(FixHints.ErrorClassifierOf) },
            "the InnerException walk lives in ErrorClassifierOf and nowhere else in FixHints");
    }

    /// <summary>BEHAVIOUR: the hint from the exception equals the hint from the stored key, for every shape and context.</summary>
    [Fact]
    public void The_hint_from_an_exception_equals_the_hint_from_its_stored_key()
    {
        static SqlException Sql(int number, string message = "x") =>
            SqlExceptionTestFactory.Create(number, errorClass: 14, state: 1, lineNumber: 0, server: "srv", message: message);

        var shapes = new System.Exception?[]
        {
            null,
            Sql(-2), Sql(53), Sql(18456), Sql(4060), Sql(208),
            Sql(300, "VIEW SERVER STATE permission was denied on object 'server'."),
            Sql(300, "EXECUTE permission was denied on object 'sp_who2'."),
            new System.InvalidOperationException("outer", new System.Security.Authentication.AuthenticationException("cert bad")),
            new System.InvalidOperationException("outer", Sql(18452)),
            SqlExceptionTestFactory.CreateWithInner(0, 1, new System.ComponentModel.Win32Exception(FixHints.UntrustedRootCode)),
            SqlExceptionTestFactory.CreateWithInner(18456, 1, new System.ComponentModel.Win32Exception(FixHints.WrongPrincipalCode)),
            new System.TimeoutException("no sql in the chain"),
        };

        foreach (var ex in shapes)
            foreach (FixContext ctx in System.Enum.GetValues(typeof(FixContext)))
                foreach (var auth in new string?[] { null, AuthenticationTypes.SqlServer, AuthenticationTypes.Windows })
                {
                    var (number, denied) = FixHints.ErrorClassifierOf(ex);
                    var fromKey = number is { } n ? FixHints.ForSqlErrorNumber(n, ctx, auth, denied) : null;
                    FixHints.For(ex, ctx, auth).Should().Be(fromKey);
                }

        FixHints.For(shapes[8], FixContext.CheckRun)!.Kind.Should().Be(FixHintKind.CertificateUntrusted);
        FixHints.For(shapes[11], FixContext.CheckRun)!.Kind.Should().Be(FixHintKind.CertificateNameMismatch, "a certificate anywhere in the chain wins over the number");
    }
}

/// <summary>
/// INVARIANT (K8, ledger CF-P3 with critic finding S3-08): a SQL failure a person will read about says what
/// happened through the ONE table, <see cref="FixHints"/>. The census enumerates from the FAILURE END.
///
/// <para><b>ARM 1, the catches (structure).</b> Every <c>catch</c> clause that catches <c>SqlException</c> (by its
/// declared type, or in its <c>when</c> filter) in a SURFACE (a file under Pages/ or Components/, the Razor-generated
/// C# of a page, Data/Services/ApiEndpoints.cs, and a report builder: a file under Data/ whose name holds Report or
/// Pdf) must, inside its block, word the failure through <c>FixHints.For</c>, <c>ForSqlError</c> or
/// <c>ForSqlErrorNumber</c>, a <c>SafeErrorText</c> method (which composes its sentence from FixHints.For,
/// SafeErrorText.cs ComposeFor) or <c>CheckOutcome.Error</c>, AND PASS A FixContext: the SafeErrorText methods
/// default to FixContext.CheckRun, the connect wording, so a call with no context words a command timeout as
/// "could not reach the server". A catch that ends by rethrowing, or whose block is empty (it shows nothing; an
/// empty catch is the K6 census's population), is not a wording site. Any other is reported unless it is in
/// <see cref="ExemptCatches"/>, keyed (file, member, caught type and filter, first statement text), never an ordinal.</para>
///
/// <para><b>PREMISE MEASURED (rule 4).</b> The brief lists five files that "catch SqlException and never call
/// FixHints". At 1e948d59 three of their six catches do reach FixHints, through SafeErrorText, with NO context
/// (PanelEditorModal.razor and Alerts.razor: ForOwnQuery; IndexAnalysis.razor: For): those three are the red set.
/// BestPractice.razor and one ScheduledTasks.razor catch set a prefix and rethrow; the other ScheduledTasks.razor
/// catch tolerates number 2714 with an empty block.</para>
///
/// <para><b>ARM 2, the -2 tests (structure).</b> Number -2 is both a connect timeout and a command timeout, and only
/// a call site that knows the connection was open can say which (FixHints.cs). So every place outside FixHints.cs
/// and ServerAnswerClassifier.cs that TESTS a SQL error number against -2 (the literal in an ==, an <c>is</c>
/// pattern, a property pattern or a case label where the tested thing is a number; or a named constant whose value
/// is -2) has a row in <see cref="TimeoutNumberSites"/> saying why it words nothing, or words it truly.</para>
///
/// <para><b>WHAT IT CANNOT SEE.</b> A <c>catch (Exception ex)</c> that shows <c>ex.Message</c> from a SQL call is the
/// population of ComponentExceptionTextCensusTests and DataExceptionTextCensusTests, not of this class. A catch in a
/// service a page calls is outside arm 1 unless its file is a surface. A -2 held in a variable is outside arm 2.</para>
///
/// <para><b>HISTORY: WHAT WAS RED AT THE A1 TIP.</b> Arm 1: Components/Shared/PanelEditorModal.razor, Pages/Alerts.razor
/// and Pages/IndexAnalysis.razor (one catch each). Arm 2: five sites whose wording depends on -2 and that nobody had
/// ruled (IndexAnalysisService.IsTimeout, PlanCacheReader.ReadAsync, ChangeVerificationFailure.Classify,
/// HealthCheckService.ReasonForServerError, RestoreVerifyService.Classify). Stage A2 took each one up: a context at
/// the call, a row in <see cref="ExemptCatches"/> or a row in <see cref="TimeoutNumberSites"/> (rulings W1R2, W2R2,
/// T3-R9). This census, not this note, says whether any site is unregistered today.</para>
/// </summary>
public sealed class SqlFailureSurfaceFixHintCensusTests
{
    private readonly ITestOutputHelper _out;

    public SqlFailureSurfaceFixHintCensusTests(ITestOutputHelper output) => _out = output;

    internal sealed record Site(string File, int Line, string Member, string Kind, string Text)
    {
        public string Key => File + "::" + Member + "::" + Kind + "::" + Text;

        public override string ToString() => $"{File}:{Line} [{Member}] {Kind}: `{Text}`";
    }

    /// <summary>Reviewed catches by <see cref="Site.Key"/> (Kind = the caught type and filter, Text = the block's first
    /// statement), with the reason. EMPTY since the A3 fix round (MUT-03, lane antigravity-waves-1-7-land). Stage A2 tail 3
    /// (T3-R9) had added one row, for Pages/IndexAnalysis.razor, whose catch held its FixContext in a local. The row's key
    /// is the block's FIRST statement, so a call that dropped the context left the key as it was and passed every test.
    /// The page now writes the context in the call and this census reads it there. "It holds the context in a local" is
    /// not a reason for a row: write the context in the call's own argument.</summary>
    internal static readonly IReadOnlyDictionary<string, string> ExemptCatches = new Dictionary<string, string>(System.StringComparer.Ordinal);

    /// <summary>Every reviewed test of -2, by <see cref="Site.Key"/> (Kind = "minus-two"), with what it decides.</summary>
    internal static readonly IReadOnlyDictionary<string, string> TimeoutNumberSites = new Dictionary<string, string>(System.StringComparer.Ordinal)
    {
        ["Data/ResilienceService.cs::ResilienceService::minus-two::ex.Number is -2 or 1205 or 64 or 233 or 10053 or 10054 or 10060"] =
            "the SQL retry pipeline's list of transient numbers: it decides a retry and words nothing",
        ["Data/ResilienceService.cs::GetServerPipeline::minus-two::ex.Number is -2 or 1205 or 64 or 233 or 10053 or 10054 or 10060"] =
            "the per-server retry pipeline's list of transient numbers: it decides a retry and words nothing",
        ["Data/ResilienceService.cs::DescribeOutcome::minus-two::n is -2 or 1205 or 64 or 233 or 10053 or 10054 or 10060"] =
            "a log line's transient=true/false flag for the circuit breaker; no sentence a person reads in the app",
        ["Data/Services/AlertQueryBudget.cs::IsCommandTimeout::minus-two::e.Number == ServerAnswerClassifier.CommandTimeoutNumber"] =
            "the alert budget's policy test, reached only for an error raised running our statement (its own comment: a -2 at the rent or the open never reaches it)",
        ["Data/Services/ServerCircuitBreakerService.cs::IsCommandTimeout::minus-two::e.Number == ServerAnswerClassifier.CommandTimeoutNumber"] =
            "the circuit breaker's back-off decision for a busy server; it words nothing",
        ["Data/Services/LiveSampleMath.cs::GapReasonOf::minus-two::sqlErrorNumber == -2"] =
            "maps -2 to LiveGapReason.Timeout, whose text is \"the server did not answer in time\": true of a connect timeout and of a command timeout",
        ["Data/Services/RestoreVerifyService.cs::TimeoutErrorNumber::minus-two::TimeoutErrorNumber = -2"] =
            "the declaration of a named constant; its use in Classify is its own site (the next row)",
        ["Data/Services/RestoreVerifyService.cs::Classify::minus-two::nums.Contains(TimeoutErrorNumber)"] =
            "T3-R0 (W1R2 precedent): only the number reaches Classify, so its sentence is true of a connect timeout and of a command "
            + "timeout (\"the server did not answer in time ... Either the connection attempt or the verification ran past its time "
            + "limit\"); it does not say the verification ran",
        ["Data/Services/PlanProbe/PlanCacheReader.cs::ReadAsync::minus-two::ex.Number == -2"] =
            "W2R2: the catch branches on connectionOpened, set after OpenAsync returns: a -2 after the open is the read's own "
            + "TimeoutSentence (skip kind Timeout); a -2 before it is ConnectTimeoutSentence, \"the server could not be reached in time "
            + "to read the plan cache\" (skip kind NotReachable)",
        ["Data/HealthCheckService.cs::ReasonForServerError::minus-two::number == ServerAnswerClassifier.CommandTimeoutNumber"] =
            "W1R2: reached only for a server error raised after the health batch's connection opened (ReasonFor, or a section's status row), so -2 here is the command timeout; it words it as the health query timing out after its limit",
        ["Data/Services/ChangeVerification/ChangeVerificationReaders.cs::Classify::minus-two::Number: -2"] =
            "W1R2: maps -2 to the named state ChangeVerificationText.TimedOut (\"not measured: the read timed out\"), which is true of a connect timeout and of a command timeout; it words no \"could not reach\"",
    };

    private static readonly HashSet<string> TimeoutOwners = new(System.StringComparer.Ordinal)
    {
        "Data/Services/FixHints.cs", "Data/Services/ServerAnswerClassifier.cs",
    };

    internal static bool IsSurface(string path)
    {
        if (path.StartsWith("Pages/", System.StringComparison.Ordinal) || path.StartsWith("Components/", System.StringComparison.Ordinal)) return true;
        if (path == "Data/Services/ApiEndpoints.cs") return true;
        var name = Path.GetFileName(path);
        return path.StartsWith("Data/", System.StringComparison.Ordinal)
            && (name.Contains("Report", System.StringComparison.Ordinal) || name.Contains("Pdf", System.StringComparison.Ordinal));
    }

    private static string OneLine(string text, int max = 110)
    {
        var one = string.Join(" ", text.Split((char[]?)null, System.StringSplitOptions.RemoveEmptyEntries));
        return one.Length > max ? one.Substring(0, max) + "..." : one;
    }

    private static int LineOf(SyntaxNode node) => node.SyntaxTree.GetMappedLineSpan(node.Span).StartLinePosition.Line + 1;

    /// <summary>True when the block words the failure through the one table AND the call passes a FixContext.</summary>
    private static bool WordsItWithAContext(CatchClauseSyntax clause) =>
        clause.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(i =>
        {
            if (i.Expression is not MemberAccessExpressionSyntax access) return false;
            var owner = access.Expression.ToString();
            var name = access.Name.Identifier.Text;
            var throughTheTable = (owner.EndsWith(nameof(FixHints), System.StringComparison.Ordinal)
                    && (name == nameof(FixHints.For) || name == nameof(FixHints.ForSqlError) || name == nameof(FixHints.ForSqlErrorNumber)))
                || owner.EndsWith(nameof(SafeErrorText), System.StringComparison.Ordinal)
                || (owner.EndsWith(nameof(CheckOutcome), System.StringComparison.Ordinal) && name == nameof(CheckOutcome.Error));
            return throughTheTable
                && i.ArgumentList.Arguments.Any(a => a.Expression.ToString().Contains(nameof(FixContext) + ".", System.StringComparison.Ordinal));
        });

    /// <summary>Arm 1: the SqlException catches of one syntax root that show something and do not word it with a context.</summary>
    internal static IEnumerable<Site> SilentSqlCatches(string path, SyntaxNode root)
    {
        foreach (var clause in root.DescendantNodes().OfType<CatchClauseSyntax>())
        {
            var type = clause.Declaration?.Type.ToString().Replace(" ", "") ?? "";
            var typed = type == nameof(SqlException) || type.EndsWith("." + nameof(SqlException), System.StringComparison.Ordinal);
            var filter = clause.Filter?.FilterExpression.ToString() ?? "";
            if (!typed && !filter.Contains(nameof(SqlException), System.StringComparison.Ordinal)) continue;
            if (clause.Block.Statements.Count == 0) continue;                                  // shows nothing: K6's population
            if (clause.Block.Statements.LastOrDefault() is ThrowStatementSyntax) continue;     // worded where it is caught next
            if (WordsItWithAContext(clause)) continue;

            var caught = (type.Length > 0 ? type : "catch-all") + (filter.Length > 0 ? " when " + OneLine(filter, 60) : "");
            var first = OneLine(clause.Block.Statements[0].ToString());
            yield return new Site(path, LineOf(clause), CheckTimeoutCensusTests.EnclosingMember(clause), caught, first);
        }
    }

    private static bool IsMinusTwo(SyntaxNode? node) =>
        node is PrefixUnaryExpressionSyntax minus && minus.IsKind(SyntaxKind.UnaryMinusExpression)
        && minus.Operand is LiteralExpressionSyntax two && two.IsKind(SyntaxKind.NumericLiteralExpression) && two.Token.ValueText == "2";

    private static bool SaysNumber(string text) => text.Contains("number", System.StringComparison.OrdinalIgnoreCase);

    private static SyntaxNode SkipParentheses(SyntaxNode node)
    {
        while (node.Parent is ParenthesizedExpressionSyntax) node = node.Parent;
        return node;
    }

    /// <summary>The named constants whose value is -2 and whose name says timeout (CommandTimeoutNumber, TimeoutErrorNumber).</summary>
    internal static IEnumerable<VariableDeclaratorSyntax> TimeoutConstants(SyntaxNode root) =>
        root.DescendantNodes().OfType<VariableDeclaratorSyntax>().Where(v =>
            IsMinusTwo(v.Initializer?.Value)
            && v.Identifier.Text.Contains("Timeout", System.StringComparison.OrdinalIgnoreCase)
            && v.Parent?.Parent is BaseFieldDeclarationSyntax field && field.Modifiers.Any(SyntaxKind.ConstKeyword));

    /// <summary>The node that TESTS <paramref name="value"/> (a -2 literal or a reference to a timeout constant)
    /// against a SQL error number, or null when the value is not used as such a test.</summary>
    private static SyntaxNode? TestOf(SyntaxNode value)
    {
        var node = SkipParentheses(value);
        var parent = node.Parent;

        if (parent is BinaryExpressionSyntax equal && (equal.IsKind(SyntaxKind.EqualsExpression) || equal.IsKind(SyntaxKind.NotEqualsExpression)))
            return !IsMinusTwo(node) || SaysNumber((equal.Left == node ? equal.Right : equal.Left).ToString()) ? equal : null;   // a named timeout constant always is one

        if (parent is ArgumentSyntax argument && argument.Parent?.Parent is InvocationExpressionSyntax call
            && call.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Contains" })
            return call;

        if (parent is CaseSwitchLabelSyntax caseLabel && caseLabel.Parent?.Parent is SwitchStatementSyntax labelled)
            return SaysNumber(labelled.Expression.ToString()) ? caseLabel : null;

        if (parent is not ConstantPatternSyntax) return null;

        SyntaxNode pattern = parent;
        while (pattern.Parent is BinaryPatternSyntax || pattern.Parent is ParenthesizedPatternSyntax || pattern.Parent is UnaryPatternSyntax)
            pattern = pattern.Parent;

        if (pattern.Parent is IsPatternExpressionSyntax isPattern)
        {
            var statement = isPattern.Ancestors().OfType<StatementSyntax>().FirstOrDefault();
            var aboutANumber = SaysNumber(isPattern.Expression.ToString()) || (statement != null && SaysNumber(statement.ToString()));
            return aboutANumber ? isPattern : null;
        }
        if (pattern.Parent is SubpatternSyntax property)
        {
            var named = property.NameColon?.ToString() ?? property.ExpressionColon?.ToString() ?? "";
            return SaysNumber(named) ? property : null;
        }
        if (pattern.Parent is SwitchExpressionArmSyntax arm && arm.Parent is SwitchExpressionSyntax switchExpression)
            return SaysNumber(switchExpression.GoverningExpression.ToString()) ? arm.Pattern : null;
        if (pattern.Parent is CasePatternSwitchLabelSyntax patternLabel && patternLabel.Parent?.Parent is SwitchStatementSyntax switched)
            return SaysNumber(switched.Expression.ToString()) ? patternLabel : null;
        return null;
    }

    /// <summary>Arm 2: every test of -2 against a SQL error number in one syntax root.</summary>
    internal static IEnumerable<Site> TimeoutNumberTests(string path, SyntaxNode root, ISet<string> constantNames)
    {
        foreach (var declared in TimeoutConstants(root))
            yield return new Site(path, LineOf(declared), CheckTimeoutCensusTests.EnclosingMember(declared), "minus-two", OneLine(declared.ToString()));

        foreach (var node in root.DescendantNodes())
        {
            SyntaxNode? value = null;
            if (IsMinusTwo(node)) value = node;
            else if (node is IdentifierNameSyntax name && constantNames.Contains(name.Identifier.Text))
                value = name.Parent is MemberAccessExpressionSyntax qualified && qualified.Name == name ? qualified : name;
            if (value == null) continue;

            var test = TestOf(value);
            if (test != null)
                yield return new Site(path, LineOf(test), CheckTimeoutCensusTests.EnclosingMember(test), "minus-two", OneLine(test.ToString()));
        }
    }

    private List<(string Path, SyntaxNode Root)> Roots()
    {
        var roots = new List<(string Path, SyntaxNode Root)>();
        foreach (var (path, text, symbols) in PageCsvCellCensusTests.ProductSources(_out, out _))
            foreach (var root in PageCsvCellCensusTests.SyntaxRoots(path, text, symbols))
                roots.Add((path, root));
        return roots;
    }

    private void AssertRegistered(List<Site> found, IReadOnlyDictionary<string, string> registry, string what, string howToFix)
    {
        var unique = found.GroupBy(s => s.File + ":" + s.Line + ":" + s.Text).Select(g => g.First())
            .OrderBy(s => s.File, System.StringComparer.Ordinal).ThenBy(s => s.Line).ToList();
        foreach (var s in unique) _out.WriteLine((registry.ContainsKey(s.Key) ? "REGISTERED " : "RED        ") + s + "   key=" + s.Key);

        var problems = unique.Where(s => !registry.ContainsKey(s.Key)).Select(s => s + ". " + howToFix).ToList();
        problems.AddRange(registry.Keys.Where(k => unique.All(s => s.Key != k)).Select(k => "STALE ROW " + k + ": the census no longer finds this site. Remove or re-key the row."));
        problems.AddRange(registry.Where(kv => kv.Value.Trim().Length < 10).Select(kv => "ROW " + kv.Key + ": say why"));
        Assert.True(problems.Count == 0, what + ":\n" + string.Join("\n", problems));
    }

    [Fact]
    public void Every_SqlException_catch_on_a_surface_words_the_failure_through_FixHints()
    {
        var roots = Roots();
        var found = roots.Where(r => IsSurface(r.Path)).SelectMany(r => SilentSqlCatches(r.Path, r.Root)).ToList();
        AssertRegistered(found, ExemptCatches, "SQL failure surface census, the catches (K8, S3-08)",
            "Word it with FixHints.For(ex, <the FixContext that says whether the connection was open>) or SafeErrorText, or exempt it with the reason");
    }

    [Fact]
    public void Every_test_of_minus_two_is_registered_with_what_it_decides()
    {
        var roots = Roots();
        var constants = roots.SelectMany(r => TimeoutConstants(r.Root)).Select(v => v.Identifier.Text).ToHashSet(System.StringComparer.Ordinal);
        _out.WriteLine("timeout constants: " + string.Join(", ", constants.OrderBy(c => c, System.StringComparer.Ordinal)));
        constants.Should().Contain(nameof(ServerAnswerClassifier.CommandTimeoutNumber), "liveness: the shared constant is found by its value");

        var found = roots.Where(r => !TimeoutOwners.Contains(r.Path)).SelectMany(r => TimeoutNumberTests(r.Path, r.Root, constants)).ToList();
        AssertRegistered(found, TimeoutNumberSites, "SQL failure surface census, the -2 tests (K8, S3-08)",
            "Number -2 is a connect timeout AND a command timeout: route the wording through FixHints with a FixContext that says "
            + "whether the connection was open, or add a row to TimeoutNumberSites saying what this test decides");
    }

    [Fact]
    public void Control_both_arms_report_and_accept_the_shapes_the_product_has()
    {
        const string source = @"
namespace Fx
{
    public class Page
    {
        private const int TimeoutErrorNumber = -2;
        private const int Other = -2;
        public void Silent() { try { Run(); } catch (SqlException ex) { _error = ex.Message; } }
        public void Filtered() { try { Run(); } catch (System.Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException) { _error = ""failed""; } }
        public void Worded() { try { Run(); } catch (SqlException ex) { _error = FixHints.For(ex, FixContext.OwnLimitQuery)?.WhatHappened; } }
        public void Composed() { try { Run(); } catch (Microsoft.Data.SqlClient.SqlException ex) { _error = SafeErrorText.For(ex, null, null, FixContext.OwnLimitQuery); } }
        public void Defaulted() { try { Run(); } catch (SqlException ex) { sw.Stop(); _error = SafeErrorText.ForOwnQuery(ex, null, null); } }
        public void Tolerated() { try { Run(); } catch (SqlException ex) when (ex.Number == 2714) { /* the object already exists */ } }
        public void Rethrown() { try { Run(); } catch (SqlException) { Log(); throw; } }
        public void Unrelated() { try { Run(); } catch (System.IO.IOException ex) { _error = ex.Message; } }
        public bool A(SqlException ex) => ex.Number == -2;
        public bool B(SqlException ex) => ex.Number is -2 or 1205;
        public string C(System.Exception ex) => ex switch { SqlException { Number: -2 } => ""t"", _ => ""x"" };
        public bool D(System.Collections.Generic.List<int> nums) => nums.Contains(TimeoutErrorNumber);
        public bool E(int number) => number == ServerAnswerClassifier.CommandTimeoutNumber;
        public bool F(int index) => index == -2;
        public int G(int offset) => offset - 2;
        public string H(int number) { switch (number) { case -2: return ""t""; default: return ""x""; } }
        public string I(int number) => number switch { -2 => ""t"", _ => ""x"" };
    }
}";
        var root = PageCsvCellCensusTests.SyntaxRoots("Pages/Fx.cs", source, null).First();
        SilentSqlCatches("Pages/Fx.cs", root).Select(s => s.Member + "|" + s.Kind + "|" + s.Text).Should().Equal(
            "Silent|SqlException|_error = ex.Message;",
            "Filtered|System.Exception when ex is Microsoft.Data.SqlClient.SqlException|_error = \"failed\";",
            "Defaulted|SqlException|sw.Stop();");

        var constants = TimeoutConstants(root).Select(v => v.Identifier.Text).ToHashSet(System.StringComparer.Ordinal);
        constants.Should().BeEquivalentTo(new[] { "TimeoutErrorNumber" });
        constants.Add("CommandTimeoutNumber");
        TimeoutNumberTests("Pages/Fx.cs", root, constants).Select(s => s.Member + ": " + s.Text).Should().BeEquivalentTo(new[]
        {
            "TimeoutErrorNumber: TimeoutErrorNumber = -2",
            "A: ex.Number == -2",
            "B: ex.Number is -2 or 1205",
            "C: Number: -2",
            "D: nums.Contains(TimeoutErrorNumber)",
            "E: number == ServerAnswerClassifier.CommandTimeoutNumber",
            "H: case -2:",
            "I: -2",
        });

        IsSurface("Pages/Alerts.razor").Should().BeTrue();
        IsSurface("Data/Services/ApiEndpoints.cs").Should().BeTrue();
        IsSurface("Data/Services/HaDrPostureReportService.cs").Should().BeTrue();
        IsSurface("Data/Services/LiveSessionSampler.cs").Should().BeFalse();
    }
}
