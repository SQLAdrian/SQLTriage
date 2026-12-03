/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// CENSUS FROM THE SYNTAX TREE (lane bundle-alerts-small M2; generation-discipline rule 2b). <b>Invariant:</b> every
    /// (alert, server) pair the alert cycle meant to evaluate either measures or writes a failure record, so the NOC
    /// Unknown tile and the "cannot be evaluated" panel show it. No path drops a pair with only a log line.
    ///
    /// <para><b>What it enumerates.</b> Every <c>return</c>, <c>continue</c> and <c>break</c> statement inside three
    /// scopes of <c>Data/Services/AlertEvaluationService.cs</c>, found by parsing (Roslyn), never by a text match: the
    /// two orchestrator wrappers (<c>ThrottledEvaluateAsync</c>, <c>ThrottledSpecialEvaluateAsync</c>), and the
    /// per-alert loop of the cycle (the <c>foreach</c> whose body hands the per-pair fan-out to <c>dueAlerts.Add</c>,
    /// lambda included). Each exit must either follow, in its own block, a statement that calls
    /// <c>RecordPairNotEvaluated</c> (the shared helper) or <c>RecordEvaluationFailure</c>, or carry a leading
    /// <c>// pair-exit-exempt: &lt;Name&gt;</c> comment whose name is in <see cref="Exemptions"/>, a CLOSED list.</para>
    ///
    /// <para><b>Named exemption with no statement:</b> Shutdown. A cancelled request throws out of
    /// <c>EnqueueAsync</c> and out of the wrapper; there is no exit statement for it to mark. The helper's own
    /// cancellation arm records nothing for the same reason.</para>
    ///
    /// <para><b>What it cannot see.</b> An exit hidden in a method the scopes call (it checks these scopes only), a
    /// <c>throw</c> (not an exit the invariant names), or an exception escaping the wrapper. The behaviour is pinned
    /// separately by AlertOrchestratorFailureRecordedTests.</para>
    /// </summary>
    public class AlertPairExitCensusTests
    {
        private readonly ITestOutputHelper _out;
        public AlertPairExitCensusTests(ITestOutputHelper output) => _out = output;

        private const string SourceRelative = "Data/Services/AlertEvaluationService.cs";
        private const string ExemptMarker = "pair-exit-exempt:";

        private static readonly HashSet<string> RecordingCalls = new(StringComparer.Ordinal)
        {
            "RecordPairNotEvaluated", "RecordEvaluationFailure",
        };

        private static readonly string[] WrapperMethods = { "ThrottledEvaluateAsync", "ThrottledSpecialEvaluateAsync" };

        /// <summary>The CLOSED list. Adding a name here is a ruling, not a fix.</summary>
        internal static readonly Dictionary<string, string> Exemptions = new(StringComparer.Ordinal)
        {
            ["NotDue"] = "the alert is not due this tick, so the cycle did not mean to evaluate any of its pairs",
            ["MaintenanceWindow"] = "the operational or maintenance window suppresses the alert by configuration",
            ["OwnImpactSlowed"] = "the server is over SQLTriage's own-impact ceiling and the pair is slowable; it runs on every second due cycle",
        };

        internal sealed record Exit(string Scope, int Line, string Kind, string Verdict);

        private static SyntaxNode Root()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, SourceRelative.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), $"{SourceRelative} not found under the repo root: {path}");
            return CSharpSyntaxTree.ParseText(File.ReadAllText(path), DdlHoleProvenance.ParseOptions).GetRoot();
        }

        private static string? CalledName(InvocationExpressionSyntax inv) => inv.Expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
            _ => null,
        };

        /// <summary>The scopes, by structure. Returns (name, node) for each found.</summary>
        internal static List<(string Name, SyntaxNode Node)> Scopes(SyntaxNode root)
        {
            var scopes = new List<(string, SyntaxNode)>();
            foreach (var m in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
                if (WrapperMethods.Contains(m.Identifier.ValueText) && m.Body != null)
                    scopes.Add((m.Identifier.ValueText, m.Body));
            foreach (var loop in root.DescendantNodes().OfType<ForEachStatementSyntax>())
            {
                var handsOutPairs = loop.Statement.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(inv =>
                    inv.Expression is MemberAccessExpressionSyntax ma && ma.Name.Identifier.ValueText == "Add"
                    && ma.Expression is IdentifierNameSyntax target && target.Identifier.ValueText == "dueAlerts");
                if (handsOutPairs) scopes.Add(("per-alert loop (line " + Line(loop) + ")", loop.Statement));
            }
            return scopes;
        }

        private static int Line(SyntaxNode n) => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        private static string? ExemptionName(StatementSyntax exit)
        {
            foreach (var t in exit.GetLeadingTrivia())
            {
                if (!t.IsKind(SyntaxKind.SingleLineCommentTrivia)) continue;
                var text = t.ToString();
                var at = text.IndexOf(ExemptMarker, StringComparison.Ordinal);
                if (at < 0) continue;
                var rest = text[(at + ExemptMarker.Length)..].Trim();
                var name = new string(rest.TakeWhile(char.IsLetterOrDigit).ToArray());
                return name;
            }
            return null;
        }

        private static bool PrecededByRecordingCall(StatementSyntax exit)
        {
            if (exit.Parent is not BlockSyntax block) return false;
            foreach (var s in block.Statements)
            {
                if (s == exit) return false;
                if (s.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(i => CalledName(i) is { } n && RecordingCalls.Contains(n)))
                    return true;
            }
            return false;
        }

        internal static List<Exit> Exits(SyntaxNode root)
        {
            var exits = new List<Exit>();
            foreach (var (name, node) in Scopes(root))
            {
                foreach (var st in node.DescendantNodes().OfType<StatementSyntax>()
                             .Where(s => s is ReturnStatementSyntax or ContinueStatementSyntax or BreakStatementSyntax))
                {
                    string verdict;
                    if (PrecededByRecordingCall(st)) verdict = "RECORDS";
                    else if (ExemptionName(st) is { } ex)
                        verdict = Exemptions.ContainsKey(ex) ? "EXEMPT:" + ex : "UNKNOWN-EXEMPTION:" + ex;
                    else verdict = "OFFENCE";
                    var kind = st switch { ReturnStatementSyntax => "return", ContinueStatementSyntax => "continue", _ => "break" };
                    exits.Add(new Exit(name, Line(st), kind, verdict));
                }
            }
            return exits;
        }

        private static IEnumerable<Exit> Offences(IEnumerable<Exit> exits) =>
            exits.Where(e => e.Verdict == "OFFENCE" || e.Verdict.StartsWith("UNKNOWN-EXEMPTION:", StringComparison.Ordinal));

        [Fact]
        public void Every_exit_from_a_pair_the_cycle_meant_to_evaluate_records_a_failure_or_is_a_named_exemption()
        {
            var root = Root();
            var scopes = Scopes(root);
            foreach (var s in scopes) _out.WriteLine("scope: " + s.Name);
            var exits = Exits(root);
            foreach (var e in exits.OrderBy(e => e.Line)) _out.WriteLine($"{e.Verdict,-26} {e.Scope}:{e.Line} {e.Kind}");

            // The haystack before the needle: all three scopes are found and each holds at least one exit.
            foreach (var w in WrapperMethods)
                Assert.True(scopes.Any(s => s.Name == w), $"wrapper {w} not found in {SourceRelative}: the census sees nothing");
            Assert.True(scopes.Count(s => s.Name.StartsWith("per-alert loop", StringComparison.Ordinal)) == 1,
                "expected exactly one foreach that hands the per-pair fan-out to dueAlerts.Add");
            foreach (var s in scopes)
                Assert.True(exits.Any(e => e.Scope == s.Name), $"scope {s.Name} has no exit statement: the enumerator is blind");
            // Both wrappers call the ONE shared helper (rule 2a).
            foreach (var w in WrapperMethods)
            {
                var body = scopes.Single(s => s.Name == w).Node;
                Assert.True(body.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(i => CalledName(i) == "RecordPairNotEvaluated"),
                    $"{w} does not call RecordPairNotEvaluated");
            }

            var offences = Offences(exits).Select(e => $"{e.Scope}:{e.Line} {e.Kind} ({e.Verdict})").ToList();
            Assert.True(offences.Count == 0,
                "these exits drop an (alert, server) pair the cycle meant to evaluate without a failure record, so its tile "
                + "would read a stale Ok. Call RecordPairNotEvaluated before the exit, or (a ruling) add a name to the closed "
                + "Exemptions list:\n" + string.Join("\n", offences));

            var stale = Exemptions.Keys.Where(k => !exits.Any(e => e.Verdict == "EXEMPT:" + k)).ToList();
            Assert.True(stale.Count == 0, "these exemptions name no exit any more, so their reason describes nothing: " + string.Join(", ", stale));
        }

        private const string Synthetic = @"
class S
{
    async Task ThrottledEvaluateAsync()
    {
        var result = await Run();
        if (!result.Success)
        {
            _logger.LogError(result.Exception, ""failed"");
            return;
        }
    }
    async Task ThrottledSpecialEvaluateAsync()
    {
        var result = await Run();
        if (!result.Success) { RecordPairNotEvaluated(a, s, result, ct); return; }
    }
    async Task Cycle()
    {
        foreach (var alert in alerts)
        {
            if (x)
            {
                // pair-exit-exempt: NotDue
                continue;
            }
            if (y)
            {
                // pair-exit-exempt: BecauseISaidSo
                continue;
            }
            dueAlerts.Add(async () => { foreach (var s in servers) { if (open) continue; } });
        }
    }
}";

        /// <summary>Negative control: the census goes red on a bare <c>return;</c> after a log line, on a bare
        /// <c>continue</c> in the fan-out, and on an exemption name outside the closed list. It stays green on the
        /// helper call, and honours a closed-list name.</summary>
        [Fact]
        public void Negative_control_a_bare_return_and_an_unknown_exemption_go_red()
        {
            var root = CSharpSyntaxTree.ParseText(Synthetic, DdlHoleProvenance.ParseOptions).GetRoot();
            var exits = Exits(root);
            foreach (var e in exits) _out.WriteLine($"{e.Verdict,-26} {e.Scope}:{e.Line} {e.Kind}");
            Assert.Equal(5, exits.Count);
            Assert.Contains(exits, e => e.Scope == "ThrottledEvaluateAsync" && e.Verdict == "OFFENCE");
            Assert.Contains(exits, e => e.Scope == "ThrottledSpecialEvaluateAsync" && e.Verdict == "RECORDS");
            Assert.Contains(exits, e => e.Verdict == "EXEMPT:NotDue");
            Assert.Contains(exits, e => e.Verdict == "UNKNOWN-EXEMPTION:BecauseISaidSo");
            Assert.Equal(3, Offences(exits).Count());   // the bare return, the unknown name, the bare fan-out continue
        }
    }
}
