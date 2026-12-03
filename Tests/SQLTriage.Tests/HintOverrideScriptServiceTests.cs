/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Services;
using Xunit;
using static SQLTriage.Data.Services.HintOverrideScriptService;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The "cancel a hard-coded FAST n hint" generator (lane hint-override, stage 1, A3 + A4). Every script is read
    /// back through the ScriptDom syntax tree (TSql160Parser): EXEC statements, their named and positional
    /// arguments, column references and batches. Nothing here matches characters in the script.
    ///
    /// <para><b>SYNTHETIC DATA.</b> Every Query Store row below is HAND-BUILT for these tests (Regular, Aborted and
    /// Exception rows, wait categories). No rig can produce an Aborted row without a write (a cancelled query in a
    /// Query Store database), so these tests pin the verdict's arithmetic and text. The one exception is
    /// <see cref="R2_1_the_real_query_890_on_OLD2017_is_too_little_cancelled_time"/>, whose rows are REAL (OLD2017).</para>
    ///
    /// <para>Guards: G1 (I-3) <see cref="G1_the_from_handle_guide_is_dropped_before_any_guide_is_created_and_every_created_guide_has_null_hints"/>;
    /// G2 (I-2) <see cref="G2_verify_matches_the_plan_cache_by_query_plan_hash_and_never_by_query_hash"/>;
    /// G3 (I-4) <see cref="G3_a_network_io_or_lock_verdict_emits_no_fix_anywhere"/>;
    /// G4 (I-8, L2) <see cref="G4_every_guide_name_starts_SQLT_and_the_undo_drops_the_name_the_fix_created"/>;
    /// fix round 1: G2b (I-2) <see cref="G2b_no_fix_or_verify_section_references_query_hash_and_the_fix_matches_the_cache_by_statement_sql_handle"/>,
    /// FX1 (I-9) <see cref="FX1_a_guide_named_in_the_plan_xml_refuses_every_route_and_verdict_and_names_the_guide_and_its_hints"/>,
    /// G6 (I-9) <see cref="G6_every_fix_section_stops_itself_first_when_a_plan_guide_already_applies"/>;
    /// fix round 2: R2-1 <see cref="R2_1_each_branch_gives_its_verdict_fix_and_text"/> and
    /// <see cref="R2_1c_the_fix_is_offered_sentence_appears_only_with_a_fix_section"/>,
    /// R2-2 (I-10) <see cref="R2_2_every_plan_cache_read_in_a_fix_or_verify_section_is_limited_to_this_database"/>,
    /// R2-3 (I-10) <see cref="R2_3_every_undo_exec_runs_only_when_run_undo_is_set_to_1"/> and
    /// <see cref="R2_3_the_query_store_undo_clears_only_the_hint_this_script_set"/>,
    /// R2-6 <see cref="R2_6_a_database_name_with_a_control_character_is_refused_before_rendering"/>.</para>
    /// </summary>
    public class HintOverrideScriptServiceTests
    {
        private const string FastTenText = "(@g int)SELECT id, grp, pad FROM dbo.T WHERE grp < @g ORDER BY grp OPTION (FAST 10)";

        private static readonly string[] WriteProcedures =
        {
            "sp_create_plan_guide", "sp_create_plan_guide_from_handle", "sp_control_plan_guide",
            "sp_query_store_set_hints", "sp_query_store_clear_hints",
        };

        // SYNTHETIC: one hour of cancelled runs is 3,600,000 ms. The cancelled runs last 6,000,000 ms (1.67 h);
        // abortedCpuMs is their average CPU per run, so 50,000 is 83% of their time and 1,000 is 1.6%.
        private static RunRow[] CancelsDominate(double abortedCpuMs = 50_000.0) => new[]
        {
            new RunRow("Regular", 1000, 40.0, 30.0),
            new RunRow("Aborted", 100, 60_000.0, abortedCpuMs),
            new RunRow("Exception", 2, 1_000.0, 900.0),
        };

        // SYNTHETIC: 5,000,000 ms is 83% of the cancelled runs' 6,000,000 ms.
        private static WaitRow[] AbortedWaits(string main) => new[]
        {
            new WaitRow("Aborted", main, 5_000_000),
            new WaitRow("Aborted", "Memory", 1_000),
            new WaitRow("Regular", "CPU", 9_000_000),   // completed runs' waits never decide the verdict
        };

        /// <summary>SYNTHETIC facts. mainWait "CPU" means the cancelled runs were busy on the server (CPU 83% of their
        /// time, fix offered); any other category leaves CPU at 1.6% so that wait decides (R2-1).</summary>
        private static HintOverrideFacts Facts(int major, string mainWait = "CPU", Func<HintOverrideFacts, HintOverrideFacts>? change = null)
        {
            var f = new HintOverrideFacts
            {
                ServerName = @"MSI\SYNTHETIC", Database = "AppDb", QueryId = 2208956, PlanId = 1562943,
                ProductMajor = major, EngineEdition = 3, QueryText = FastTenText, ParameterizationType = "User",
                ObjectId = 0, PlanBelongsToQuery = true, QueryStoreState = "READ_WRITE",
                Runs = CancelsDominate(mainWait == "CPU" ? 50_000.0 : 1_000.0),
                WaitSplitAvailable = major >= 14, Waits = major >= 14 ? AbortedWaits(mainWait) : Array.Empty<WaitRow>(),
            };
            return change is null ? f : change(f);
        }

        private static HintOverrideResult RenderAt(HintOverrideFacts f) => Render(f, new DateTime(2026, 9, 29, 12, 0, 0, DateTimeKind.Utc));

        // ── ScriptDom helpers ────────────────────────────────────────────────

        private static TSqlScript Parse(string script)
        {
            var tree = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(script), out var errors);
            Assert.True(errors.Count == 0, "the generated script must parse: " + string.Join("; ", errors.Select(e => $"line {e.Line}: {e.Message}")));
            return (TSqlScript)tree;
        }

        private sealed class Collector<T> : TSqlFragmentVisitor where T : TSqlFragment
        {
            public readonly List<T> Found = new();
            public override void Visit(TSqlFragment node)
            {
                if (node is T t) Found.Add(t);
                base.Visit(node);
            }
        }

        private static List<T> All<T>(TSqlFragment tree) where T : TSqlFragment
        {
            var c = new Collector<T>();
            tree.Accept(c);
            return c.Found;
        }

        private sealed record Exec(string Proc, IReadOnlyList<ExecuteParameter> Args, int Offset)
        {
            public ScalarExpression? Named(string name) =>
                Args.FirstOrDefault(a => string.Equals(a.Variable?.Name, name, StringComparison.OrdinalIgnoreCase))?.ParameterValue;
            public ScalarExpression? At(int i) => i < Args.Count && Args[i].Variable is null ? Args[i].ParameterValue : null;
        }

        /// <summary>Every EXEC of a named procedure, in document order.</summary>
        private static List<Exec> Execs(TSqlFragment tree) =>
            All<ExecuteStatement>(tree)
                .Select(e => e.ExecuteSpecification.ExecutableEntity)
                .OfType<ExecutableProcedureReference>()
                .Where(p => p.ProcedureReference?.ProcedureReference?.Name is not null)
                .Select(p => new Exec(p.ProcedureReference.ProcedureReference.Name.BaseIdentifier.Value, p.Parameters.ToList(), p.StartOffset))
                .OrderBy(e => e.Offset)
                .ToList();

        private static string? Str(ScalarExpression? e) => (e as StringLiteral)?.Value;

        private static string? Num(ScalarExpression? e) => (e as IntegerLiteral)?.Value;

        // ── G1 (I-3) ─────────────────────────────────────────────────────────

        [Fact]
        public void G1_the_from_handle_guide_is_dropped_before_any_guide_is_created_and_every_created_guide_has_null_hints()
        {
            var r = RenderAt(Facts(14));
            Assert.Equal(ScriptRoute.PlanGuide, r.Route);
            var tree = Parse(r.Script!);
            Assert.Equal(5, tree.Batches.Count);   // USE, diagnose, fix, verify, undo
            var fix = Execs(tree.Batches[2]);

            var fromHandle = fix.Where(e => e.Proc == "sp_create_plan_guide_from_handle").ToList();
            Assert.Single(fromHandle);
            foreach (var fh in fromHandle)
            {
                var name = Str(fh.Named("@name"));
                Assert.NotNull(name);
                var later = fix.Where(e => e.Offset > fh.Offset).ToList();
                var drop = later.FindIndex(e => e.Proc == "sp_control_plan_guide"
                    && string.Equals(Str(e.At(0)), "DROP", StringComparison.OrdinalIgnoreCase) && Str(e.At(1)) == name);
                var create = later.FindIndex(e => e.Proc == "sp_create_plan_guide");
                Assert.True(drop >= 0, $"the from-handle guide {name} is never dropped in the fix section: it would FORCE the current plan");
                Assert.True(create < 0 || drop < create, $"a guide is created before the from-handle guide {name} is dropped");
            }

            var creates = Execs(tree).Where(e => e.Proc == "sp_create_plan_guide").ToList();
            Assert.Single(creates);
            Assert.All(creates, c => Assert.IsType<NullLiteral>(c.Named("@hints")));
        }

        [Fact]
        public void G1_the_query_store_route_creates_no_plan_guide_at_all()
        {
            var r = RenderAt(Facts(16));
            Assert.Equal(ScriptRoute.QueryStoreHint, r.Route);
            var execs = Execs(Parse(r.Script!));
            Assert.DoesNotContain(execs, e => e.Proc.StartsWith("sp_create_plan_guide", StringComparison.OrdinalIgnoreCase));
            var set = Assert.Single(execs, e => e.Proc == "sp_query_store_set_hints");
            // M5: the proved 2022 hint text (probe D1), and it replaces the whole OPTION clause.
            Assert.Equal("OPTION(USE HINT('DISABLE_OPTIMIZER_ROWGOAL'))", Str(set.Named("@query_hints")));
        }

        // ── G2 (I-2) ─────────────────────────────────────────────────────────

        [Theory]
        [InlineData(14)]
        [InlineData(16)]
        public void G2_verify_matches_the_plan_cache_by_query_plan_hash_and_never_by_query_hash(int major)
        {
            var tree = Parse(RenderAt(Facts(major)).Script!);
            var verify = tree.Batches[3];
            var columns = All<ColumnReferenceExpression>(verify)
                .Select(c => c.MultiPartIdentifier?.Identifiers.Last().Value)
                .ToList();
            Assert.Contains("query_plan_hash", columns);
            Assert.DoesNotContain("query_hash", columns);
        }

        // ── G2b (I-2, fix round 1) ───────────────────────────────────────────

        private static List<string?> Columns(TSqlFragment f) =>
            All<ColumnReferenceExpression>(f).Select(c => c.MultiPartIdentifier?.Identifiers.Last().Value).ToList();

        private static bool IsColumn(ScalarExpression? e, string name) =>
            e is ColumnReferenceExpression c && c.MultiPartIdentifier?.Identifiers.Last().Value == name;

        private static bool Assigns(SelectStatement s, string variable) =>
            s.QueryExpression is QuerySpecification qs
            && qs.SelectElements.OfType<SelectSetVariable>().Any(v => v.Variable.Name == variable);

        private static bool IsTable(NamedTableReference t, string name) =>
            string.Equals(t.SchemaObject.BaseIdentifier.Value, name, StringComparison.OrdinalIgnoreCase);

        [Theory]
        [InlineData(14)]
        [InlineData(16)]
        public void G2b_no_fix_or_verify_section_references_query_hash_and_the_fix_matches_the_cache_by_statement_sql_handle(int major)
        {
            // FX1 (client evidence, 2026-09-30): a guide that already stripped the hint moved the cache's query_hash
            // away from Query Store's, and a lookup joined on it found no row. The verify join (G2) keeps query_plan_hash.
            var tree = Parse(RenderAt(Facts(major)).Script!);
            Assert.Equal(5, tree.Batches.Count);
            foreach (var i in new[] { 2, 3 })
                Assert.DoesNotContain("query_hash", Columns(tree.Batches[i]));

            var fix = tree.Batches[2];
            Assert.Contains(All<BooleanComparisonExpression>(fix), b =>
                IsColumn(b.FirstExpression, "statement_sql_handle") && IsColumn(b.SecondExpression, "statement_sql_handle"));
            if (major < 16)
            {
                var lookup = All<SelectStatement>(fix).Single(s => Assigns(s, "@ph"));
                Assert.Contains(All<NamedTableReference>(lookup), t => IsTable(t, "dm_exec_query_stats"));
                Assert.Single(All<BooleanComparisonExpression>(lookup), b =>
                    IsColumn(b.FirstExpression, "statement_sql_handle") && IsColumn(b.SecondExpression, "statement_sql_handle"));
            }
        }

        // ── FX1 and G6 (I-9, fix round 1) ────────────────────────────────────

        private const string ShowplanNs = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

        // SYNTHETIC: a minimal showplan document; {0} = extra StmtSimple attributes. The attribute names are the ones
        // the client's 2017 plan carried (PlanGuideDB, PlanGuideName); the values here are made up.
        private static string PlanXml(string stmtAttrs) => $@"<?xml version=""1.0"" encoding=""utf-16""?>
