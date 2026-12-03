/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-AUTH, mechanism 3 (lane handled-exception-text-in-results-and-api, build round 2, 2026-10-27) ────────────────
//
// AlertEvaluationService.DescribeEvaluationFailure words a SqlException whose NUMBER is one of the product's own THROW
// guards by AlertEvaluationService.ProductThrowSentences, before any composer. That table and the shipped queries are two
// copies of one sentence, so this census holds them together, from STRUCTURE: every shipped alert query is parsed
// (ScriptDom, AlertQueryCensusSource.Parse) and every ThrowStatement whose error number is an integer literal in
// 50000-50999 is read off the tree. Each such number must have a table entry; when the THROW's message is a literal the
// entry must equal it, and when it is built in T-SQL (index_fragmentation's 50004 carries two counts) the entry is the
// product's constant paraphrase, which cannot be compared and is named here. Each table entry must be thrown by at least
// one shipped query (a stale entry would word an error nothing raises).
//
// Pins no number: every assertion is a set equality, a presence or an emptiness.

using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class AlertProductThrowSentenceTests
    {
        private readonly ITestOutputHelper _out;
        public AlertProductThrowSentenceTests(ITestOutputHelper output) => _out = output;

        private sealed class ThrowFinder : TSqlFragmentVisitor
        {
            internal readonly List<ThrowStatement> Found = new();
            public override void ExplicitVisit(ThrowStatement node) { Found.Add(node); base.ExplicitVisit(node); }
        }

        /// <summary>(alert id, number, literal or null when the message is built in T-SQL) for every product-range THROW.</summary>
        internal static List<(string Alert, int Number, string? Message)> ShippedProductThrows()
        {
            var list = new List<(string, int, string?)>();
            foreach (var alert in AlertQueryCensusSource.Shipped())
            {
                if (string.IsNullOrWhiteSpace(alert.Query)) continue;
                var script = AlertQueryCensusSource.Parse(alert.Query, out var errors);
                Assert.True(script != null && errors.Count == 0,
                    $"{alert.Id}: the shipped query does not parse ({AlertQueryCensusSource.DescribeParseErrors(errors)}).");
                var finder = new ThrowFinder();
                script!.Accept(finder);
                foreach (var t in finder.Found)
                {
                    if (t.ErrorNumber is not IntegerLiteral lit || !int.TryParse(lit.Value, out var n) || n < 50000 || n > 50999) continue;
                    list.Add((alert.Id, n, (t.Message as StringLiteral)?.Value));
                }
            }
            return list;
        }

        [Fact]
        public void Every_shipped_product_THROW_is_worded_by_the_table_with_its_own_literal_and_every_entry_is_thrown()
        {
            var shipped = ShippedProductThrows();
            foreach (var s in shipped) _out.WriteLine($"{s.Alert}: THROW {s.Number}");
            shipped.Should().NotBeEmpty("the shipped alert queries open with product THROW guards, or this census reads nothing");

            var missingOrDifferent = shipped
                .Where(s => !AlertEvaluationService.ProductThrowSentences.TryGetValue(s.Number, out var own)
                            || (s.Message is not null && own != s.Message))
                .Select(s => $"{s.Alert}: THROW {s.Number}").Distinct().ToList();
            missingOrDifferent.Should().BeEmpty("a product THROW guard's sentence reaches the operator only through "
                + "AlertEvaluationService.ProductThrowSentences, which must hold the shipped literal exactly: "
                + string.Join(" | ", missingOrDifferent) + ". WHAT TO CHECK: the table in AlertEvaluationService.cs and the "
                + "THROW in Config/alert-definitions.json; change both together.");

            var thrownNumbers = shipped.Select(s => s.Number).ToHashSet();
            AlertEvaluationService.ProductThrowSentences.Keys.Where(k => !thrownNumbers.Contains(k)).Should().BeEmpty(
                "a table entry no shipped query THROWs words an error nothing raises; remove it or restore its guard");
        }

        [Fact]
        public void A_product_THROW_is_worded_by_number_and_any_other_SqlException_is_not_passed_through()
        {
            var own = IntegrityUnreadableIsUnknownTests.ThrowAsTheServerRaisesIt(50006, 16, "a server reply CANARY");
            AlertEvaluationService.DescribeEvaluationFailure(own).Should().Be(
                "SqlException: " + AlertEvaluationService.ProductThrowSentences[50006],
                "keyed on the NUMBER: the sentence is the product's, whatever text arrived with it");

            var other = IntegrityUnreadableIsUnknownTests.ThrowAsTheServerRaisesIt(50999, 16, "a server reply CANARY");
            var described = AlertEvaluationService.DescribeEvaluationFailure(other);
            described.Should().StartWith("SqlException: ").And.NotContain("CANARY",
                "a number outside the table is not the product's sentence, so it goes through the composer");
            SafeErrorText.IsComposed(AlertEvaluationService.DescribeEvaluationFailure(own)).Should().BeTrue(
                "a stored reason worded by the table is a closed-set member, so the API and the audit page pass it unchanged");
        }
    }
}
