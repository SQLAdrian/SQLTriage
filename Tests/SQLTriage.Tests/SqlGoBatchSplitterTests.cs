/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The one GO splitter for sending (INV-8p, lane service-first-u8-stage2, ruling R1, 2026-10-10). The first three
    /// facts MOVED VERBATIM from Gated/SqlSafetyTests.Premium.cs when <see cref="SqlGoBatchSplitter"/> moved out of the
    /// full-only ServerConfigScriptService.cs into community code; they now run on both profiles.
    /// </summary>
    public class SqlGoBatchSplitterTests
    {
        private readonly ITestOutputHelper _out;
        public SqlGoBatchSplitterTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void SqlGoBatchSplitter_DoesNotCutLineLeadingGoto()
        {
            // The shape the SQLWATCH post-deploy job scripts use. A substring split on "\nGO"
            // cuts "GOTO EndSave" into "GO" + "TO EndSave"; the anchored line split must not.
            const string sql =
                "BEGIN TRANSACTION\r\n" +
                "IF (@@ERROR <> 0) GOTO QuitWithRollback\r\n" +
                "COMMIT TRANSACTION\r\n" +
                "GOTO EndSave\r\n" +
                "QuitWithRollback:\r\n" +
                "    IF (@@TRANCOUNT > 0) ROLLBACK TRANSACTION\r\n" +
                "EndSave:\r\n";

            var batches = SqlGoBatchSplitter.Split(sql);

            Assert.Single(batches);
            Assert.Contains("GOTO EndSave", batches[0]);
            Assert.Contains("GOTO QuitWithRollback", batches[0]);
        }

        [Fact]
        public void SqlGoBatchSplitter_SplitsOnRealGoLines()
        {
            // Control for the test above: the splitter DOES split when GO is a whole line, so
            // the single-batch assertion there is a real negative rather than a broken pattern.
            const string sql = "SELECT 1\r\nGO\r\nSELECT 2\r\nGO\r\nSELECT 3\r\n";

            var batches = SqlGoBatchSplitter.Split(sql).Where(b => !string.IsNullOrWhiteSpace(b)).ToArray();

            Assert.Equal(3, batches.Length);
        }

        [Theory]
        [InlineData("SELECT 1\r\ngo\r\nSELECT 2\r\n")]          // lowercase
        [InlineData("SELECT 1\r\n  GO  \r\nSELECT 2\r\n")]      // indented / trailing space
        [InlineData("SELECT 1\r\nGO -- next batch\r\nSELECT 2\r\n")] // trailing comment
        public void SqlGoBatchSplitter_HandlesGoLineVariants(string sql)
        {
            var batches = SqlGoBatchSplitter.Split(sql).Where(b => !string.IsNullOrWhiteSpace(b)).ToArray();

            Assert.Equal(2, batches.Length);
        }

        /// <summary>
        /// ⚠ TRIPWIRE, NOT A GUARANTEE. It scans the CHARACTERS of every string literal (IL <c>ldstr</c>) in the product
        /// assembly for a GO-line regex (a literal holding "GO", "^" and "$"), and allows one only in
        /// <see cref="SqlGoBatchSplitter"/> and in DangerousExecGuard (whose two GO regexes INSPECT a statement for
        /// <c>GO n</c>; they do not split a script for sending). A splitter built some other way (a hand loop over
        /// lines, a regex assembled from pieces, <c>string.Split("GO")</c>) passes this test. What it does catch is the
        /// shape that existed three times before 2026-10-10: a private copy of the regex in a sender
        /// (DiagnosticScriptRunner's <c>^\s*GO\s*$</c>, MaintenanceSolutionOpRenderer's GoSplit).
        /// </summary>
        [Fact]
        public void There_is_one_GO_splitter()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "none: There_is_one_GO_splitter pins a presence (the shared splitter's own literal) and an emptiness (no other owner)");
            var allowed = new HashSet<string>(StringComparer.Ordinal)
            {
                "SQLTriage.Data.Services.SqlGoBatchSplitter",
                "SQLTriage.Data.DangerousExecGuard",
            };
            var hits = new List<(string Owner, string Literal)>();
            foreach (var t in ProductIl.Types(ProductIl.Product))
                foreach (var m in ProductIl.Methods(t))
                {
                    byte[]? il = null;
                    try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
                    if (il is not { Length: > 0 }) continue;
                    foreach (var ins in SessionSafetyAnalyzer.Decode(il))
                    {
                        if (ins.Op.OperandType != OperandType.InlineString) continue;
                        string? s = null;
                        try { s = m.Module.ResolveString(ins.Token); } catch { }
                        if (s is null || !IsGoLineRegex(s)) continue;
                        hits.Add((ProductIl.OwnerOf(m).Type.FullName!, s));
                    }
                }

            foreach (var h in hits) _out.WriteLine($"{h.Owner}: {h.Literal}");
            hits.Should().Contain(h => h.Owner == "SQLTriage.Data.Services.SqlGoBatchSplitter",
                "liveness: the scan must see the shared splitter's own regex, or it is reading nothing");
            hits.Where(h => !allowed.Contains(h.Owner)).Should().BeEmpty(
                "there is ONE GO splitter for sending (INV-8p): call SqlGoBatchSplitter.Split instead of a private regex. "
                + "If the new literal only INSPECTS a statement (like DangerousExecGuard's), say so here and allow its type.");
        }

        internal static bool IsGoLineRegex(string s) =>
            s.Contains("GO", StringComparison.Ordinal) && s.Contains('^') && s.Contains('$');
    }
}
