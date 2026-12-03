/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Invariant 1 (lane sp-triage-idle-wait-list, 2026-10-21): the wait_type values inserted into
    /// #output_sqldba_org_sp_triage_IgnorableWaits in scripts/SQLDBA.ORG.sp_triage.sql equal
    /// <see cref="WaitCategoryClassifier.BenignWaitTypes"/>, each name once.
    /// </summary>
    public class SpTriageIgnorableWaitsCensusTests
    {
        private const string IgnorableWaitsTable = "#output_sqldba_org_sp_triage_IgnorableWaits";

        private static string Script() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        private sealed class IgnorableWaitsInsertVisitor : TSqlFragmentVisitor
        {
            public readonly List<InsertStatement> Inserts = new();

            public override void Visit(InsertStatement node)
            {
                if (node.InsertSpecification?.Target is NamedTableReference target
                    && string.Equals(target.SchemaObject?.BaseIdentifier?.Value, IgnorableWaitsTable, StringComparison.OrdinalIgnoreCase))
                {
                    Inserts.Add(node);
                }

                base.Visit(node);
            }
        }

        [Fact]
        public void Ignorable_waits_table_matches_WaitCategoryClassifier_BenignWaitTypes_with_no_duplicates()
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(Script(), out var parseErrors);
            Assert.True(parseErrors == 0, $"Expected 0 ScriptDom parse errors in scripts/SQLDBA.ORG.sp_triage.sql, got {parseErrors}.");

            var visitor = new IgnorableWaitsInsertVisitor();
            foreach (var tree in trees)
            {
                tree.Accept(visitor);
            }

            var insert = Assert.Single(visitor.Inserts);
            var selectSource = Assert.IsType<SelectInsertSource>(insert.InsertSpecification.InsertSource);
            var querySpec = Assert.IsType<QuerySpecification>(selectSource.Select);
            Assert.NotNull(querySpec.FromClause);
            var derivedTable = Assert.Single(querySpec.FromClause!.TableReferences.OfType<InlineDerivedTable>());

            var rows = new List<string>(derivedTable.RowValues.Count);
            for (var i = 0; i < derivedTable.RowValues.Count; i++)
            {
                var row = derivedTable.RowValues[i];
                Assert.True(row.ColumnValues.Count >= 1, $"Row {i} in {IgnorableWaitsTable} VALUES has no columns.");
                var literal = Assert.IsType<StringLiteral>(row.ColumnValues[0]);
                rows.Add(literal.Value);
            }

            Assert.True(rows.Count >= 90, $"Expected at least 90 rows in {IgnorableWaitsTable}, found {rows.Count}.");

            var duplicates = rows
                .GroupBy(r => r, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => $"{g.Key} (x{g.Count()})")
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var expected = WaitCategoryClassifier.BenignWaitTypes;
            var actualSet = new HashSet<string>(rows, StringComparer.OrdinalIgnoreCase);
            var missing = expected.Where(n => !actualSet.Contains(n)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            var extra = actualSet.Where(n => !expected.Contains(n)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

            Assert.True(
                duplicates.Count == 0 && missing.Count == 0 && extra.Count == 0,
                $"{IgnorableWaitsTable} drifted from WaitCategoryClassifier.BenignWaitTypes. " +
                $"Duplicates ({duplicates.Count}): [{string.Join(", ", duplicates)}]; " +
                $"missing from script ({missing.Count}): [{string.Join(", ", missing)}]; " +
                $"extra in script ({extra.Count}): [{string.Join(", ", extra)}].");
        }
    }
}
