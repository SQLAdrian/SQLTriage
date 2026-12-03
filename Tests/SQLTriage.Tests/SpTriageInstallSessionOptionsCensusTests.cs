/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane sp-triage-section-18-index-suggestions (2026-11-14), design 9. ALTER PROCEDURE saves the session's
    /// QUOTED_IDENTIFIER and ANSI_NULLS with the procedure. sp_triage holds xml methods that do not compile under
    /// QUOTED_IDENTIFIER OFF: a copy installed that way aborted with Msg 1934 before section 18 (PROVED on NEW2022 by the
    /// lane's builder). sqlcmd without -I connects with QUOTED_IDENTIFIER OFF. So the script itself sets both options ON
    /// before the batch that holds ALTER PROCEDURE, and a SET carries into every later batch of the session.
    /// STRUCTURE (ScriptDom, over the GO batches of <see cref="SpTriageHostCommandCensusTests.ParseBatches"/>): walking the
    /// batches in order up to the ONE ALTER PROCEDURE of sp_triage®, the LAST SET that names the option is ON and is a
    /// top-level statement of its batch (not under an IF or a block), so it runs on every install.
    /// </summary>
    public class SpTriageInstallSessionOptionsCensusTests
    {
        private static string Script() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        private sealed class Finder : TSqlFragmentVisitor
        {
            public readonly List<AlterProcedureStatement> Alters = new();
            public readonly List<PredicateSetStatement> Sets = new();
            public override void Visit(AlterProcedureStatement node) { Alters.Add(node); base.Visit(node); }
            public override void Visit(PredicateSetStatement node) { Sets.Add(node); base.Visit(node); }
        }

        [Theory]
        [InlineData(SetOptions.QuotedIdentifier)]
        [InlineData(SetOptions.AnsiNulls)]
        public void The_install_sets_the_option_on_before_alter_procedure(SetOptions option)
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a site");

            var alters = new List<(int Batch, int Offset)>();
            var sets = new List<(int Batch, int Offset, bool On, bool TopLevel, int Line)>();
            for (var b = 0; b < trees.Count; b++)
            {
                var f = new Finder();
                trees[b].Accept(f);
                foreach (var a in f.Alters.Where(a => a.ProcedureReference?.Name?.BaseIdentifier?.Value == "sp_triage®"))
                    alters.Add((b, a.StartOffset));
                var top = new HashSet<TSqlStatement>(((TSqlScript)trees[b]).Batches.SelectMany(x => x.Statements));
                foreach (var s in f.Sets.Where(s => (s.Options & option) != 0))
                    sets.Add((b, s.StartOffset, s.IsOn, top.Contains(s), s.StartLine));
            }

            alters.Should().HaveCount(1, "the script installs sp_triage® by ONE ALTER PROCEDURE; a census that finds none is green on nothing");
            var (alterBatch, alterOffset) = alters[0];
            var before = sets.Where(s => s.Batch < alterBatch || (s.Batch == alterBatch && s.Offset < alterOffset))
                .OrderBy(s => s.Batch).ThenBy(s => s.Offset).ToList();
            before.Should().NotBeEmpty($"SET {option} ON must run before ALTER PROCEDURE, or the procedure keeps the client's setting");
            var last = before[^1];
            last.On.Should().BeTrue($"the last SET {option} before ALTER PROCEDURE (line {last.Line}) must be ON");
            last.TopLevel.Should().BeTrue($"the last SET {option} before ALTER PROCEDURE (line {last.Line}) must be a top-level statement, run on every install");
        }
    }
}
