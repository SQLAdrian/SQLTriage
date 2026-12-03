/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Invariant M5 (critic, lane sp-triage-perf-counter-summaries stage S2, 2026-10-22; brief
    /// history read sends the client NO result set. Its dynamic SELECT over the export table is the source of
    /// <c>INSERT #pcs_hist ... EXEC sp_executesql</c>; a bare <c>EXEC sp_executesql</c> of it would hand the app an extra result
    /// set, and <see cref="SpTriageDbNameQuotingCensusTests"/>' result-set census cannot see it because it does not parse
    /// dynamic text. STRUCTURE (ScriptDom): every <c>EXEC sp_executesql @v</c> whose statement variable is one of the block's
    /// own (<c>@pcs_*</c>) is EITHER the source of an INSERT ... EXEC OR passes at least one OUTPUT parameter (a metadata read
    /// into variables); and exactly one of them fills <c>#pcs_hist</c>. What it CANNOT see: the dynamic text itself, so a
    /// metadata read that also returned rows would pass here; the lane's live proof (the client result sets counted base vs
    /// tip on NEW2022 and OLD2017) covers that half.
    /// </summary>
    public class SpTriagePerfCounterHistoryCensusTests
    {
        private static string Script() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        private sealed class AllNodes : TSqlFragmentVisitor
        {
            public readonly List<TSqlFragment> Nodes = new();
            public override void Visit(TSqlFragment node) { Nodes.Add(node); base.Visit(node); }
        }

        [Fact]
        public void Every_perf_counter_dynamic_sql_lands_in_a_table_or_in_variables()
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a site");
            var found = 0;
            var intoHist = 0;
            var offenders = new List<string>();
            foreach (var t in trees)
            {
                var v = new AllNodes();
                t.Accept(v);
                var execSources = v.Nodes.OfType<InsertStatement>()
                    .Where(i => i.InsertSpecification?.InsertSource is ExecuteInsertSource)
                    .ToList();
                foreach (var es in v.Nodes.OfType<ExecuteSpecification>())
                {
                    if (es.ExecutableEntity is not ExecutableProcedureReference pr) continue;
                    if (!string.Equals(pr.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value, "sp_executesql", StringComparison.OrdinalIgnoreCase)) continue;
                    if (pr.Parameters.Count == 0 || pr.Parameters[0].ParameterValue is not VariableReference sqlVar
                        || !sqlVar.Name.StartsWith("@pcs_", StringComparison.OrdinalIgnoreCase)) continue;
                    found++;
                    var insert = execSources.FirstOrDefault(i => ReferenceEquals(((ExecuteInsertSource)i.InsertSpecification.InsertSource).Execute, es));
                    var hasOutput = pr.Parameters.Skip(1).Any(p => p.IsOutput);
                    if (insert is null && !hasOutput)
                        offenders.Add($"line {es.StartLine}: EXEC sp_executesql {sqlVar.Name} is neither an INSERT ... EXEC source nor an OUTPUT read");
                    if (insert?.InsertSpecification.Target is NamedTableReference n
                        && string.Equals(n.SchemaObject?.BaseIdentifier?.Value, "#pcs_hist", StringComparison.OrdinalIgnoreCase))
                        intoHist++;
                }
            }
            found.Should().BeGreaterThan(0, "the history read uses sp_executesql with a @pcs_ variable; finding none means the walk is blind");
            offenders.Should().BeEmpty("a bare dynamic SELECT sends the client a result set its contract does not name (critic M5)");
            intoHist.Should().Be(1, "the ONE history read fills #pcs_hist through INSERT ... EXEC");
        }
    }
}
