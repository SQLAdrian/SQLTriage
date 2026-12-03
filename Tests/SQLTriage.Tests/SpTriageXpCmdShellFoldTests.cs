/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-8o (lane service-first-u8-stage2, ruling R2, "the fold", Adrian 2026-10-10 "Default off, opt-in kept"):
    /// SQLTriage's own sp_triage never calls sp_configure with its default parameters; with
    /// <c>@EnableXpCmdShell = 1</c> a run that reaches its end leaves xp_cmdshell AND show advanced options as it found
    /// them. These rows read scripts/SQLDBA.ORG.sp_triage.sql from the repo root. The end-of-run behaviour on a real
    /// server is the gate's live L8-F matrix on AG2 (ruling R3), not this class.
    /// </summary>
    public class SpTriageXpCmdShellFoldTests
    {
        private static string Script() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        /// <summary>STRUCTURE (ScriptDom): the procedure parameter @EnableXpCmdShell defaults to the literal 0.</summary>
        [Fact]
        public void EnableXpCmdShell_defaults_to_0()
        {
            var batches = SqlGoBatchSplitter.Split(Script()).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
            var found = new List<ProcedureParameter>();
            var parseErrors = 0;
            foreach (var b in batches)
            {
                var parser = new TSql160Parser(initialQuotedIdentifiers: true);
                var tree = parser.Parse(new StringReader(b), out var errors);
                parseErrors += errors.Count;
                var v = new ParamVisitor();
                tree?.Accept(v);
                found.AddRange(v.Found);
            }

            found.Should().ContainSingle("sp_triage declares @EnableXpCmdShell exactly once (parse errors: {0})", parseErrors);
            var lit = found[0].Value as IntegerLiteral;
            lit.Should().NotBeNull("the default must be an integer literal, so the default path is readable without running it");
            lit!.Value.Should().Be("0", "the fold: xp_cmdshell is off by default; opt in with @EnableXpCmdShell = 1");
        }

        private sealed class ParamVisitor : TSqlFragmentVisitor
        {
            public readonly List<ProcedureParameter> Found = new();
            public override void ExplicitVisit(ProcedureParameter node)
            {
                if (string.Equals(node.VariableName?.Value, "@EnableXpCmdShell", System.StringComparison.OrdinalIgnoreCase))
                    Found.Add(node);
                base.ExplicitVisit(node);
            }
        }

        /// <summary>
        /// ⚠ TRIPWIRE (a CHARACTER scan of the script, not a parse): each of the two restore sites, inside its TRY and after
        /// <c>sp_configure 'xp_cmdshell', 0</c>, resets <c>@XpCmdShellWasOff</c> and, when this run raised show advanced
        /// options, puts it back to 0 and resets <c>@AdvancedOptionsWasOff</c>. Resetting both flags makes the second site a
        /// no-op after the first ran. A reformatted site can defeat this scan; the live L8-F run is the proof.
        /// </summary>
        [Fact]
        public void restore_sites_reset_XpCmdShellWasOff()
        {
            var text = Script().Replace("\r\n", "\n");
            var sites = Regex.Matches(text, @"IF @XpCmdShellWasOff = 1\s*\n\s*BEGIN TRY(?<body>.*?)END TRY", RegexOptions.Singleline);
            sites.Count.Should().Be(2, "sp_triage has exactly two restore sites (before the output streams, and at the end)");
            foreach (Match s in sites)
            {
                var body = s.Groups["body"].Value;
                var xp = body.IndexOf("EXEC sp_configure 'xp_cmdshell', 0;", System.StringComparison.Ordinal);
                xp.Should().BeGreaterThanOrEqualTo(0, "the restore site puts xp_cmdshell back to 0");
                var rest = body.Substring(xp);
                rest.Should().Contain("SET @XpCmdShellWasOff = 0;", "the flag is reset so the second site does not repeat the restore");
                Regex.IsMatch(rest, @"IF @AdvancedOptionsWasOff = 1\s*BEGIN\s*EXEC sp_configure 'show advanced options', 0;\s*RECONFIGURE;\s*SET @AdvancedOptionsWasOff = 0;")
                    .Should().BeTrue("show advanced options goes back after xp_cmdshell, only when THIS run raised it");
            }
        }

        /// <summary>
        /// ⚠ TRIPWIRE (a CHARACTER scan of the script, not a parse): the CATCH of the enable TRY puts show advanced options
        /// back when this run raised it and the xp_cmdshell step then failed. Without it a failed enable leaves the server
        /// with show advanced options on.
        /// </summary>
        [Fact]
        public void enable_catch_restores_advanced_options()
        {
            var text = Script().Replace("\r\n", "\n");
            var enable = text.IndexOf("SET @XpCmdShellWasOff = 1;", System.StringComparison.Ordinal);
            enable.Should().BeGreaterThan(0);
            var catchStart = text.IndexOf("BEGIN CATCH", enable, System.StringComparison.Ordinal);
            var catchEnd = text.IndexOf("Could not enable xp_cmdshell", catchStart, System.StringComparison.Ordinal);
            catchStart.Should().BeGreaterThan(enable);
            catchEnd.Should().BeGreaterThan(catchStart, "the enable CATCH ends with the 'Could not enable' message");
            var body = text.Substring(catchStart, catchEnd - catchStart);
            Regex.IsMatch(body, @"IF @AdvancedOptionsWasOff = 1\s*BEGIN TRY\s*EXEC sp_configure 'show advanced options', 0;")
                .Should().BeTrue("the enable CATCH restores show advanced options when this run raised it");
        }

        /// <summary>STRUCTURE (the shared splitter): the file stays exactly two GO batches (probe-gate.ps1 throws otherwise).</summary>
        [Fact]
        public void File_stays_two_go_batches()
        {
            SqlGoBatchSplitter.Split(Script()).Count(b => !string.IsNullOrWhiteSpace(b)).Should().Be(2);
        }

        /// <summary>STRUCTURE (ScriptDom): every sp_configure in sp_triage sits under an IF on @EnableXpCmdShell, the
        /// enable flags or the restore flags; with the default parameters none is reached. Counted, not assumed.</summary>
        [Fact]
        public void Every_sp_configure_is_conditional()
        {
            var text = Script();
            var count = 0;
            foreach (var b in SqlGoBatchSplitter.Split(text).Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                var tree = new TSql160Parser(true).Parse(new StringReader(b), out _);
                var v = new ConfigureVisitor();
                tree?.Accept(v);
                count += v.Total;
                v.Unconditional.Should().BeEmpty("every sp_configure in sp_triage must sit inside an IF");
            }
            count.Should().Be(7, "liveness and shape: two in the enable TRY, one in the enable CATCH, two at each of the two "
                + "restore sites; a new sp_configure must be looked at, not absorbed");
        }

        private sealed class ConfigureVisitor : TSqlFragmentVisitor
        {
            private int _ifDepth;
            public int Total;
            public readonly List<string> Unconditional = new();
            public override void ExplicitVisit(IfStatement node) { _ifDepth++; base.ExplicitVisit(node); _ifDepth--; }
            public override void ExplicitVisit(ExecuteStatement node)
            {
                if (node.ExecuteSpecification?.ExecutableEntity is ExecutableProcedureReference r
                    && r.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value is string n
                    && string.Equals(n, "sp_configure", System.StringComparison.OrdinalIgnoreCase))
                {
                    Total++;
                    if (_ifDepth == 0) Unconditional.Add(node.StartLine.ToString());
                }
                base.ExplicitVisit(node);
            }
        }
    }
}