<ShowPlanXML xmlns=""{ShowplanNs}"" Version=""1.5"" Build=""14.0.2130.4"">
  <BatchSequence><Batch><Statements>
    <StmtSimple StatementText=""SELECT id FROM dbo.T WHERE grp &lt; @g OPTION (FAST 10)"" StatementId=""1"" StatementCompId=""1"" StatementType=""SELECT"" StatementSubTreeCost=""0.5""{stmtAttrs}>
      <QueryPlan CachedPlanSize=""16"">
        <RelOp NodeId=""0"" PhysicalOp=""Nested Loops"" LogicalOp=""Inner Join"" EstimateRows=""10"" EstimatedTotalSubtreeCost=""0.5"">
          <NestedLoops Optimized=""0"" />
        </RelOp>
      </QueryPlan>
    </StmtSimple>
  </Statements></Batch></BatchSequence>
</ShowPlanXML>";

        [Fact]
        public void FX1_a_guide_named_in_the_plan_xml_refuses_every_route_and_verdict_and_names_the_guide_and_its_hints()
        {
            var (name, db) = ExistingGuideInPlanXml(PlanXml(@" PlanGuideDB=""AppDb"" PlanGuideName=""PG strip FAST 10"""));
            Assert.Equal("PG strip FAST 10", name);
            Assert.Equal("AppDb", db);
            Assert.Null(ExistingGuideInPlanXml(PlanXml("")).Name);
            Assert.Null(ExistingGuideInPlanXml(null).Name);

            const string OtherHintsText = "(@g int)SELECT id FROM dbo.T WHERE grp < @g OPTION (FAST 10, MAXDOP 1)";
            foreach (var major in new[] { 14, 16 })
            foreach (var wait in new[] { "CPU", "Network IO" })
            foreach (var text in new[] { FastTenText, OtherHintsText })
            foreach (var hints in new string?[] { null, "OPTION (MAXDOP 1)" })
            {
                var r = RenderAt(Facts(major, wait, f => f with
                {
                    QueryText = text, ExistingPlanGuide = name, ExistingPlanGuideDatabase = db,
                    ExistingPlanGuideHints = hints, ExistingPlanGuideHintsRead = true, ExistingPlanGuideDisabled = false,
                }));
                var where = $"{major} / {wait} / {text} / {hints ?? "NULL"}";
                Assert.True(r.Script is null, $"{where}: a script was built while a plan guide applies");
                Assert.Equal(ScriptRoute.None, r.Route);
                Assert.NotNull(r.Diagnosis);   // the verdict still shows beside the refusal (I-4)
                Assert.StartsWith("A plan guide already applies to this statement: PG strip FAST 10, in database AppDb.", r.RefusalText, StringComparison.Ordinal);
                Assert.Contains(hints is null ? "Its hints: none." : "Its hints: OPTION (MAXDOP 1)", r.RefusalText, StringComparison.Ordinal);
            }

            var unread = RenderAt(Facts(14, change: f => f with { ExistingPlanGuide = name }));
            Assert.Null(unread.Script);
            Assert.Contains("could not read its hints", unread.RefusalText, StringComparison.Ordinal);

            var usePlan = RenderAt(Facts(14, change: f => f with
            {
                ExistingPlanGuide = name, ExistingPlanGuideHintsRead = true,
                ExistingPlanGuideHints = $"<ShowPlanXML xmlns=\"{ShowplanNs}\">" + new string('x', 5000),
            }));
            Assert.Contains("USE PLAN", usePlan.RefusalText, StringComparison.Ordinal);
            Assert.DoesNotContain("xxxxxxxxxx", usePlan.RefusalText, StringComparison.Ordinal);

            var longHints = "OPTION (" + string.Join(", ", Enumerable.Repeat("MAXDOP 1", 60)) + ")";
            var cut = RenderAt(Facts(14, change: f => f with { ExistingPlanGuide = name, ExistingPlanGuideHintsRead = true, ExistingPlanGuideHints = longHints }));
            Assert.Contains($"the first {GuideHintsShown} of {longHints.Length} characters", cut.RefusalText, StringComparison.Ordinal);
            Assert.DoesNotContain(longHints, cut.RefusalText, StringComparison.Ordinal);
            Assert.All(new[] { unread.RefusalText!, usePlan.RefusalText!, cut.RefusalText! }, t => Assert.DoesNotContain("—", t, StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(14)]
        [InlineData(15)]
        [InlineData(16)]
        public void G6_every_fix_section_stops_itself_first_when_a_plan_guide_already_applies(int major)
        {
            // sp_create_plan_guide_from_handle created a SECOND plan-forcing guide on a statement a guide already
            // covered (PROVED on 2025, meta stmt-handle-proof.AG2.out), so the section must check before any write.
            var r = RenderAt(Facts(major));
            Assert.NotEqual(ScriptRoute.None, r.Route);
            var fix = Parse(r.Script!).Batches[2];
            var firstWrite = Execs(fix).First(e => WriteProcedures.Contains(e.Proc, StringComparer.OrdinalIgnoreCase)).Offset;

            var assigns = All<SelectStatement>(fix).Where(s => Assigns(s, "@existing_guide")).ToList();
            Assert.DoesNotContain(All<SetVariableStatement>(fix), s => s.Variable.Name == "@existing_guide");

            // 1. sys.plan_guides by text, before any plan-cache reference.
            var fromGuides = assigns.Where(a => All<NamedTableReference>(a).Any(t => IsTable(t, "plan_guides"))).ToList();
            Assert.NotEmpty(fromGuides);
            var firstCache = All<NamedTableReference>(fix).Where(t => IsTable(t, "dm_exec_query_stats")).Min(t => t.StartOffset);
            Assert.True(fromGuides.Min(a => a.StartOffset) < firstCache, "the fix section reads the plan cache before it looks in sys.plan_guides");

            // 2. A PlanGuideName read from plan XML.
            Assert.Contains(assigns, a => All<FunctionCall>(a).Any(f =>
                string.Equals(f.FunctionName.Value, "value", StringComparison.OrdinalIgnoreCase)
                && f.Parameters.Count == 2 && f.Parameters[0] is StringLiteral xp
                && xp.Value.Contains("@PlanGuideName", StringComparison.Ordinal)));

            // 3. Every assignment is inside TRY, and CATCH records the failure.
            var tries = All<TryCatchStatement>(fix);
            var inTry = tries.SelectMany(tc => All<SelectStatement>(tc.TryStatements)).ToList();
            Assert.All(assigns, a => Assert.Contains(a, inTry));
            Assert.Contains(tries.SelectMany(tc => All<SetVariableStatement>(tc.CatchStatements)), s => s.Variable.Name == "@check_error");

            // 4. A stop on each (severity 16 and RETURN), after the last assignment and before the first write.
            var lastAssignEnd = assigns.Max(a => a.StartOffset + a.FragmentLength);
            foreach (var variable in new[] { "@check_error", "@existing_guide" })
            {
                var stop = Assert.Single(All<IfStatement>(fix), i =>
                    i.Predicate is BooleanIsNullExpression { IsNot: true, Expression: VariableReference v } && v.Name == variable);
                Assert.True(stop.StartOffset > lastAssignEnd && stop.StartOffset < firstWrite,
                    $"the stop on {variable} is not between the last guide read and the first write");
                Assert.Contains(All<RaiseErrorStatement>(stop.ThenStatement), e => (e.SecondParameter as IntegerLiteral)?.Value == "16");
                Assert.NotEmpty(All<ReturnStatement>(stop.ThenStatement));
            }
        }

        // ── G3 (I-4) ─────────────────────────────────────────────────────────

        [Theory]
        [InlineData("Network IO", CancelVerdict.AppHeldResults)]
        [InlineData("Lock", CancelVerdict.Blocking)]
        public void G3_a_network_io_or_lock_verdict_emits_no_fix_anywhere(string mainWait, CancelVerdict expected)
        {
            foreach (var major in new[] { 14, 16 })
            {
                var r = RenderAt(Facts(major, mainWait));
                Assert.Equal(expected, r.Diagnosis!.Verdict);
                Assert.Equal(ScriptRoute.None, r.Route);
                Assert.NotNull(r.Script);
                var tree = Parse(r.Script!);
                Assert.Equal(2, tree.Batches.Count);   // USE and diagnose only
                var writes = Execs(tree).Where(e => WriteProcedures.Contains(e.Proc, StringComparer.OrdinalIgnoreCase)).ToList();
                Assert.True(writes.Count == 0, $"{mainWait} on {major}: the script carries {string.Join(", ", writes.Select(w => w.Proc))}");
            }
        }

        [Fact]
        public void G3_the_network_io_verdict_says_do_not_apply_and_names_the_app()
        {
            var r = RenderAt(Facts(14, "Network IO"));
            Assert.StartsWith("Do not apply.", r.VerdictText, StringComparison.Ordinal);
            Assert.Contains("The fix is in the app", r.VerdictText, StringComparison.Ordinal);
        }

        // ── G4 (I-8, L2) ─────────────────────────────────────────────────────

        [Fact]
        public void G4_every_guide_name_starts_SQLT_and_the_undo_drops_the_name_the_fix_created()
        {
            var tree = Parse(RenderAt(Facts(14)).Script!);
            var names = new List<string?>();
            foreach (var e in Execs(tree))
            {
                if (e.Proc is "sp_create_plan_guide" or "sp_create_plan_guide_from_handle") names.Add(Str(e.Named("@name")));
                if (e.Proc == "sp_control_plan_guide") names.Add(Str(e.At(1)));
            }
            Assert.Equal(4, names.Count);   // from-handle, its drop, the guide, the undo's drop
            Assert.All(names, n => Assert.StartsWith("SQLT_", n, StringComparison.Ordinal));

            var created = Str(Execs(tree.Batches[2]).Single(e => e.Proc == "sp_create_plan_guide").Named("@name"));
            var undo = Execs(tree.Batches[4]).Single();
            Assert.Equal("sp_control_plan_guide", undo.Proc);
            Assert.Equal("DROP", Str(undo.At(0)));
            Assert.Equal(created, Str(undo.At(1)));
        }

        [Fact]
        public void G4_the_query_store_undo_clears_the_query_the_fix_set()
        {
            var tree = Parse(RenderAt(Facts(16)).Script!);
            var set = Execs(tree.Batches[2]).Single(e => e.Proc == "sp_query_store_set_hints");
            var clear = Execs(tree.Batches[4]).Single();
            Assert.Equal("sp_query_store_clear_hints", clear.Proc);
            Assert.Equal("2208956", Num(set.Named("@query_id")));
            Assert.Equal(Num(set.Named("@query_id")), Num(clear.Named("@query_id")));
        }

        // ── The verdict (M3, thresholds) ─────────────────────────────────────

        [Fact]
        public void The_cancelled_share_denominator_counts_all_three_execution_types()
        {
            // SYNTHETIC: 1.5 h cancelled, 2 h failed, nothing completed. Aborted over all three is 3/7, under 50%.
            var d = Diagnose(new[]
            {
                new RunRow("Aborted", 90, 60_000.0, 1_000.0),
                new RunRow("Exception", 120, 60_000.0, 1_000.0),
            }, true, AbortedWaits("CPU"));
            Assert.Equal(90.0 / 210.0, d.CancelledShare!.Value, 6);
            Assert.Equal(CancelVerdict.CancelsDoNotDominate, d.Verdict);
            Assert.Equal(120, d.FailedRuns);
            // Nothing completed, so the branch 3 text must not claim the completed runs carry most of the time.
            Assert.Equal("Cancelled runs are 42.8% of this query's time; completed runs are 0.0% of it and failed runs the rest.",
                VerdictText(d, "1"));
        }

        [Fact]
        public void The_thresholds_are_named_constants()
        {
            Assert.Equal(0.50, CancelledShareThreshold);
            Assert.Equal(TimeSpan.FromHours(1), CancelledDurationFloor);
            Assert.Equal(0.50, ExplainedShare);

            // Exactly 50% of all time and exactly 1 h: cancels dominate, and Network IO at 55.5% of it decides.
            var edge = Diagnose(new[] { new RunRow("Regular", 60, 60_000.0, 100.0), new RunRow("Aborted", 60, 60_000.0, 100.0) }, true,
                new[] { new WaitRow("Aborted", "Network IO", 2_000_000) });
            Assert.Equal(CancelVerdict.AppHeldResults, edge.Verdict);
        }

        // ── R2-1 (fix round 2): the re-designed verdict, one row per branch ─

        /// <summary>SYNTHETIC rows, one per branch of the brief's R2-1, with the exact text each prints. D is the
        /// cancelled runs' duration; the cancelled runs of the dominate rows last 100 x 60,000 = 6,000,000 ms.</summary>
        public static IEnumerable<object[]> BranchTable() => new[]
        {
            // Branch 3 (the verifier's V2): 45%, 200 h, Network IO everywhere. Judged on the completed runs.
            new object[] { "3 share under half", new[] { new RunRow("Regular", 100_000, 8_800.0, 100.0), new RunRow("Aborted", 12_000, 60_000.0, 1_000.0) }, true,
                new[] { new WaitRow("Aborted", "Network IO", 700_000_000) }, CancelVerdict.CancelsDoNotDominate, true,
                "Cancelled runs are 45.0% of this query's time; the completed runs carry most of it." },
            // Branch 2 (V1): 98% of the time, 59 min.
            new object[] { "2 too little", new[] { new RunRow("Regular", 1000, 60.0, 50.0), new RunRow("Aborted", 59, 60_000.0, 100.0) }, true,
                new[] { new WaitRow("Aborted", "Network IO", 3_000_000) }, CancelVerdict.TooLittleCancelledTime, false,
                "Too little cancelled time to judge (59.0 min). Cancelled runs are 98.3% of this query's time, and this script weighs cancels only once they add up to 1 h. No fix is offered." },
            // Branch 4, CPU (V13): 100 h cancelled and CPU-bound; waits Network IO 10 s, CPU 1 s. The old verdict said do not apply.
            new object[] { "4 busy", new[] { new RunRow("Regular", 10, 100.0, 90.0), new RunRow("Aborted", 100, 3_600_000.0, 3_500_000.0) }, true,
                new[] { new WaitRow("Aborted", "Network IO", 10_000), new WaitRow("Aborted", "CPU", 1_000) }, CancelVerdict.BusyOnServer, true,
                "Worth trying. Cancelled runs are 99.9% of this query's time (100.0 h). The cancelled runs were busy on the server (CPU 97.2% of their time). They do real work and time out, which is where the FAST n plan loses." },
            // Branch 4, Network IO: 66.6% (4,000,000 of 6,000,000; rounding would print 66.7).
            new object[] { "4 app-side", CancelsDominate(1_000.0), true,
                new[] { new WaitRow("Aborted", "Network IO", 4_000_000) }, CancelVerdict.AppHeldResults, false,
                "Do not apply. Cancelled runs are 99.3% of this query's time (1.6 h). Network IO is 66.6% of their time, and CPU 1.6%. The app read a few rows, held the result open, then cancelled. The server is not slow here. FAST n is doing its job, and removing it can make the first page slower. The fix is in the app: read the rows it needs and close the result." },
            // Branch 4, Lock.
            new object[] { "4 blocking", CancelsDominate(1_000.0), true,
                new[] { new WaitRow("Aborted", "Lock", 4_000_000), new WaitRow("Aborted", "Network IO", 1_000_000) }, CancelVerdict.Blocking, false,
                "Blocking, not the plan. Cancelled runs are 99.3% of this query's time (1.6 h). Lock waits are 66.6% of their time. Removing FAST n will not help. Find the session that holds the locks." },
            // Branch 4, CPU 33.3% + Buffer IO 25% = 58.3%.
            new object[] { "4 real work", CancelsDominate(20_000.0), true,
                new[] { new WaitRow("Aborted", "Buffer IO", 1_500_000) }, CancelVerdict.RealWork, true,
                "Worth trying. Cancelled runs are 99.3% of this query's time (1.6 h). CPU and Buffer IO together are 58.3% of their time. The runs do real work and time out, which is where the FAST n plan loses." },
            // Branch 4, nothing reaches half: CPU 10%, Network IO 20%, Lock 10%, Memory 30%, unexplained 30%.
            new object[] { "4 cannot tell", CancelsDominate(6_000.0), true,
                new[] { new WaitRow("Aborted", "Network IO", 1_200_000), new WaitRow("Aborted", "Lock", 600_000), new WaitRow("Aborted", "Memory", 1_800_000) },
                CancelVerdict.CannotTell, false,
                "Cannot tell from Query Store (CPU 10.0%, Network IO 20.0%, Lock 10.0%, unexplained 30.0%). Cancelled runs are 99.3% of this query's time (1.6 h). No fix is offered." },
            // Branch 4, the split exists and Query Store recorded no waits for the cancelled runs.
            new object[] { "4 no waits", CancelsDominate(1_000.0), true, Array.Empty<WaitRow>(), CancelVerdict.CannotTell, false,
                "Cannot tell from Query Store (CPU 1.6%, Network IO 0.0%, Lock 0.0%, unexplained 98.3%). Cancelled runs are 99.3% of this query's time (1.6 h). No fix is offered." },
            // Branch 5, before 2017: CPU decides alone.
            new object[] { "5 busy", CancelsDominate(50_000.0), false, Array.Empty<WaitRow>(), CancelVerdict.BusyOnServer, true,
                "Worth trying. Cancelled runs are 99.3% of this query's time (1.6 h). The cancelled runs were busy on the server (CPU 83.3% of their time). They do real work and time out, which is where the FAST n plan loses." },
            new object[] { "5 cannot tell", CancelsDominate(1_000.0), false, Array.Empty<WaitRow>(), CancelVerdict.CannotTell, false,
                "Cannot tell from Query Store (CPU 1.6%). Cancelled runs are 99.3% of this query's time (1.6 h). SQL Server before 2017 does not record their waits, so SQLTriage cannot tell whether the app or the server caused the cancels. No fix is offered." },
        };

        [Theory]
        [MemberData(nameof(BranchTable))]
        public void R2_1_each_branch_gives_its_verdict_fix_and_text(string branch, RunRow[] runs, bool split, WaitRow[] waits,
            CancelVerdict verdict, bool fix, string text)
        {
            var d = Diagnose(runs, split, waits);
            Assert.True(verdict == d.Verdict, $"branch {branch}: {d.Verdict}");
            Assert.Equal(fix, d.FixOffered);
            Assert.Equal(text, VerdictText(d, "1"));
            Assert.DoesNotContain("The fix is offered", VerdictText(d, "1"), StringComparison.Ordinal);

            // Through Render: a verdict with no fix builds the diagnose sections only.
            var r = RenderAt(Facts(split ? 14 : 13, change: f => f with { Runs = runs, WaitSplitAvailable = split, Waits = waits }));
            Assert.Equal(verdict, r.Diagnosis!.Verdict);
            Assert.Equal(fix ? 5 : 2, Parse(r.Script!).Batches.Count);
            Assert.Equal(fix, r.Route != ScriptRoute.None);
        }

        [Fact]
        public void R2_1_the_real_query_890_on_OLD2017_is_too_little_cancelled_time()
        {
            // REAL, not synthetic: OLD2017 SQLTriagePerfDemo query 890, read by the verifier through the generated
            // diagnose (meta evidence/hint-override-2026-09-29/verify/diag890.OLD2017.out). One Aborted run of
            // 31,456.7 ms, 31,013.3 ms of it CPU; its largest wait is 484 ms. The old verdict said the fix was offered.
            var runs = new[] { new RunRow("Aborted", 1, 31456.7, 31013.3), new RunRow("Regular", 4, 4348.2, 4321.9) };
            var waits = new[]
            {
                new WaitRow("Aborted", "CPU", 484), new WaitRow("Aborted", "Buffer IO", 404), new WaitRow("Aborted", "Memory", 221),
                new WaitRow("Regular", "Buffer IO", 111), new WaitRow("Regular", "Memory", 28), new WaitRow("Regular", "CPU", 25),
            };
            var d = Diagnose(runs, true, waits);
            Assert.Equal(CancelVerdict.TooLittleCancelledTime, d.Verdict);
            Assert.False(d.FixOffered);
            Assert.True(d.CpuShare > 0.98, $"CPU share {d.CpuShare}");
            Assert.Equal("Too little cancelled time to judge (0.5 min). Cancelled runs are 64.3% of this query's time, and this script weighs cancels only once they add up to 1 h. No fix is offered.",
                VerdictText(d, "890"));
        }

        [Fact]
        public void R2_1_cpu_time_is_judged_before_network_io()
        {
            // SYNTHETIC, a parallel query: CPU time sums across threads, so CPU 70% and Network IO 55% of the same
            // cancelled time can both be recorded. Branch 4 checks C/D first: the runs were busy, so the fix is offered.
            var d = Diagnose(CancelsDominate(42_000.0), true, new[] { new WaitRow("Aborted", "Network IO", 3_300_000) });
            Assert.Equal(CancelVerdict.BusyOnServer, d.Verdict);
            Assert.True(d.FixOffered);
            // And exactly half is enough (>=).
            Assert.Equal(CancelVerdict.BusyOnServer, Diagnose(CancelsDominate(30_000.0), true, Array.Empty<WaitRow>()).Verdict);
        }

        [Fact]
        public void R2_1_ties_break_in_a_fixed_order_whatever_the_input_order()
        {
            // SYNTHETIC: the verifier's V3a/V3b gave two verdicts for one tie, depending on row order.
            var a = new[] { new WaitRow("Aborted", "CPU", 3_000_000), new WaitRow("Aborted", "Network IO", 3_000_000) };
            var b = Enumerable.Reverse(a).ToArray();
            var da = Diagnose(CancelsDominate(1_000.0), true, a);
            var db = Diagnose(CancelsDominate(1_000.0), true, b);
            Assert.Equal(da.Verdict, db.Verdict);
            Assert.Equal(CancelVerdict.AppHeldResults, da.Verdict);
            Assert.Equal("Network IO", da.MainCancelledWait);
            Assert.Equal("Network IO", db.MainCancelledWait);
            Assert.Equal(new[] { "Network IO", "Lock", "Buffer IO", "CPU" }, WaitTieOrder);

            var lockFirst = Diagnose(CancelsDominate(1_000.0), true, new[] { new WaitRow("Aborted", "Buffer IO", 10), new WaitRow("Aborted", "Lock", 10), new WaitRow("Aborted", "Parallelism", 10) });
            Assert.Equal("Lock", lockFirst.MainCancelledWait);
        }

        [Fact]
        public void R2_1_every_cancelled_run_at_0_ms_is_too_little_to_judge()
        {
            // SYNTHETIC (the verifier's V4): 500 cancelled runs, 0 ms recorded. The old text printed "0%".
            var d = Diagnose(new[] { new RunRow("Aborted", 500, 0.0, 0.0) }, true, new[] { new WaitRow("Aborted", "Network IO", 10) });
            Assert.Equal(CancelVerdict.TooLittleCancelledTime, d.Verdict);
            Assert.Null(d.CancelledShare);
            Assert.Equal("Too little cancelled time to judge (0.0 min). Query Store recorded no time for this query's runs, and this script weighs cancels only once they add up to 1 h. No fix is offered.",
                VerdictText(d, "1"));
        }

        [Fact]
        public void R2_1_a_printed_number_is_truncated_and_never_crosses_its_threshold()
        {
            Assert.Equal(29.0, TruncatedPercent(0.29));
            Assert.Equal(49.9, TruncatedPercent(Math.BitDecrement(0.5)));
            Assert.Equal(50.0, TruncatedPercent(0.5));
            Assert.Equal(66.6, TruncatedPercent(2.0 / 3.0));
            for (var i = 0; i < 2000; i++)
            {
                var share = 0.49 + i * 0.00001;
                Assert.True(TruncatedPercent(share) >= 50.0 == share >= CancelledShareThreshold, $"share {share:R} printed {TruncatedPercent(share)}");
            }
            Assert.Equal(0.9, TruncatedTenths(3_599_999.9, 3_600_000));
            Assert.Equal(1.0, TruncatedTenths(3_600_000, 3_600_000));
            Assert.Equal(59.9, TruncatedTenths(3_599_400, 60_000));

            // The verifier's V5 (49.6%, printed "50%") and V6 (0.96 h, printed "1.0 h").
            var v5 = Diagnose(new[] { new RunRow("Regular", 1, 3_657_000.0, 10.0), new RunRow("Aborted", 1, 3_600_000.0, 10.0) }, true, Array.Empty<WaitRow>());
            Assert.Equal(CancelVerdict.CancelsDoNotDominate, v5.Verdict);
            Assert.StartsWith("Cancelled runs are 49.6% of this query's time;", VerdictText(v5, "1"), StringComparison.Ordinal);
            var v6 = Diagnose(new[] { new RunRow("Aborted", 1, 3_456_000.0, 10.0) }, true, Array.Empty<WaitRow>());
            Assert.Equal(CancelVerdict.TooLittleCancelledTime, v6.Verdict);
            Assert.StartsWith("Too little cancelled time to judge (57.6 min).", VerdictText(v6, "1"), StringComparison.Ordinal);
        }

        public static IEnumerable<object[]> RefusalsBesideAFixVerdict() => new[]
        {
            new object[] { 14, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { ExistingPlanGuide = "PG_x", ExistingPlanGuideHintsRead = true }) },
            new object[] { 16, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { ExistingPlanGuide = "PG_x" }) },
            new object[] { 14, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { QueryText = "(@g int)SELECT id FROM dbo.T WHERE grp < @g OPTION (FAST 10, MAXDOP 1)" }) },
            new object[] { 14, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { QueryText = "(@g int)SELECT id FROM dbo.T WHERE grp < @g" }) },
            new object[] { 14, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { ParameterizationType = "None" }) },
            new object[] { 14, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { ObjectId = 7 }) },
            new object[] { 16, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { QueryStoreState = "READ_ONLY" }) },
            new object[] { 16, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { ExistingQueryStoreHint = true }) },
        };

        [Theory]
        [MemberData(nameof(RefusalsBesideAFixVerdict))]
        public void R2_1c_the_fix_is_offered_sentence_appears_only_with_a_fix_section(int major, Func<HintOverrideFacts, HintOverrideFacts> change)
        {
            // G-2 / V-3: the verdict said "The fix is offered" beside a refusal that said no script is offered.
            foreach (var wait in new[] { "CPU", "Buffer IO" })
            {
                var plain = RenderAt(Facts(major, wait));
                Assert.True(plain.Diagnosis!.FixOffered, $"{wait}: the fixture must carry a fix-offering verdict");
                Assert.NotEqual(ScriptRoute.None, plain.Route);
                Assert.EndsWith(FixSentence(plain.Diagnosis.Verdict), plain.VerdictText, StringComparison.Ordinal);

                var refused = RenderAt(Facts(major, wait, change));
                Assert.NotNull(refused.RefusalText);
                Assert.Null(refused.Script);
                Assert.True(refused.Diagnosis!.FixOffered);
                Assert.DoesNotContain("The fix is offered", refused.VerdictText, StringComparison.Ordinal);
                Assert.DoesNotContain("section 3", refused.VerdictText, StringComparison.Ordinal);
            }
        }

        [Fact]
        public void Before_2017_there_is_no_split_so_no_fix_without_cpu_and_no_static_wait_view()
        {
            var r = RenderAt(Facts(13, "Network IO"));
            Assert.Equal(CancelVerdict.CannotTell, r.Diagnosis!.Verdict);
            Assert.Contains("before 2017", r.VerdictText, StringComparison.Ordinal);
            var tree = Parse(r.Script!);
            Assert.DoesNotContain(All<NamedTableReference>(tree), n => n.SchemaObject.BaseIdentifier.Value == "query_store_wait_stats");
            Assert.DoesNotContain(Execs(tree), e => WriteProcedures.Contains(e.Proc, StringComparer.OrdinalIgnoreCase));

            var busy = RenderAt(Facts(13));
            Assert.Equal(CancelVerdict.BusyOnServer, busy.Diagnosis!.Verdict);
            Assert.DoesNotContain(All<NamedTableReference>(Parse(busy.Script!)), n => n.SchemaObject.BaseIdentifier.Value == "query_store_wait_stats");
        }

        [Fact]
        public void The_diagnose_section_is_the_reused_read_only_sql()
        {
            var tree = Parse(RenderAt(Facts(14)).Script!);
            var diagnose = tree.Batches[1];
            Assert.Empty(Execs(diagnose));
            var tables = All<NamedTableReference>(diagnose).Select(n => n.SchemaObject.BaseIdentifier.Value).ToHashSet();
            Assert.Contains("query_store_runtime_stats", tables);
            Assert.Contains("query_store_wait_stats", tables);
            Assert.All(diagnose.Statements, s => Assert.True(s is SelectStatement or DeclareVariableStatement or PredicateSetStatement,
                $"the diagnose section holds a {s.GetType().Name}"));
        }

        // ── Refusals (I-5, H3) ───────────────────────────────────────────────

        [Theory]
        [InlineData("(@g int)SELECT id FROM dbo.T WHERE grp < @g OPTION (FAST 10, MAXDOP 1)", "other hints")]
        [InlineData("(@g int)SELECT id FROM dbo.T WHERE grp < @g", "no OPTION clause")]
        [InlineData("(@g int)SELECT id FROM dbo.T WHERE grp < @g OPTION (MAXDOP 1)", "no FAST n hint")]
        [InlineData("(@g int)SELEC id FRM dbo.T", "could not read")]
        [InlineData("(@g int SELECT id FROM dbo.T OPTION (FAST 10)", "could not read")]
        public void A_clause_other_than_exactly_one_FAST_n_is_refused_with_no_script(string text, string why)
        {
            var r = RenderAt(Facts(14, change: f => f with { QueryText = text }));
            Assert.Null(r.Script);
            Assert.Contains(why, r.RefusalText, StringComparison.Ordinal);
            Assert.NotNull(r.Diagnosis);   // the verdict still shows beside the refusal (I-4)
        }

        [Fact]
        public void The_clause_is_read_from_the_syntax_tree_not_the_characters()
        {
            Assert.Equal(OptionClause.NoOptionClause,
                ReadOptionClause("(@g int)SELECT id FROM dbo.T /* OPTION (FAST 5) */ WHERE grp < @g", out _));
            Assert.Equal(OptionClause.OnlyFast,
                ReadOptionClause("(@p decimal(9,2), @q nvarchar(max))SELECT N'OPTION (MAXDOP 1)' AS s FROM dbo.T WHERE v < @p OPTION (FAST 25)", out var n));
            Assert.Equal(25, n);
        }

        public static IEnumerable<object[]> RouteRefusals() => new[]
        {
            new object[] { 14, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { ParameterizationType = "None" }), "not parameterised" },
            new object[] { 14, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { ParameterizationType = "Forced" }), "not parameterised" },
            new object[] { 14, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { ObjectId = 12345 }), "stored procedure" },
            new object[] { 14, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { ExistingPlanGuide = "PG_existing" }), "already applies" },
            new object[] { 16, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { QueryStoreState = "READ_ONLY" }), "READ_WRITE" },
            new object[] { 16, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { QueryStoreState = null }), "READ_WRITE" },
            new object[] { 16, (Func<HintOverrideFacts, HintOverrideFacts>)(f => f with { ExistingQueryStoreHint = true }), "already has a Query Store hint" },
        };

        [Theory]
        [MemberData(nameof(RouteRefusals))]
        public void A_route_the_script_cannot_serve_is_refused_with_no_script(int major, Func<HintOverrideFacts, HintOverrideFacts> change, string why)
        {
            var r = RenderAt(Facts(major, change: change));
            Assert.Null(r.Script);
            Assert.Contains(why, r.RefusalText, StringComparison.Ordinal);
        }

        [Fact]
        public void No_query_store_before_2016_and_no_runs_mean_no_script()
        {
            Assert.Null(RenderAt(Facts(12)).Script);
            var none = RenderAt(Facts(14, change: f => f with { Runs = Array.Empty<RunRow>() }));
            Assert.Equal(CancelVerdict.NoRuns, none.Diagnosis!.Verdict);
            Assert.Null(none.Script);
            Assert.Null(RenderAt(Facts(14, change: f => f with { PlanBelongsToQuery = false })).Script);
            Assert.Null(RenderAt(Facts(14, change: f => f with { QueryText = null })).Script);
        }

        [Fact]
        public void Azure_sql_takes_the_query_store_route_and_emits_no_USE()
        {
            // Azure SQL Database reports ProductMajorVersion 12 and has the wait split.
            var r = RenderAt(Facts(12, change: f => f with { EngineEdition = 5, WaitSplitAvailable = true, Waits = AbortedWaits("CPU") }));
            Assert.Equal(ScriptRoute.QueryStoreHint, r.Route);
            Assert.DoesNotContain(All<UseStatement>(Parse(r.Script!)), _ => true);
        }

        [Fact]
        public void A_database_name_cannot_break_out_of_its_brackets_or_the_header_comment()
        {
            var r = RenderAt(Facts(14, change: f => f with { Database = "App]Db */ DROP TABLE x; /*" }));
            var tree = Parse(r.Script!);
            var use = Assert.Single(All<UseStatement>(tree));
            Assert.Equal("App]Db */ DROP TABLE x; /*", use.DatabaseName.Value);
            Assert.Empty(All<DropTableStatement>(tree));
        }

        // ── R2-6 (fix round 2) ───────────────────────────────────────────────

        // Kept out of InlineData so no control character reaches a test's display name or the .trx.
        private static readonly string[] ControlCharacterNames =
        {
            "a]]b*/\r\nGO\r\nDROP TABLE x --",   // the verifier's V-7 name
            "App\nDb", "App\rDb", "App\tDb", "App\u0000Db", "App\u0085Db", "App\u2028Db", "App\u2029Db",
        };

        [Fact]
        public void R2_6_a_database_name_with_a_control_character_is_refused_before_rendering()
        {
            foreach (var database in ControlCharacterNames)
            foreach (var major in new[] { 14, 16 })
            {
                var r = RenderAt(Facts(major, change: f => f with { Database = database }));
                Assert.True(r.Script is null, $"a script was rendered for database name #{Array.IndexOf(ControlCharacterNames, database)}");
                Assert.Null(r.Diagnosis);
                Assert.Contains("control character", r.RefusalText, StringComparison.Ordinal);
            }
            Assert.False(HasControlCharacter("App]Db */ DROP TABLE x; /*"));
            Assert.False(HasControlCharacter("\u00DCn\u00EFc\u00F6d\u00E9 Db"));
        }

        // ── R2-2 (fix round 2): plan-cache reads limited to this database ──

        private static IEnumerable<TableReference> DirectTables(TableReference t)
        {
            switch (t)
            {
                case JoinTableReference j:
                    foreach (var x in DirectTables(j.FirstTableReference)) yield return x;
                    foreach (var x in DirectTables(j.SecondTableReference)) yield return x;
                    break;
                case JoinParenthesisTableReference p:
                    foreach (var x in DirectTables(p.Join)) yield return x;
                    break;
                default:
                    yield return t;
                    break;
            }
        }

        private static IEnumerable<BooleanExpression> Conjuncts(BooleanExpression? e)
        {
            switch (e)
            {
                case null: yield break;
                case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } b:
                    foreach (var x in Conjuncts(b.FirstExpression)) yield return x;
                    foreach (var x in Conjuncts(b.SecondExpression)) yield return x;
                    break;
                case BooleanParenthesisExpression p:
                    foreach (var x in Conjuncts(p.Expression)) yield return x;
                    break;
                default:
                    yield return e;
                    break;
            }
        }

        private static bool IsCol(ScalarExpression? e, string alias, string column) =>
            e is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: 2 } ids }
            && string.Equals(ids[0].Value, alias, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ids[1].Value, column, StringComparison.OrdinalIgnoreCase);

        [Theory]
        [InlineData(14, 2, 1)]
        [InlineData(16, 1, 1)]
        public void R2_2_every_plan_cache_read_in_a_fix_or_verify_section_is_limited_to_this_database(int major, int inFix, int inVerify)
        {
            // V-4: sys.dm_exec_query_stats is instance-wide. Every reference to it, read from the syntax tree, must sit
            // directly in a SELECT's FROM that also CROSS APPLYs sys.dm_exec_plan_attributes(<that alias>.plan_handle)
            // and whose WHERE, as a top-level AND, holds attribute = N'dbid' and CONVERT(int, value) = DB_ID().
            var tree = Parse(RenderAt(Facts(major)).Script!);
            foreach (var (batch, expected) in new[] { (2, inFix), (3, inVerify) })
            {
                var section = tree.Batches[batch];
                var total = All<NamedTableReference>(section).Count(t => IsTable(t, "dm_exec_query_stats"));
                Assert.Equal(expected, total);
                var filtered = 0;
                foreach (var spec in All<QuerySpecification>(section))
                {
                    var tables = spec.FromClause?.TableReferences.SelectMany(DirectTables).ToList() ?? new List<TableReference>();
                    foreach (var qs in tables.OfType<NamedTableReference>().Where(t => IsTable(t, "dm_exec_query_stats")))
                    {
                        var alias = qs.Alias?.Value ?? "dm_exec_query_stats";
                        var pa = tables.OfType<SchemaObjectFunctionTableReference>().SingleOrDefault(f =>
                            string.Equals(f.SchemaObject.BaseIdentifier.Value, "dm_exec_plan_attributes", StringComparison.OrdinalIgnoreCase)
                            && f.Parameters.Count == 1 && IsCol(f.Parameters[0], alias, "plan_handle"));
                        Assert.True(pa?.Alias is not null, $"batch {batch}: {alias} is read without sys.dm_exec_plan_attributes({alias}.plan_handle)");
                        var terms = Conjuncts(spec.WhereClause?.SearchCondition).OfType<BooleanComparisonExpression>()
                            .Where(c => c.ComparisonType == BooleanComparisonType.Equals).ToList();
                        Assert.True(terms.Any(c => IsCol(c.FirstExpression, pa!.Alias.Value, "attribute") && c.SecondExpression is StringLiteral { Value: "dbid" }),
                            $"batch {batch}: no {pa!.Alias.Value}.attribute = N'dbid' in the WHERE");
                        Assert.True(terms.Any(c => c.FirstExpression is ConvertCall cc && IsCol(cc.Parameter, pa.Alias.Value, "value")
                                && c.SecondExpression is FunctionCall { Parameters.Count: 0 } fc && string.Equals(fc.FunctionName.Value, "DB_ID", StringComparison.OrdinalIgnoreCase)),
                            $"batch {batch}: no CONVERT(int, {pa.Alias.Value}.value) = DB_ID() in the WHERE");
                        filtered++;
                    }
                }
                Assert.Equal(total, filtered);
            }
        }

        // ── R2-3 (fix round 2): the undo cannot run by accident ─────────────

        private static bool IsRunUndoSet(BooleanExpression p) =>
            p is BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals, FirstExpression: VariableReference v, SecondExpression: IntegerLiteral { Value: "1" } }
            && v.Name == "@run_undo";

        [Theory]
        [InlineData(14)]
        [InlineData(16)]
        public void R2_3_every_undo_exec_runs_only_when_run_undo_is_set_to_1(int major)
        {
            // G-1 / V-5: a whole-file run made the fix and then undid it (PROVED by the gate on AG2).
            var tree = Parse(RenderAt(Facts(major)).Script!);
            var undo = tree.Batches[4];
            var declared = All<DeclareVariableStatement>(undo).SelectMany(d => d.Declarations).Single(d => d.VariableName.Value == "@run_undo");
            Assert.Equal(SqlDataTypeOption.Bit, Assert.IsType<SqlDataTypeReference>(declared.DataType).SqlDataTypeOption);
            Assert.Equal("0", Assert.IsType<IntegerLiteral>(declared.Value).Value);
            Assert.DoesNotContain(All<SetVariableStatement>(tree), s => s.Variable.Name == "@run_undo");
            Assert.DoesNotContain(All<SelectSetVariable>(tree), s => s.Variable.Name == "@run_undo");

            var guarded = All<IfStatement>(undo).Where(i => IsRunUndoSet(i.Predicate))
                .SelectMany(i => All<ExecuteStatement>(i.ThenStatement)).ToList();
            var execs = All<ExecuteStatement>(undo);
            Assert.NotEmpty(execs);
            Assert.All(execs, e => Assert.Contains(e, guarded));

            // No undo procedure is called anywhere else in the file.
            foreach (var i in new[] { 0, 1, 2, 3 })
                Assert.DoesNotContain(Execs(tree.Batches[i]), e => e.Proc == "sp_query_store_clear_hints"
                    || (e.Proc == "sp_control_plan_guide" && Str(e.At(1)) == FinalGuideName(2208956)));
        }

        [Fact]
        public void R2_3_the_query_store_undo_clears_only_the_hint_this_script_set()
        {
            var tree = Parse(RenderAt(Facts(16)).Script!);
            var set = Execs(tree.Batches[2]).Single(e => e.Proc == "sp_query_store_set_hints");
            var hint = Str(set.Named("@query_hints"));
            Assert.Equal(RowGoalHint, hint);

            var clear = All<ExecuteStatement>(tree.Batches[4]).Single();
            var owners = All<IfStatement>(tree.Batches[4]).Where(i => All<ExecuteStatement>(i.ThenStatement).Contains(clear)
                && i.Predicate is ExistsPredicate).ToList();
            var exists = (ExistsPredicate)Assert.Single(owners).Predicate;
            Assert.Contains(All<NamedTableReference>(exists), t => IsTable(t, "query_store_query_hints"));
            var terms = All<BooleanComparisonExpression>(exists);
            Assert.Contains(terms, c => IsColumn(c.FirstExpression, "query_hint_text") && c.SecondExpression is StringLiteral s && s.Value == hint);
            Assert.Contains(terms, c => IsColumn(c.FirstExpression, "query_id") && c.SecondExpression is IntegerLiteral { Value: "2208956" });
        }

        // ── R2-5 (fix round 2): refusal wording per state and route ─────────

        [Fact]
        public void R2_5_a_disabled_guide_is_named_as_disabled_and_the_2022_route_talks_about_query_store_hints()
        {
            var disabled = RenderAt(Facts(14, change: f => f with { ExistingPlanGuide = "PG_off", ExistingPlanGuideHintsRead = true, ExistingPlanGuideDisabled = true }));
            Assert.Null(disabled.Script);
            Assert.StartsWith("A disabled plan guide matches this statement: PG_off.", disabled.RefusalText, StringComparison.Ordinal);
            Assert.DoesNotContain("already applies", disabled.RefusalText, StringComparison.Ordinal);

            var guidePg = RenderAt(Facts(14, change: f => f with { ExistingPlanGuide = "PG_on", ExistingPlanGuideHintsRead = true }));
            var guideQs = RenderAt(Facts(16, change: f => f with { ExistingPlanGuide = "PG_on", ExistingPlanGuideHintsRead = true }));
            Assert.Contains("second guide", guidePg.RefusalText, StringComparison.Ordinal);
            Assert.DoesNotContain("second guide", guideQs.RefusalText, StringComparison.Ordinal);
            Assert.Contains("Query Store hint", guideQs.RefusalText, StringComparison.Ordinal);

            var literalPg = RenderAt(Facts(14, change: f => f with { ParameterizationType = "None" }));
            var literalQs = RenderAt(Facts(16, change: f => f with { ParameterizationType = "None" }));
            Assert.Contains("template guide", literalPg.RefusalText, StringComparison.Ordinal);
            Assert.DoesNotContain("guide", literalQs.RefusalText, StringComparison.Ordinal);
            Assert.Contains("Query Store hints", literalQs.RefusalText, StringComparison.Ordinal);
        }

        [Fact]
        public void Every_string_the_user_reads_has_no_em_dash()
        {
            var texts = new List<string>();
            foreach (var wait in new[] { "CPU", "Network IO", "Lock", "Parallelism" })
            foreach (var major in new[] { 13, 14, 16 })
            {
                var r = RenderAt(Facts(major, wait));
                texts.Add(r.VerdictText);
                if (r.Script is not null) texts.Add(r.Script);
                if (r.RefusalText is not null) texts.Add(r.RefusalText);
            }
            Assert.All(texts, t => Assert.DoesNotContain("—", t, StringComparison.Ordinal));
        }
    }
}
