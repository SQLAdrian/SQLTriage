/* In the name of God, the Merciful, the Compassionate */

// ── lane bundle-alert-windows, 2026-10-26: every event alert's look-back window, censused by STRUCTURE ──
//
// THE INVARIANT. An event alert's look-back window covers its evaluation period: an event that happened since the
// previous check is counted, and none falls between two checks. The window is AlertCadence.LookbackSeconds(period),
// the period plus AlertCadence.LookbackToleranceSeconds, from ONE function, for EVERY alert in ONE declaration,
// AlertCadence.EventWindowAlerts (never hand-listed here). Its readers:
//   ShippedQuery    the alert's own JSON query carries the value as a literal DATEADD(SECOND, -n, GETDATE()) that is
//                   one side of a > or >= comparison; n must equal LookbackSeconds(shipped frequencySeconds);
//   ErrorLogScan    AlertEvaluationService.ExecutedTextFor (BuildErrorLogScanSql) declares @f as that DATEADD;
//                   n must equal LookbackSeconds(effective frequency), for the shipped frequency AND for a sentinel
//                   frequency no alert ships, so a builder that ignores its argument goes red;
//   DeadlockCounter AlertEvaluationService.EventWindowSeconds feeds DeadlockCounterWindow.Observe; the window kept
//                   is shown by behaviour: a sample one period old is the baseline, one older than the window is not.
// THE HANDLERS (gate finding F-G1, fix round 2): no offline test can run ScanErrorLogAsync or CountDeadlocksAsync
// (both need a server), so The_handlers_read_their_window_only_through_EventWindowSeconds reads their C# syntax tree
// (Roslyn) in Data/Services/AlertEvaluationService.cs: ScanErrorLogAsync gets its SQL ONLY from ExecutedTextFor(alert)
// and runs exactly that; CountDeadlocksAsync passes TimeSpan.FromSeconds(EventWindowSeconds(alert)) to Observe.
// Each reader kind must agree with the alert's shipped queryMode, every shipped error_log_scan / deadlock_count alert
// must be declared, and an empty declaration fails.
//
// It reads the ScriptDom syntax tree (TSql160Parser via AlertQueryCensusSource.Parse), not characters. It replaced
// AlertCadenceTierCensusTests' A1 regex over DATEADD(MINUTE, ...) (a character scan that would have reported "no
// lookback found" on the SECOND literals). Every way the reader can say no has a self-test below.
//
// window does not widen with it. AlertDefinitionMigrator.FrequencyMayMove keeps the shipped frequency from outrunning
// an installed query that is not the shipped one.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class EventWindowLookbackCensusTests
    {
        private readonly ITestOutputHelper _out;
        public EventWindowLookbackCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>A frequency no shipped alert carries: the C# readers must follow it.</summary>
        internal const int SentinelFrequencySeconds = 7777;

        [Fact]
        public void Every_event_alert_reads_a_window_of_its_period_plus_the_tolerance()
        {
            Assert.NotEmpty(AlertCadence.EventWindowAlerts);
            Assert.Equal(60, AlertCadence.LookbackToleranceSeconds);
            var shipped = AlertQueryCensusSource.Shipped().ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
            var problems = new List<string>();

            foreach (var (id, reader) in AlertCadence.EventWindowAlerts.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (!shipped.TryGetValue(id, out var alert)) { problems.Add($"{id}: declared in AlertCadence.EventWindowAlerts but not shipped"); continue; }
                var expectedMode = reader switch
                {
                    AlertCadence.EventWindowReader.ErrorLogScan => "error_log_scan",
                    AlertCadence.EventWindowReader.DeadlockCounter => "deadlock_count",
                    _ => null,
                };
                var routed = AlertEvaluationService.IsRoutedToBuiltInHandler(alert);
                if (expectedMode == null ? routed : !string.Equals(alert.QueryMode, expectedMode, StringComparison.Ordinal))
                {
                    problems.Add($"{id}: declared {reader} but ships queryMode '{alert.QueryMode ?? "(none)"}'");
                    continue;
                }

                var lookback = AlertCadence.LookbackSeconds(AlertEvaluationService.EffectiveFrequencySeconds(alert));
                switch (reader)
                {
                    case AlertCadence.EventWindowReader.ShippedQuery:
                    {
                        var seconds = ReadWindow(alert.Query ?? string.Empty, requireComparison: true, out var problem);
                        _out.WriteLine($"{id}\tquery\tfrequency={alert.FrequencySeconds}s\twindow={seconds?.ToString() ?? "none"}s");
                        if (seconds == null) problems.Add($"{id}: its query's window cannot be read: {problem}");
                        else if (seconds != AlertCadence.LookbackSeconds(alert.FrequencySeconds))
                            problems.Add($"{id}: its query reads {seconds} s, not LookbackSeconds({alert.FrequencySeconds}) = {AlertCadence.LookbackSeconds(alert.FrequencySeconds)} s");
                        break;
                    }
                    case AlertCadence.EventWindowReader.ErrorLogScan:
                    {
                        foreach (var (what, a, want) in new[]
                                 {
                                     ("shipped", alert, lookback),
                                     ("sentinel", Sentinel(alert), AlertCadence.LookbackSeconds(SentinelFrequencySeconds)),
                                 })
                        {
                            var sql = AlertEvaluationService.ExecutedTextFor(a);
                            if (sql == null) { problems.Add($"{id}: ExecutedTextFor maps no statement ({what})"); continue; }
                            var seconds = ReadWindow(sql, requireComparison: false, out var problem);
                            _out.WriteLine($"{id}\tExecutedTextFor\t{what} frequency={a.FrequencySeconds}s\twindow={seconds?.ToString() ?? "none"}s");
                            if (seconds == null) problems.Add($"{id}: the executed text's window cannot be read ({what}): {problem}");
                            else if (seconds != want) problems.Add($"{id}: the executed text reads {seconds} s, not {want} s ({what} frequency {a.FrequencySeconds} s)");
                        }
                        break;
                    }
                    case AlertCadence.EventWindowReader.DeadlockCounter:
                    {
                        foreach (var (what, a) in new[] { ("shipped", alert), ("sentinel", Sentinel(alert)) })
                        {
                            var window = AlertEvaluationService.EventWindowSeconds(a);
                            var period = AlertEvaluationService.EffectiveFrequencySeconds(a);
                            _out.WriteLine($"{id}\tEventWindowSeconds\t{what} frequency={period}s\twindow={window}s");
                            if (window != AlertCadence.LookbackSeconds(period))
                                problems.Add($"{id}: EventWindowSeconds is {window} s, not LookbackSeconds({period}) ({what})");
                            var problem = DeadlockWindowKeepsOnePeriod(period, window);
                            if (problem != null) problems.Add($"{id}: {problem} ({what})");
                        }
                        break;
                    }
                }
            }

            // Every shipped alert routed to a windowed handler is declared (the other direction).
            foreach (var a in shipped.Values)
                if ((a.QueryMode is "error_log_scan" or "deadlock_count") && !AlertCadence.EventWindowAlerts.ContainsKey(a.Id))
                    problems.Add($"{a.Id}: ships queryMode {a.QueryMode}, a windowed reader, but is not declared in AlertCadence.EventWindowAlerts");

            Assert.True(problems.Count == 0, "event windows: " + string.Join(Environment.NewLine, problems));
        }

        /// <summary>
        /// Gate finding F-G1 (fix round 2): the two handlers that cannot run offline are held by their syntax tree.
        /// ScanErrorLogAsync must declare its SQL from exactly one ExecutedTextFor(alert) call, call
        /// BuildErrorLogScanSql nowhere, and pass that variable to every RunAlertQueryAsync it makes;
        /// CountDeadlocksAsync must make exactly one Observe call whose window argument is
        /// TimeSpan.FromSeconds(EventWindowSeconds(alert)). Reads Roslyn's tree of the source file, not characters.
        /// </summary>
        [Fact]
        public void The_handlers_read_their_window_only_through_EventWindowSeconds()
        {
            var path = System.IO.Path.Combine(RawPassedScan.RepoRoot().FullName, "Data", "Services", "AlertEvaluationService.cs");
            var root = CSharpSyntaxTree.ParseText(System.IO.File.ReadAllText(path)).GetCompilationUnitRoot();
            var problems = HandlerWiringProblems(root);
            foreach (var p in problems) _out.WriteLine(p);
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        internal static List<string> HandlerWiringProblems(Microsoft.CodeAnalysis.SyntaxNode root)
        {
            var problems = new List<string>();
            MethodDeclarationSyntax? Method(string name)
            {
                var found = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == name).ToList();
                if (found.Count != 1) problems.Add($"{name}: {found.Count} declarations in AlertEvaluationService.cs; exactly one is read");
                return found.Count == 1 ? found[0] : null;
            }
            static string? Called(InvocationExpressionSyntax i) => i.Expression switch
            {
                IdentifierNameSyntax n => n.Identifier.ValueText,
                MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
                _ => null,
            };
            static bool IsAlertArg(ArgumentSyntax a) => a.Expression is IdentifierNameSyntax { Identifier.ValueText: "alert" };

            if (Method("ScanErrorLogAsync") is { } scan)
            {
                var calls = scan.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
                if (calls.Any(c => Called(c) == "BuildErrorLogScanSql"))
                    problems.Add("ScanErrorLogAsync calls BuildErrorLogScanSql directly; it must take its SQL from ExecutedTextFor(alert) (the window follows EventWindowSeconds)");
                var declared = scan.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                    .Where(v => v.Initializer?.Value is InvocationExpressionSyntax i && Called(i) == "ExecutedTextFor"
                                && i.ArgumentList.Arguments.Count == 1 && IsAlertArg(i.ArgumentList.Arguments[0]))
                    .ToList();
                if (declared.Count != 1)
                    problems.Add($"ScanErrorLogAsync declares its SQL from ExecutedTextFor(alert) {declared.Count} times; exactly once");
                var runs = calls.Where(c => Called(c) == "RunAlertQueryAsync").ToList();
                if (runs.Count == 0) problems.Add("ScanErrorLogAsync makes no RunAlertQueryAsync call, so what it runs cannot be read");
                foreach (var r in runs)
                {
                    var args = r.ArgumentList.Arguments;
                    if (declared.Count != 1 || args.Count < 3 || args[2].Expression is not IdentifierNameSyntax id
                        || id.Identifier.ValueText != declared[0].Identifier.ValueText)
                        problems.Add($"ScanErrorLogAsync runs [{r}], not the variable it took from ExecutedTextFor(alert)");
                }
            }

            if (Method("CountDeadlocksAsync") is { } dead)
            {
                var observes = dead.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(c => Called(c) == "Observe").ToList();
                if (observes.Count != 1) problems.Add($"CountDeadlocksAsync makes {observes.Count} Observe calls; exactly one is read");
                foreach (var o in observes)
                {
                    var args = o.ArgumentList.Arguments;
                    var ok = args.Count == 4
                        && args[3].Expression is InvocationExpressionSyntax from && Called(from) == "FromSeconds"
                        && from.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "TimeSpan" } }
                        && from.ArgumentList.Arguments.Count == 1
                        && from.ArgumentList.Arguments[0].Expression is InvocationExpressionSyntax ew && Called(ew) == "EventWindowSeconds"
                        && ew.ArgumentList.Arguments.Count == 1 && IsAlertArg(ew.ArgumentList.Arguments[0]);
                    if (!ok) problems.Add($"CountDeadlocksAsync observes with [{o}]; its window must be TimeSpan.FromSeconds(EventWindowSeconds(alert))");
                }
            }
            return problems;
        }

        /// <summary>Each way the window reader says no, and the shapes it reads.</summary>
        [Theory]
        [InlineData("SELECT COUNT(*) FROM t WHERE x > DATEADD(SECOND, -3660, GETDATE())", true, "3660")]
        [InlineData("SELECT COUNT(*) FROM t WHERE DATEADD(SECOND, -960, GETDATE()) <= x", true, "960")]
        [InlineData("DECLARE @f DATETIME = DATEADD(SECOND,-960,GETDATE()), @t DATETIME = GETDATE(); SELECT 1", false, "960")]
        [InlineData("SELECT COUNT(*) FROM t WHERE x > DATEADD(MINUTE, -5, GETDATE())", true, "null")]                // a unit other than SECOND
        [InlineData("SELECT COUNT(*) FROM t WHERE x > GETDATE() - 1", true, "null")]                                  // no DATEADD at all
        [InlineData("SELECT COUNT(*) FROM t WHERE x > DATEADD(SECOND, -60, GETDATE()) OR y > DATEADD(SECOND, -60, GETDATE())", true, "null")] // two
        [InlineData("SELECT COUNT(*) FROM t WHERE x > DATEADD(SECOND, -@n, GETDATE())", true, "null")]               // computed
        [InlineData("SELECT COUNT(*) FROM t WHERE x > DATEADD(SECOND, 60, GETDATE())", true, "null")]                // forward, not back
        [InlineData("SELECT DATEADD(SECOND, -60, GETDATE())", true, "null")]                                          // not in a comparison
        [InlineData("SELECT COUNT(*) FROM t WHERE x < DATEADD(SECOND, -60, GETDATE())", true, "null")]               // an upper bound, not a window
        public void The_window_reader_reads_only_one_literal_seconds_window(string sql, bool requireComparison, string expected)
        {
            var seconds = ReadWindow(sql, requireComparison, out var problem);
            _out.WriteLine(problem ?? "read");
            Assert.Equal(expected, seconds?.ToString() ?? "null");
        }

        private static AlertDefinition Sentinel(AlertDefinition a) =>
            new() { Id = a.Id, Name = a.Name, QueryMode = a.QueryMode, FrequencySeconds = SentinelFrequencySeconds };

        /// <summary>Null when DeadlockCounterWindow, given <paramref name="window"/>, keeps a sample one period and one
        /// tick old as the baseline and prunes one older than the window; else the reason.</summary>
        private static string? DeadlockWindowKeepsOnePeriod(int period, int window)
        {
            var w = new DeadlockCounterWindow();
            var t0 = new DateTime(2026, 10, 26, 0, 0, 0, DateTimeKind.Utc);
            var span = TimeSpan.FromSeconds(window);
            w.Observe("s", 10, t0, span);
            var next = w.Observe("s", 13, t0.AddSeconds(period + 30), span);
            if (next.Count != 3) return $"a sample {period + 30} s old was not the baseline of a {window} s window (count {next.Count?.ToString() ?? next.NotMeasuredReason})";
            var gap = w.Observe("s", 20, t0.AddSeconds(period + 30 + window + 1), span);
            if (gap.Count != null) return $"a sample {window + 1} s old was still used by a {window} s window";
            return null;
        }

        // ── the reader ──────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The window of <paramref name="sql"/>, in seconds: its ONE DATEADD whose third argument is GETDATE(), which
        /// must be DATEADD(SECOND, -n, GETDATE()) with n an integer literal. With <paramref name="requireComparison"/>
        /// it must also be the lower bound of a comparison (x &gt; it, x &gt;= it, or it &lt; x, it &lt;= x). Null, with
        /// the reason, for no match, more than one, another unit, a computed or forward n, or no such comparison.
        /// </summary>
        internal static int? ReadWindow(string sql, bool requireComparison, out string? problem)
        {
            var script = AlertQueryCensusSource.Parse(sql, out var errors);
            if (script == null || errors.Count > 0) { problem = "does not parse: " + AlertQueryCensusSource.DescribeParseErrors(errors); return null; }
            var c = new Collector();
            script.Accept(c);
            if (c.Windows.Count != 1) { problem = $"{c.Windows.Count} DATEADD(..., GETDATE()) calls; exactly one is the window"; return null; }
            var window = c.Windows[0];
            var seconds = ReadDateAddSeconds(window, out problem);
            if (seconds == null) return null;
            if (requireComparison && !c.LowerBounds.Contains(window))
            {
                problem = "the DATEADD is not the lower bound of a > or >= comparison";
                return null;
            }
            return seconds;
        }

        /// <summary>n for DATEADD(SECOND, -n, GETDATE()) with n a positive integer literal; else null and the reason.
        /// Also read by ErrorLogScanWrapperCensusTests rule (vii).</summary>
        internal static int? ReadDateAddSeconds(FunctionCall f, out string? problem)
        {
            problem = null;
            if (!string.Equals(f.FunctionName?.Value, "DATEADD", StringComparison.OrdinalIgnoreCase) || f.Parameters.Count != 3)
            { problem = "not a three-argument DATEADD"; return null; }
            if (!IsGetDate(f.Parameters[2])) { problem = "its third argument is not GETDATE()"; return null; }
            var unit = (f.Parameters[0] as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers;
            if (unit == null || unit.Count != 1 || !string.Equals(unit[0].Value, "SECOND", StringComparison.OrdinalIgnoreCase))
            { problem = "its unit is not SECOND"; return null; }
            string? digits = f.Parameters[1] switch
            {
                UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral i } => i.Value,
                IntegerLiteral { Value: var v } when v.StartsWith("-", StringComparison.Ordinal) => v.Substring(1),
                _ => null,
            };
            if (digits == null || !int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) || n <= 0)
            { problem = "its number is not a negative integer literal (a window reaches back)"; return null; }
            return n;
        }

        private static bool IsGetDate(ScalarExpression e) =>
            e is FunctionCall g && g.CallTarget == null && g.Parameters.Count == 0
            && string.Equals(g.FunctionName?.Value, "GETDATE", StringComparison.OrdinalIgnoreCase);

        private static bool IsWindowCall(ScalarExpression? e) =>
            e is FunctionCall f && string.Equals(f.FunctionName?.Value, "DATEADD", StringComparison.OrdinalIgnoreCase)
            && f.Parameters.Count == 3 && IsGetDate(f.Parameters[2]);

        private sealed class Collector : TSqlFragmentVisitor
        {
            public readonly List<FunctionCall> Windows = new();
            public readonly HashSet<FunctionCall> LowerBounds = new();

            public override void ExplicitVisit(FunctionCall node)
            {
                if (IsWindowCall(node)) Windows.Add(node);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(BooleanComparisonExpression node)
            {
                var t = node.ComparisonType;
                if ((t is BooleanComparisonType.GreaterThan or BooleanComparisonType.GreaterThanOrEqualTo) && IsWindowCall(node.SecondExpression))
                    LowerBounds.Add((FunctionCall)node.SecondExpression);
                if ((t is BooleanComparisonType.LessThan or BooleanComparisonType.LessThanOrEqualTo) && IsWindowCall(node.FirstExpression))
                    LowerBounds.Add((FunctionCall)node.FirstExpression);
                base.ExplicitVisit(node);
            }
        }
    }
}
