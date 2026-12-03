/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;
using SD = Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SQLTriage.Tests
{
    /// <summary>
    /// RawDiagnosticsDisclosure.Analyse (lane service-first-u8-stage2, ruling R5): critic B-01's four rows, A-12's and A-03's.
    /// </summary>
    public class RawDiagnosticsDisclosureTests
    {
        private static string Root => RawPassedScan.RepoRoot().FullName;
        private static string Script(string file) => File.ReadAllText(Path.Combine(Root, "scripts", file));
        private static ShippedScripts.Entry Entry(string file) => ShippedScripts.Entries(Root).Single(e => e.ScriptPath == file);

        private const string SpTriage = "SQLDBA.ORG.sp_triage.sql";

        /// <summary>B-01 (1): the shipped EXEC line (no arguments) leaves @EnableXpCmdShell at its default 0, so every
        /// sp_configure that SWITCHES an option on is inactive. (The restore-site statements, which set 0 under the local
        /// flag @XpCmdShellWasOff, stay "may": a local variable is never resolved.)</summary>
        [Fact]
        public void sp_triage_xp_cmdshell_inactive_with_shipped_EXEC_line()
        {
            var e = Entry(SpTriage);
            e.ExecutionParameters.Should().NotContain("@EnableXpCmdShell", "the shipped EXEC line passes no opt-in");
            var d = RawDiagnosticsDisclosure.Analyse(SpTriage, Script(SpTriage), e.ExecutionParameters);
            var switchOn = d.SettingChanges.Where(c => c.Value == 1).ToList();
            switchOn.Select(c => c.Option).Should().BeEquivalentTo(new[] { "show advanced options", "xp_cmdshell" });
            switchOn.Should().OnlyContain(c => !c.ActiveForExecLine, "with the default @EnableXpCmdShell = 0 the enable block is never reached");
            switchOn.Should().OnlyContain(c => c.Condition != null && c.Condition.Contains("@EnableXpCmdShell = 1"));
        }

        /// <summary>B-01 (2): an EXEC line that opts in makes both switch-on statements active.</summary>
        [Fact]
        public void sp_triage_opt_in_is_active()
        {
            var exec = "EXEC [dbo].[sp_triage®] @EnableXpCmdShell = 1";
            var d = RawDiagnosticsDisclosure.Analyse(SpTriage, Script(SpTriage), exec);
            var switchOn = d.SettingChanges.Where(c => c.Value == 1).ToList();
            switchOn.Should().HaveCount(2).And.OnlyContain(c => c.ActiveForExecLine);
        }

        /// <summary>B-01 (3): a predicate on a local variable is never resolved: the statement stays active ("may").</summary>
        [Fact]
        public void unresolvable_condition_is_active()
        {
            const string fixture = "CREATE PROCEDURE dbo.p @x INT = 0 AS\nBEGIN\nDECLARE @local INT = 1;\nIF @local = 0 EXEC sp_configure 'xp_cmdshell', 1;\nEND\n";
            var d = RawDiagnosticsDisclosure.Analyse("p.sql", fixture, "EXEC dbo.p");
            d.SettingChanges.Should().ContainSingle().Which.ActiveForExecLine.Should().BeTrue();
        }

        /// <summary>
        /// The shape of stpChecklist_Seguranca's check 606 at e142683c (scripts/stpChecklist_Seguranca.sql:6194-6239), kept
        /// HERE as a fixture after the check was removed from the shipped copy on 2026-10-10 (Adrian: "Remove check 606"):
        /// it switches show advanced options and Ole Automation Procedures on under a LOCAL flag, makes the server fetch a
        /// URL that is SET into a variable, and switches both off.
        /// </summary>
        internal const string Check606Shape =
            "CREATE PROCEDURE dbo.stpSecurity_Checklist AS\nBEGIN\n"
            + "DECLARE @Fl_Ole_Automation_Ativado BIT = (SELECT (CASE WHEN CAST([value] AS VARCHAR(MAX)) = '1' THEN 1 ELSE 0 END) FROM sys.configurations WHERE [name] = 'Ole Automation Procedures')\n"
            + "IF (@Fl_Ole_Automation_Ativado = 0)\nBEGIN\n"
            + "    EXEC sp_configure 'show advanced options', 1\n    RECONFIGURE WITH OVERRIDE\n"
            + "    EXEC sp_configure 'Ole Automation Procedures', 1\n    RECONFIGURE WITH OVERRIDE\nEND\n"
            + "DECLARE @obj INT, @Url VARCHAR(8000)\n"
            + "SET @Url = 'http://sqlserverbuilds.blogspot.com/'\n"
            + "EXEC sys.sp_OACreate 'MSXML2.ServerXMLHTTP', @obj OUT\n"
            + "EXEC sys.sp_OAMethod @obj, 'open', NULL, 'GET', @Url, false\n"
            + "EXEC sys.sp_OAMethod @obj, 'send'\n"
            + "EXEC sys.sp_OADestroy @obj\n"
            + "IF (@Fl_Ole_Automation_Ativado = 0)\nBEGIN\n"
            + "    EXEC sp_configure 'Ole Automation Procedures', 0\n    RECONFIGURE WITH OVERRIDE\n"
            + "    EXEC sp_configure 'show advanced options', 0\n    RECONFIGURE WITH OVERRIDE\nEND\n"
            + "END\n";

        /// <summary>B-01 (4), on the check-606 fixture since 2026-10-10: Ole Automation and show advanced options are
        /// switched on under a local flag, so both are active ("may").</summary>
        [Fact]
        public void Ole_Automation_switch_on_is_disclosed_active()
        {
            var d = RawDiagnosticsDisclosure.Analyse("check606.sql", Check606Shape, "EXEC dbo.stpSecurity_Checklist");
            d.SettingChanges.Should().Contain(c => c.Option == "Ole Automation Procedures" && c.Value == 1 && c.ActiveForExecLine);
            d.SettingChanges.Should().Contain(c => c.Option == "show advanced options" && c.Value == 1 && c.ActiveForExecLine);
        }

        /// <summary>A-03, on the check-606 fixture: a URL SET into a variable and fetched through an HTTP OLE object is
        /// reported (every whole-URL literal in a script that opens an HTTP object).</summary>
        [Fact]
        public void A_web_request_through_an_OLE_HTTP_object_is_disclosed()
        {
            RawDiagnosticsDisclosure.Analyse("check606.sql", Check606Shape, null).WebRequests
                .Should().Equal("http://sqlserverbuilds.blogspot.com/");
            RawDiagnosticsDisclosure.Analyse(SpTriage, Script(SpTriage), null).WebRequests.Should().BeEmpty();
        }

        /// <summary>
        /// Adrian 2026-10-10, "Remove check 606": the SHIPPED stpChecklist_Seguranca makes no web request, changes no
        /// server setting and calls no OLE Automation procedure. STRUCTURE (ScriptDom ExecuteStatements, last identifier).
        /// </summary>
        [Fact]
        public void stpChecklist_makes_no_web_request()
        {
            const string f = "stpChecklist_Seguranca.sql";
            var text = Script(f);
            var d = RawDiagnosticsDisclosure.Analyse(f, text, Entry(f).ExecutionParameters);
            d.ParseFailed.Should().BeFalse();
            d.Objects.Should().NotBeEmpty("liveness: the procedure is still installed");
            d.WebRequests.Should().BeEmpty();
            d.SettingChanges.Should().BeEmpty("no sp_configure call remains in the shipped stpChecklist");
            ExecutedProcedures(text).Where(n => n.StartsWith("sp_OA", StringComparison.OrdinalIgnoreCase))
                .Should().BeEmpty("no OLE Automation call remains in the shipped stpChecklist");
        }

        /// <summary>
        /// Check 105 finds SQL logins with a weak password. Its result is stored in the export table and written to the
        /// CSV, so the password that matched is replaced by a fixed mask and the XML keeps its password attribute.
        /// STRUCTURE (ScriptDom): the one INSERT into @Usuarios_Senha_Fraca selects the mask, and no Senha column.
        /// </summary>
        [Fact]
        public void stpChecklist_weak_password_result_never_carries_the_password()
        {
            var v = new WeakPasswordInsertVisitor();
            VisitScript("stpChecklist_Seguranca.sql", v);
            v.Selects.Should().ContainSingle("liveness: the one INSERT that fills check 105's rows");
            var elements = v.Selects[0];
            elements.Should().HaveCount(4, "Login, is_disabled, is_policy_checked and the password column");
            var last = elements[3].Should().BeOfType<SD.SelectScalarExpression>().Subject.Expression;
            last.Should().BeOfType<SD.StringLiteral>().Which.Value.Should().Be("********");
        }

        /// <summary>
        /// Check 112 on Amazon RDS, where SELECT on msdb's proxy tables is denied. STRUCTURE (ScriptDom): the one
        /// IF @IsAmazonRDS branch that calls the msdb procedures reads neither table, and every read of them is in its ELSE.
        /// </summary>
        [Fact]
        public void stpChecklist_proxy_check_on_RDS_reads_no_msdb_proxy_table()
        {
            var all = new ProxyTableVisitor();
            VisitScript("stpChecklist_Seguranca.sql", all);
            all.TableReads.Should().Be(2, "liveness: sysproxylogin and sysproxies are each read once");

            var ifs = new RdsProxyIfVisitor();
            VisitScript("stpChecklist_Seguranca.sql", ifs);
            ifs.Found.Should().ContainSingle("one IF @IsAmazonRDS branch calls the msdb proxy procedures");

            var rds = new ProxyTableVisitor();
            ifs.Found[0].ThenStatement.Accept(rds);
            rds.TableReads.Should().Be(0);
            rds.Procedures.Should().BeEquivalentTo(new[] { "sp_help_proxy", "sp_enum_login_for_proxy" });

            var other = new ProxyTableVisitor();
            ifs.Found[0].ElseStatement.Should().NotBeNull();
            ifs.Found[0].ElseStatement.Accept(other);
            other.TableReads.Should().Be(2);
            other.Procedures.Should().BeEmpty();
        }

        private static void VisitScript(string file, SD.TSqlFragmentVisitor visitor)
        {
            foreach (var b in SqlGoBatchSplitter.Split(Script(file)).Where(x => !string.IsNullOrWhiteSpace(x)))
                new SD.TSql160Parser(true).Parse(new StringReader(b), out _)?.Accept(visitor);
        }

        private sealed class WeakPasswordInsertVisitor : SD.TSqlFragmentVisitor
        {
            public readonly List<IList<SD.SelectElement>> Selects = new();
            public override void ExplicitVisit(SD.InsertStatement node)
            {
                if (node.InsertSpecification.Target is SD.VariableTableReference { Variable.Name: var name }
                    && string.Equals(name, "@Usuarios_Senha_Fraca", StringComparison.OrdinalIgnoreCase)
                    && node.InsertSpecification.InsertSource is SD.SelectInsertSource { Select: SD.QuerySpecification q })
                    Selects.Add(q.SelectElements);
                base.ExplicitVisit(node);
            }
        }

        private sealed class ProxyTableVisitor : SD.TSqlFragmentVisitor
        {
            public int TableReads;
            public readonly List<string> Procedures = new();
            public override void ExplicitVisit(SD.NamedTableReference node)
            {
                var n = node.SchemaObject.BaseIdentifier.Value;
                if (n.Equals("sysproxylogin", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("sysproxies", StringComparison.OrdinalIgnoreCase)) TableReads++;
                base.ExplicitVisit(node);
            }
            // INSERT ... EXEC is an ExecuteInsertSource, not an ExecuteStatement: both end in this reference.
            public override void ExplicitVisit(SD.ExecutableProcedureReference node)
            {
                if (node.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value is { } n
                    && (n.Equals("sp_help_proxy", StringComparison.OrdinalIgnoreCase)
                        || n.Equals("sp_enum_login_for_proxy", StringComparison.OrdinalIgnoreCase))) Procedures.Add(n);
                base.ExplicitVisit(node);
            }
        }

        private sealed class RdsProxyIfVisitor : SD.TSqlFragmentVisitor
        {
            public readonly List<SD.IfStatement> Found = new();
            public override void ExplicitVisit(SD.IfStatement node)
            {
                var pred = new RdsPredicateVisitor();
                node.Predicate.Accept(pred);
                var then = new ProxyTableVisitor();
                node.ThenStatement.Accept(then);
                if (pred.NamesRds && then.Procedures.Count > 0) Found.Add(node);
                base.ExplicitVisit(node);
            }
        }

        private sealed class RdsPredicateVisitor : SD.TSqlFragmentVisitor
        {
            public bool NamesRds;
            public override void ExplicitVisit(SD.VariableReference node)
            {
                if (string.Equals(node.Name, "@IsAmazonRDS", StringComparison.OrdinalIgnoreCase)) NamesRds = true;
                base.ExplicitVisit(node);
            }
        }

        internal static List<string> ExecutedProcedures(string scriptText)
        {
            var names = new List<string>();
            foreach (var b in SqlGoBatchSplitter.Split(scriptText).Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                var tree = new Microsoft.SqlServer.TransactSql.ScriptDom.TSql160Parser(true).Parse(new StringReader(b), out _);
                var v = new ExecVisitor();
                tree?.Accept(v);
                names.AddRange(v.Names);
            }
            return names;
        }

        private sealed class ExecVisitor : Microsoft.SqlServer.TransactSql.ScriptDom.TSqlFragmentVisitor
        {
            public readonly List<string> Names = new();
            public override void ExplicitVisit(Microsoft.SqlServer.TransactSql.ScriptDom.ExecuteStatement node)
            {
                if (RawDiagnosticsDisclosure.LastIdentifier(node) is { } n) Names.Add(n);
                base.ExplicitVisit(node);
            }
        }

        /// <summary>A-12: sp_triage's static Objects are exactly dbo.sp_triage(R); its schema-qualified temp table
        /// (dbo.#output_...) is never disclosed.</summary>
        [Fact]
        public void sp_triage_static_objects_are_the_procedure_only()
        {
            var d = RawDiagnosticsDisclosure.Analyse(SpTriage, Script(SpTriage), null);
            d.Objects.Should().Equal(new DisclosedObject("dbo", "sp_triage®", DisclosedKind.Procedure));
        }

        [Fact]
        public void A_temp_table_is_never_disclosed_whatever_its_schema_part()
        {
            const string fixture = "CREATE TABLE dbo.#t (a INT);\nCREATE TABLE #u (a INT);\nCREATE TABLE dbo.keep (a INT);\n";
            RawDiagnosticsDisclosure.Analyse("t.sql", fixture, null).Objects
                .Should().Equal(new DisclosedObject("dbo", "keep", DisclosedKind.Table));
        }

        /// <summary>A-12: sp_configure matches on the LAST identifier, so qualified names count.</summary>
        [Fact]
        public void A_qualified_sp_configure_is_found()
        {
            const string fixture = "EXEC sys.sp_configure 'show advanced options', 1;\nEXEC master.dbo.sp_configure 'xp_cmdshell', 1;\n";
            RawDiagnosticsDisclosure.Analyse("q.sql", fixture, null).SettingChanges.Select(c => c.Option)
                .Should().Equal("show advanced options", "xp_cmdshell");
        }

        [Fact]
        public void Every_enabled_shipped_script_parses()
        {
            foreach (var e in ShippedScripts.Entries(Root).Where(e => e.Enabled))
                RawDiagnosticsDisclosure.Analyse(e.ScriptPath, Script(e.ScriptPath), e.ExecutionParameters)
                    .ParseFailed.Should().BeFalse($"{e.ScriptPath} must parse whole, or its disclosure may be short");
        }
    }

    /// <summary>
    /// Stage 2b (lane service-first-u8-stage2b, rulings R2/R3, critics C-05, C-14..C-16): ForSelected and
    /// DescribeForConfirm. One row per sentence family, asserted against the EXACT client-visible strings, so a reworded
    /// sentence is a visible test change (the wording is Adrian's: builder/dialog-text.txt).
    /// </summary>
    public class RawDiagnosticsDisclosureConfirmTests : IDisposable
    {
        private readonly string _base = Path.Combine(Path.GetTempPath(), "fulldiag-disclosure-" + Guid.NewGuid().ToString("N"));
        public RawDiagnosticsDisclosureConfirmTests() => Directory.CreateDirectory(Path.Combine(_base, "scripts"));
        public void Dispose() { try { Directory.Delete(_base, true); } catch { } }

        private static string Root => RawPassedScan.RepoRoot().FullName;
        private static ScriptConfiguration Config(string file, string exec = "") => new() { Name = file, ScriptPath = file, ExecutionParameters = exec, Enabled = true };
        private static ScriptDisclosure Fixture(string file, string sql, string? exec = null) => RawDiagnosticsDisclosure.Analyse(file, sql, exec);
        private static string[] Lines(string text) => text.Split('\n');
        private const string Tail = " SQLTriage reads it before each script and puts it back to that value when the script ends or stops early. "
            + "If SQLTriage itself is closed mid-run, check it: SELECT name, value_in_use FROM sys.configurations WHERE name IN (";

        /// <summary>C-14: a copy of a shipped script with one changed line is EditedSinceMeasured and carries no runtime
        /// objects; the shipped file is not edited | skip the hash compare: red.</summary>
        [Fact]
        public void An_edited_script_is_flagged()
        {
            var shipped = RawDiagnosticsDisclosure.ForSelected(new[] { Config("sp_ineachdb.sql") }, Root).Single();
            shipped.EditedSinceMeasured.Should().BeFalse("the shipped file hashes to the footprint");
            shipped.ParseFailed.Should().BeFalse();

            var text = File.ReadAllText(Path.Combine(Root, "scripts", "sp_ineachdb.sql"));
            File.WriteAllText(Path.Combine(_base, "scripts", "sp_ineachdb.sql"), text + "\n-- one changed line\n");
            var edited = RawDiagnosticsDisclosure.ForSelected(new[] { Config("sp_ineachdb.sql") }, _base).Single();
            edited.EditedSinceMeasured.Should().BeTrue("the text no longer hashes to the footprint");
            edited.RuntimeObjects.Should().BeEmpty("runtime objects are vouched for only for the measured text");
            edited.RuntimeObjectsMeasured.Should().BeFalse();
            RawDiagnosticsDisclosure.DescribeForConfirm(new[] { edited }, "S1").Should().Contain(
                "sp_ineachdb.sql: This script was changed on this install; objects it creates at run time were not measured.");
        }

        /// <summary>GAP-4: the confirm dialog names a changed script's output table as staying, from the real producer. The
        /// shipped file gets no such line.</summary>
        [Fact]
        public void A_changed_scripts_output_table_is_named_on_the_dialog_and_a_shipped_one_is_not()
        {
            const string line = "Tables that stay even when the clean-up box is ticked, because their script changed after SQLTriage measured it: dbo.sqldba_sp_Blitz_output.";
            var shipped = RawDiagnosticsDisclosure.ForSelected(new[] { Config("sp_Blitz.sql") }, Root);
            shipped.Single().UnmeasuredOutputTables.Should().BeEmpty();
            Lines(RawDiagnosticsDisclosure.DescribeForConfirm(shipped, "S1")).Should().NotContain(line);

            File.WriteAllText(Path.Combine(_base, "scripts", "sp_Blitz.sql"), File.ReadAllText(Path.Combine(Root, "scripts", "sp_Blitz.sql")) + "\n-- one changed line\n");
            var edited = RawDiagnosticsDisclosure.ForSelected(new[] { Config("sp_Blitz.sql") }, _base);
            Lines(RawDiagnosticsDisclosure.DescribeForConfirm(edited, "S1")).Should().Contain(line);
        }

        [Fact]
        public void An_unreadable_script_is_parse_failed()
        {
            var d = RawDiagnosticsDisclosure.ForSelected(new[] { Config("missing.sql") }, _base).Single();
            d.ParseFailed.Should().BeTrue();
            var text = RawDiagnosticsDisclosure.DescribeForConfirm(new[] { d }, "S1");
            Lines(text).Should().Contain("SQLTriage could not read missing.sql; review it before running.");
            text.Should().NotContain("This script was changed", "an unreadable file gets the parse sentence only");
        }

        [Fact]
        public void A_disclosure_nobody_compared_is_not_vouched_for()
        {
            var d = Fixture("f.sql", "CREATE PROCEDURE dbo.p AS SELECT 1;");
            d.EditedSinceMeasured.Should().BeTrue("default fail safe (C-05)");
            d.RuntimeObjectsMeasured.Should().BeFalse();
        }

        [Fact]
        public void Fixed_lines_title_opening_journal_cleanup()
        {
            var d = Fixture("f.sql", "CREATE PROCEDURE dbo.p AS SELECT 1;") with { EditedSinceMeasured = false, RuntimeObjectsMeasured = true };
            var lines = Lines(RawDiagnosticsDisclosure.DescribeForConfirm(new[] { d }, "SQL01"));
            lines[0].Should().Be("What Full Diagnostics will change on SQL01");
            lines[1].Should().Be("These objects are created or updated in master on the target server:");
            lines.Should().Contain("- dbo.p (procedure, installed by f.sql)");
            lines.Should().Contain("Each install is recorded in the change journal (Change Ledger).");
            lines.Should().Contain("These procedures and result tables stay on the server after the run unless you tick \"Remove the diagnostic "
                + "procedures and result tables when the run finishes\". That removes only the procedures and tables this run created; "
                + "any that were already there stay, and the tables kept are named after the run.");
            RawDiagnosticsDisclosure.TitleFor("2 servers").Should().Be("What Full Diagnostics will change on 2 servers");
        }

        [Fact]
        public void Active_option_line()
        {
            var d = Fixture("f.sql", "EXEC sp_configure 'Ole Automation Procedures', 1;\nRECONFIGURE;");
            Lines(RawDiagnosticsDisclosure.DescribeForConfirm(new[] { d }, "S1")).Should().Contain(
                "Ole Automation Procedures: may be switched on during the run." + Tail + "'Ole Automation Procedures').");
        }

        private static ScriptDisclosure ShippedSpTriage()
        {
            var c = ShippedScripts.Entries(Root).Single(e => e.ScriptPath == "SQLDBA.ORG.sp_triage.sql");
            return RawDiagnosticsDisclosure.ForSelected(new[] { Config(c.ScriptPath, c.ExecutionParameters) }, Root).Single();
        }

        /// <summary>Gate GT-02 (fix-1), the MIXED case: the shipped sp_triage with its shipped EXEC line holds INACTIVE
        /// switch-ons (gated on @EnableXpCmdShell = 1) beside ACTIVE switch-offs (value 0). An option with any active change
        /// is never "not changed": both options read "may be switched off" | the gated sentence checked first: red.</summary>
        [Fact]
        public void Shipped_sp_triage_options_read_may_be_switched_off()
        {
            var d = ShippedSpTriage();
            d.SettingChanges.Should().Contain(c => !c.ActiveForExecLine && c.InactiveBy != null, "precondition: an inactive switch-on");
            d.SettingChanges.Should().Contain(c => c.ActiveForExecLine && c.Value == 0, "precondition: an active switch-off");
            var lines = Lines(RawDiagnosticsDisclosure.DescribeForConfirm(new[] { d }, "S1"));
            foreach (var o in new[] { "xp_cmdshell", "show advanced options" })
            {
                lines.Should().Contain(l => l.StartsWith(o + ": may be switched off during the run." + Tail, StringComparison.Ordinal)
                    && l.Contains("'xp_cmdshell'") && l.Contains("'show advanced options'"), $"{o} has an active change");
                lines.Should().NotContain(l => l.StartsWith(o + ": not changed", StringComparison.Ordinal));
            }
        }

        /// <summary>The gated sentence family (B-01 row 1): every change to the option is inactive for the EXEC line
        /// (the shipped sp_triage reduced to its inactive switch-ons).</summary>
        [Fact]
        public void Inactive_option_line_when_every_change_is_inactive()
        {
            var full = ShippedSpTriage();
            var d = full with { SettingChanges = full.SettingChanges.Where(c => !c.ActiveForExecLine).ToArray() };
            var lines = Lines(RawDiagnosticsDisclosure.DescribeForConfirm(new[] { d }, "S1"));
            lines.Should().Contain("xp_cmdshell: not changed with the current settings (SQLDBA.ORG.sp_triage.sql changes it only when "
                + "@EnableXpCmdShell = 1; the EXEC line leaves it at 0).");
            lines.Should().NotContain(l => l.StartsWith("xp_cmdshell: may be", StringComparison.Ordinal));
        }

        /// <summary>Gate GT-05 (fix-1): a script the footprint has no entry for (an operator-added file) is
        /// EditedSinceMeasured, carries no runtime objects and says so | treat a missing entry as unedited: red.</summary>
        [Fact]
        public void A_script_with_no_footprint_entry_is_flagged()
        {
            File.WriteAllText(Path.Combine(_base, "scripts", "operator-added.sql"), "CREATE PROCEDURE dbo.op AS SELECT 1;\n");
            var d = RawDiagnosticsDisclosure.ForSelected(new[] { Config("operator-added.sql") }, _base).Single();
            d.ParseFailed.Should().BeFalse();
            d.EditedSinceMeasured.Should().BeTrue("no footprint hash vouches for it");
            d.RuntimeObjects.Should().BeEmpty();
            d.RuntimeObjectsMeasured.Should().BeFalse();
            Lines(RawDiagnosticsDisclosure.DescribeForConfirm(new[] { d }, "S1")).Should().Contain(
                "operator-added.sql: This script was changed on this install; objects it creates at run time were not measured.");
        }

        [Fact]
        public void Web_request_line_names_the_url()
        {
            var d = Fixture("w.sql", "DECLARE @o INT; EXEC sp_OACreate 'MSXML2.ServerXMLHTTP', @o OUT;\n"
                + "EXEC sp_OAMethod @o, 'open', NULL, 'GET', 'https://example.test/builds', 'false';");
            Lines(RawDiagnosticsDisclosure.DescribeForConfirm(new[] { d }, "S1")).Should().Contain(
                "w.sql makes the SQL Server fetch https://example.test/builds");
        }

        [Fact]
        public void Web_request_line_when_the_url_is_not_a_literal()
        {
            var d = Fixture("w.sql", "DECLARE @o INT, @u NVARCHAR(100) = CONCAT(N'ht', N'tp'); EXEC sp_OACreate 'MSXML2.ServerXMLHTTP', @o OUT;\n"
                + "EXEC sp_OAMethod @o, 'open', NULL, 'GET', @u, 'false';");
            Lines(RawDiagnosticsDisclosure.DescribeForConfirm(new[] { d }, "S1")).Should().Contain(
                "w.sql makes the SQL Server open a web connection through MSXML2.ServerXMLHTTP; the address is not written in the script.");
        }

        [Fact]
        public void Runtime_objects_and_tables_stay_lines()
        {
            var d = Fixture("r.sql", "CREATE PROCEDURE dbo.p AS SELECT 1;") with
            {
                EditedSinceMeasured = false,
                RuntimeObjectsMeasured = true,
                RuntimeObjects = new[]
                {
                    new DisclosedObject("dbo", "results_t", DisclosedKind.Table),
                    new DisclosedObject("dbo", "job_p", DisclosedKind.Procedure) { Database = "msdb" },
                },
            };
            var lines = Lines(RawDiagnosticsDisclosure.DescribeForConfirm(new[] { d }, "S1"));
            lines.Should().Contain("- dbo.results_t (table, created when r.sql runs)");
            lines.Should().Contain("- msdb.dbo.job_p (procedure, created when r.sql runs)", "the database is named when it is not master (C-13)");
            lines.Should().Contain("Tables the scripts write their results to, kept unless the clean-up box is ticked: dbo.results_t.");
            lines.Should().NotContain(l => l.Contains("not been measured") || l.Contains("not measured"));
        }

        /// <summary>Lane bundle-client-reported-sqltriage-bugs: a runtime object READ from the script (footprint measuredAt
        /// null) is said to be read, never shown as measured.</summary>
        [Fact]
        public void Runtime_objects_read_from_the_script_say_they_were_not_measured()
        {
            var d = Fixture("s.sql", "CREATE PROCEDURE dbo.p AS SELECT 1;") with
            {
                EditedSinceMeasured = false,
                RuntimeObjectsMeasured = true,
                RuntimeObjectsReadFromScript = true,
                RuntimeObjects = new[] { new DisclosedObject("dbo", "out_t", DisclosedKind.Table) },
            };
            var lines = Lines(RawDiagnosticsDisclosure.DescribeForConfirm(new[] { d }, "S1"));
            lines.Should().Contain("- dbo.out_t (table, created when s.sql runs; read from the script, not measured on a server)");
            lines.Should().Contain("s.sql: The objects this script creates at run time were read from the script, not measured on a server.");
        }

        /// <summary>The shipped footprint: stpChecklist's runtime table was read, not measured; sp_Blitz's was measured.</summary>
        [Fact]
        public void The_shipped_footprint_marks_the_read_entry_and_only_it()
        {
            RawDiagnosticsFootprint.RuntimeObjectsNotMeasured("scripts/stpChecklist_Seguranca.sql").Should().BeTrue();
            RawDiagnosticsFootprint.RuntimeObjectsNotMeasured("scripts/sp_Blitz.sql").Should().BeFalse();
            RawDiagnosticsFootprint.RuntimeObjectsNotMeasured("scripts/SQLDBA.ORG.sp_triage.sql").Should().BeFalse();
            RawDiagnosticsFootprint.RuntimeObjectsNotMeasured("scripts/not-shipped.sql").Should().BeFalse();
        }

        [Fact]
        public void Not_measured_and_signed_update_lines()
        {
            var unmeasured = Fixture("u.sql", "SELECT 1;") with { EditedSinceMeasured = false, RuntimeObjectsMeasured = false };
            var signed = Fixture("s.sql", "SELECT 1;") with { EditedSinceMeasured = true, SignedUpdate = true };
            var lines = Lines(RawDiagnosticsDisclosure.DescribeForConfirm(new[] { unmeasured, signed }, "S1"));
            lines.Should().Contain("u.sql: The objects this script creates at run time have not been measured.");
            lines.Should().Contain("s.sql: This script was updated by a signed SQLTriage script update; objects it creates at run time were not measured.");
            lines.Should().NotContain(l => l.StartsWith("s.sql: This script was changed", StringComparison.Ordinal));
        }

        /// <summary>The five shipped enabled scripts disclose without a parse failure and are not edited.</summary>
        [Fact]
        public void The_five_shipped_scripts_are_unedited_and_readable()
        {
            var enabled = ShippedScripts.Entries(Root).Where(e => e.Enabled).Select(e => Config(e.ScriptPath, e.ExecutionParameters)).ToList();
            enabled.Should().HaveCount(5);
            var ds = RawDiagnosticsDisclosure.ForSelected(enabled, Root);
            ds.Should().OnlyContain(d => !d.ParseFailed && !d.EditedSinceMeasured && !d.SignedUpdate);
        }
    }

    /// <summary>
    /// The release footprint (R5, critics B-05/B-06): an EMBEDDED resource holding the ScriptHash of every shipped .sql
    /// under scripts/ (every entry of Config/script-configurations.json) and BPScripts/ (top level), stamped from the
    /// lane's final tree. Edit one byte of a shipped script without re-stamping and the first row goes red.
    /// </summary>
    public class RawDiagnosticsFootprintTests
    {
        private readonly ITestOutputHelper _out;
        public RawDiagnosticsFootprintTests(ITestOutputHelper output) => _out = output;

        internal static SortedDictionary<string, string> TreeHashes()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var d = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in ShippedScripts.Entries(root))
                d["scripts/" + e.ScriptPath] = ScriptHash.Of(File.ReadAllText(Path.Combine(root, "scripts", e.ScriptPath)));
            foreach (var f in Directory.GetFiles(Path.Combine(root, "BPScripts"), "*.sql", SearchOption.TopDirectoryOnly))
                d["BPScripts/" + Path.GetFileName(f)] = ScriptHash.Of(File.ReadAllText(f));
            return d;
        }

        [Fact]
        public void Footprint_hash_matches_every_enabled_shipped_script()
        {
            var tree = TreeHashes();
            foreach (var kv in tree) _out.WriteLine($"\"{kv.Key}\": {{ \"sha256\": \"{kv.Value}\" }},");
            var embedded = RawDiagnosticsFootprint.Files;
            embedded.Keys.Should().BeEquivalentTo(tree.Keys, "the footprint names every shipped script, and nothing else");
            foreach (var kv in tree)
                embedded[kv.Key].Should().Be(kv.Value, $"{kv.Key} changed since the footprint was stamped: re-stamp Config/raw-diagnostics-footprint.json");
        }

        [Fact]
        public void Footprint_is_read_from_the_assembly()
        {
            var stale = Path.Combine(AppContext.BaseDirectory, "Config", "raw-diagnostics-footprint.json");
            Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
            var existed = File.Exists(stale);
            existed.Should().BeFalse("the footprint is never shipped as a loose file (no Content item, B-06)");
            try
            {
                File.WriteAllText(stale, "{ \"files\": { \"scripts/sp_Blitz.sql\": { \"sha256\": \"stale\" } } }");
                var loaded = RawDiagnosticsFootprint.Load();
                loaded["scripts/sp_Blitz.sql"].Should().NotBe("stale", "a copy on disk cannot vouch for itself");
                loaded.Should().HaveCount(TreeHashes().Count);
            }
            finally { File.Delete(stale); }
        }

        /// <summary>C-05: the ONE key derivation; the runner and ForSelected both call it.</summary>
        [Fact]
        public void KeyFor_is_scripts_slash_the_path_with_forward_slashes()
        {
            RawDiagnosticsFootprint.KeyFor(new ScriptConfiguration { ScriptPath = "sp_Blitz.sql" }).Should().Be("scripts/sp_Blitz.sql");
            RawDiagnosticsFootprint.KeyFor(new ScriptConfiguration { ScriptPath = "sub\\a.sql" }).Should().Be("scripts/sub/a.sql");
        }

        /// <summary>R5: every runtimeObjects list in the footprint names only the known kinds, and a file whose list is
        /// absent reads as NOT measured (null), never as "creates nothing".</summary>
        [Fact]
        public void Runtime_objects_are_read_from_the_assembly_and_absent_means_not_measured()
        {
            var runtime = RawDiagnosticsFootprint.LoadRuntime();
            foreach (var kv in runtime)
                _out.WriteLine($"{kv.Key}: {kv.Value.Count} runtime object(s): {string.Join(", ", kv.Value.Select(o => o.Database + "." + o.Qualified + " " + o.Kind))}");
            foreach (var key in RawDiagnosticsFootprint.Files.Keys.Where(k => !runtime.ContainsKey(k)))
                RawDiagnosticsFootprint.RuntimeObjects(key).Should().BeNull($"{key} has no measured list: not measured");
            RawDiagnosticsFootprint.RuntimeObjects("scripts/not-shipped.sql").Should().BeNull();
        }

        // ---- SQL Server 2008 (lane sp-triage-installs-on-sql-2008, 2026-10-22) ----------------------------------------
        // sp_triage installs and runs on SQL Server 2008. No 2008 instance exists on the build box, so these four rows ARE
        // the 2008 proof: the parser for syntax, and three tripwires over hand baselines for what the parser cannot see.
        // WIDENED (lane bundle-sp-triage-5, 2026-11-05), closing the known gaps of gate F1 (2026-10-22; queue item
        // sp-triage-2008-census-covers-functions-and-derived-columns): the object row also counts an UNQUALIFIED table-valued
        // function in FROM (STRING_SPLIT(...)) and a schema-qualified system SCALAR function (sys.fn_hadr_is_primary_replica(...)),
        // and the column row follows SELECT * (or alias.*) through a derived table to the system objects under it. Still not
        // seen: a column reached through SELECT * of a CTE or of a UNION in a derived table, and anything in dynamic SQL.

        private static string SpTriageText() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        /// <summary>The product GO splitter's batches, each with the FILE line it starts on. Split drops only the
        /// "GO\r" of a GO line and keeps every '\n', so a batch starts one line after the newlines before it.</summary>
        internal static List<(string Text, int StartLine)> SpTriageBatches()
        {
            var list = new List<(string Text, int StartLine)>();
            var line = 1;
            foreach (var b in SqlGoBatchSplitter.Split(SpTriageText()))
            {
                list.Add((b, line));
                line += b.Count(ch => ch == '\n');
            }
            return list;
        }

        /// <summary>
        /// I-1, STRUCTURE (ScriptDom TSql100Parser = SQL Server 2008 T-SQL): every batch parses with zero errors. A
        /// 2012+ construct (an inline INDEX on a table variable, IIF, THROW, OFFSET/FETCH) is a parse error here, so it
        /// cannot come back unseen. Syntax only: a newer NAME that parses as an ordinary call or reference is left to the
        /// three tripwires below, which have the known gaps listed above. Errors are reported by FILE line.
        /// </summary>
        [Fact]
        public void Shipped_sp_triage_parses_as_SQL_Server_2008()
        {
            var errors = new List<string>();
            var parsed = 0;
            foreach (var (text, start) in SpTriageBatches())
            {
                if (string.IsNullOrWhiteSpace(text)) continue;
                new SD.TSql100Parser(initialQuotedIdentifiers: true).Parse(new StringReader(text), out var errs);
                parsed++;
                foreach (var e in errs) errors.Add($"line {start + e.Line - 1} col {e.Column}: {e.Message}");
            }
            parsed.Should().BeGreaterThan(0, "a parse of nothing proves nothing");
            errors.Should().BeEmpty("sp_triage must parse as SQL Server 2008 T-SQL (TSql100Parser), or CREATE PROCEDURE "
                + "fails on a 2008 server and nothing runs. Use a 2008 form (for an index on a table variable: a UNIQUE "
                + "constraint with a tiebreaker column). Errors: " + string.Join(" | ", errors));
        }

        /// <summary>Every batch parsed as 2008 T-SQL and walked by one <see cref="Sql2008Census"/>.</summary>
        internal static Sql2008Census TakeSql2008Census()
        {
            var c = new Sql2008Census();
            foreach (var (text, start) in SpTriageBatches())
            {
                if (string.IsNullOrWhiteSpace(text)) continue;
                var tree = new SD.TSql100Parser(initialQuotedIdentifiers: true).Parse(new StringReader(text), out var errs);
                errs.Should().BeEmpty("a census over a tree with parse errors can miss a reference (see Shipped_sp_triage_parses_as_SQL_Server_2008)");
                c.LineOffset = start - 1;
                tree.Accept(c);
            }
            return c;
        }

        /// <summary>
        /// I-3, STRUCTURE (ScriptDom) over a HAND BASELINE: this is a TRIPWIRE over <see cref="Sql2008BaselineObjects"/>,
        /// not a proof that each listed object exists on SQL Server 2008 (that rests on the docs and on reading).
        /// A missing object fails at run time with Msg 208 when its statement recompiles, and a TRY/CATCH at the same
        /// level does NOT catch it, so on 2008 it aborts the whole run. So every static (outside dynamic SQL) TABLE
        /// reference (a table, a view, or a schema-qualified table-valued function) to a system object (schema sys or
        /// INFORMATION_SCHEMA, anything in msdb, a dbo.sys* compatibility view), every schema-qualified call of a system
        /// SCALAR function (sys.fn_...(...)), and every UNQUALIFIED table-valued function in FROM (a built-in such as
        /// STRING_SPLIT, keyed by its bare name; sp_triage creates no function, and a bare name has no OBJECT_ID guard, so
        /// it can only be on the baseline) is EITHER on the 2008 baseline OR inside the THEN branch of an IF whose predicate AND-s
        /// <c>OBJECT_ID(N'schema.name') IS NOT NULL</c> naming that same object. <c>@SQLVersion</c> does not count: it
        /// is 10 on both 2008 and 2008 R2. The ELSE branch, an OR, or a NOT does not count.
        /// </summary>
        [Fact]
        public void Shipped_sp_triage_guards_every_post_2008_object()
        {
            var c = TakeSql2008Census();
            foreach (var h in c.Objects.Where(h => h.Guarded)) _out.WriteLine($"guarded: line {h.Line} {h.Obj}");
            c.Objects.Count.Should().BeGreaterThan(50, "a census that finds no system object is green on nothing");
            Sql2008GuardedObjects.Should().NotIntersectWith(Sql2008BaselineObjects, "a guarded object is newer than 2008, so it is not on the baseline");
            c.Objects.Where(h => h.Guarded).Select(h => h.Obj).Distinct()
                .Should().BeEquivalentTo(Sql2008GuardedObjects, "the census must see every guard it is meant to see (a census that finds no guard is green on nothing)");
            var bad = c.Objects.Where(h => !h.Guarded && !Sql2008BaselineObjects.Contains(h.Obj))
                .Select(h => $"line {h.Line}: {h.Obj}").Distinct().ToList();
            bad.Should().BeEmpty("each system object sp_triage names outside dynamic SQL must exist on SQL Server 2008, or sit "
                + "under IF OBJECT_ID(N'<that object>') IS NOT NULL with an ELSE that writes a #sp_triage_skipped row. Add it "
                + "to Sql2008BaselineObjects only after checking SQL Server 2008 has it, else guard it. Unlisted: "
                + string.Join(" | ", bad));
        }

        /// <summary>
        /// I-2, STRUCTURE (ScriptDom) over a HAND BASELINE: a TRIPWIRE over <see cref="Sql2008BaselineColumns"/>, not a
        /// proof that SQL Server 2008 has each column. A missing COLUMN of an EXISTING system object fails CREATE
        /// PROCEDURE with Msg 207 (deferred name resolution covers missing objects, never missing columns), so nothing
        /// installs. Each column reference is resolved to its table source by alias within its query, walking outward for
        /// correlated references; an unqualified column in a query over several sources is counted against every system
        /// source in it. A derived table whose select list is SELECT * (or alias.*) passes its system sources through, so
        /// x.col over (SELECT * FROM sys.v) AS x counts as sys.v.col. Every (system object, column) pair outside dynamic SQL
        /// and outside an I-3 guard for that object must be on the baseline.
        /// </summary>
        [Fact]
        public void Shipped_sp_triage_reads_only_2008_baseline_columns_statically()
        {
            var c = TakeSql2008Census();
            c.Columns.Count.Should().BeGreaterThan(100, "a census that resolves no column is green on nothing");
            var bad = c.Columns.Where(h => !h.Guarded && !Sql2008BaselineColumns.Contains(h.Obj + "." + h.Column))
                .Select(h => $"line {h.Line}: {h.Obj}.{h.Column}").Distinct().ToList();
            bad.Should().BeEmpty("each system-object column sp_triage reads outside dynamic SQL must exist on SQL Server 2008, "
                + "or CREATE PROCEDURE fails there. Check SQL Server 2008 has the column and add it to Sql2008BaselineColumns, "
                + "or read it through dynamic SQL behind COL_LENGTH (the sys.dm_exec_query_stats block does this); if the column "
                + "is not on the system object at all, qualify it with its own alias. Unlisted: " + string.Join(" | ", bad));
        }

        /// <summary>
        /// The twin of I-2 for functions, STRUCTURE (ScriptDom TSql100 tree) over a HAND BASELINE: a TRIPWIRE over
        /// <see cref="Sql2008BaselineBuiltins"/>. The 2008 parser reads CONCAT, TRY_CONVERT, FORMAT or STRING_AGG as an
        /// ordinary function call, so Shipped_sp_triage_parses_as_SQL_Server_2008 stays green on them, but CREATE
        /// PROCEDURE fails on 2008 (Msg 195, not a recognized built-in function name). Every unqualified function call in
        /// an expression (a FunctionCall node with no call target; a table-valued function in FROM and a schema-qualified
        /// system function call are counted by Shipped_sp_triage_guards_every_post_2008_object instead) and
        /// every user-type name must be on the baseline; LOG with a base argument (2012+) is counted as LOG/2.
        /// </summary>
        [Fact]
        public void Shipped_sp_triage_calls_only_2008_baseline_builtins()
        {
            var c = TakeSql2008Census();
            c.Builtins.Count.Should().BeGreaterThan(100, "a census that finds no function call is green on nothing");
            var bad = c.Builtins.Where(h => !Sql2008BaselineBuiltins.Contains(h.Obj))
                .Select(h => $"line {h.Line}: {h.Obj}").Distinct().ToList();
            bad.Should().BeEmpty("each built-in function and type sp_triage uses outside dynamic SQL must exist on SQL Server "
                + "2008, or CREATE PROCEDURE fails there. Add it to Sql2008BaselineBuiltins only after checking, else use a "
                + "2008 form or move it into dynamic SQL behind a version test. Unlisted: " + string.Join(" | ", bad));
        }

        /// <summary>The six objects sp_triage reads that SQL Server 2008 RTM lacks, each under its own OBJECT_ID guard.</summary>
        internal static readonly HashSet<string> Sql2008GuardedObjects = new(StringComparer.Ordinal)
        {
            "sys.dm_os_volume_stats", "sys.dm_tcp_listener_states", "sys.dm_server_registry",
            "sys.dm_hadr_database_replica_states", "sys.availability_replicas", "sys.dm_hadr_availability_replica_states",
        };

        /// <summary>Measured 2026-10-22 from the lane tip with this census (lane sp-triage-installs-on-sql-2008): every
        /// unguarded system object sp_triage names statically. HAND list: each is believed present on SQL Server 2008.</summary>
        internal static readonly HashSet<string> Sql2008BaselineObjects = new(StringComparer.Ordinal)
        {
            "dbo.sysdatabases", "dbo.sysprocesses", "information_schema.columns", "information_schema.tables",
            "msdb.dbo.backupmediafamily", "msdb.dbo.backupset", "sys.all_columns", "sys.certificates", "sys.columns",
            "sys.configurations", "sys.database_files", "sys.databases", "sys.dm_db_index_usage_stats",
            "sys.dm_db_missing_index_columns", "sys.dm_db_missing_index_details", "sys.dm_db_missing_index_group_stats",
            "sys.dm_db_missing_index_groups", "sys.dm_db_partition_stats", "sys.dm_exec_cached_plans",
            "sys.dm_exec_connections", "sys.dm_exec_plan_attributes", "sys.dm_exec_procedure_stats",
            "sys.dm_exec_query_plan", "sys.dm_exec_requests", "sys.dm_exec_sessions", "sys.dm_exec_sql_text",
            "sys.dm_io_virtual_file_stats", "sys.dm_os_buffer_descriptors", "sys.dm_os_performance_counters",
            "sys.dm_os_ring_buffers", "sys.dm_os_schedulers", "sys.dm_os_sys_info", "sys.dm_os_wait_stats",
            "sys.dm_os_waiting_tasks", "sys.endpoints", "sys.linked_logins", "sys.master_files", "sys.messages",
            "sys.objects", "sys.schemas", "sys.server_principals", "sys.server_role_members", "sys.servers",
            "sys.sysprocesses",
            // Added 2026-11-19 (lane bundle-agent-job-history-limiter-checks: the SQL Agent job history limiter block reads
            // these statically). The five msdb tables and sys.partitions are SQL Server 2005+ per Microsoft's documentation;
            // BELIEVED, not measured on a 2008 instance. The block's msdb.sys.dm_db_partition_stats read is keyed
            // sys.dm_db_partition_stats by this census and was already listed.
            "msdb.dbo.sysjobhistory", "msdb.dbo.sysjobs", "msdb.dbo.sysjobschedules", "msdb.dbo.sysjobsteps",
            "msdb.dbo.sysschedules", "sys.partitions",
            // Added 2026-11-28 (lane bundle-client-run-scripts-and-client-asks: the @Anonymise map reads the default trace's
            // path). sys.traces is SQL Server 2005+ per Microsoft's documentation; BELIEVED, not measured on a 2008 instance.
            "sys.traces",
        };

        /// <summary>Measured 2026-10-22 from the lane tip with this census: every (system object, column) pair read
        /// statically and unguarded. HAND list (the critic's doc check found none newer than 2008; the docs have holes).</summary>
        internal static readonly HashSet<string> Sql2008BaselineColumns = new(StringComparer.Ordinal)
        {
            "dbo.sysdatabases.dbid", "dbo.sysdatabases.hour", "dbo.sysdatabases.name", "dbo.sysprocesses.dbid",
            "dbo.sysprocesses.hostname", "dbo.sysprocesses.login_time", "dbo.sysprocesses.net_address",
            "dbo.sysprocesses.program_name", "information_schema.columns.column_name",
            "information_schema.columns.table_name", "information_schema.columns.table_schema",
            "information_schema.tables.table_name", "msdb.dbo.backupmediafamily.backup_start_date",
            "msdb.dbo.backupmediafamily.database_name", "msdb.dbo.backupmediafamily.media_set_id",
            "msdb.dbo.backupmediafamily.physical_device_name", "msdb.dbo.backupmediafamily.recovery_model",
            "msdb.dbo.backupmediafamily.type", "msdb.dbo.backupmediafamily.week",
            "msdb.dbo.backupset.backup_start_date", "msdb.dbo.backupset.database_name",
            "msdb.dbo.backupset.media_set_id", "msdb.dbo.backupset.physical_device_name",
            "msdb.dbo.backupset.recovery_model", "msdb.dbo.backupset.type", "msdb.dbo.backupset.week",
            "sys.all_columns.name", "sys.all_columns.object_id", "sys.columns.name", "sys.columns.object_id",
            "sys.configurations.description", "sys.configurations.is_advanced", "sys.configurations.is_dynamic",
            "sys.configurations.maximum", "sys.configurations.minimum", "sys.configurations.name",
            "sys.configurations.value", "sys.configurations.value_in_use", "sys.database_files.state",
            "sys.database_files.type", "sys.databases.create_date", "sys.databases.database_id", "sys.databases.day",
            "sys.databases.is_auto_close_on", "sys.databases.is_auto_shrink_on", "sys.databases.is_read_only",
            "sys.databases.name", "sys.databases.page_verify_option", "sys.databases.page_verify_option_desc",
            "sys.databases.source_database_id", "sys.databases.state", "sys.databases.state_desc",
            "sys.databases.user_access", "sys.dm_db_index_usage_stats.database_id",
            "sys.dm_db_index_usage_stats.last_user_lookup", "sys.dm_db_index_usage_stats.last_user_scan",
            "sys.dm_db_index_usage_stats.last_user_seek", "sys.dm_db_index_usage_stats.last_user_update",
            "sys.dm_db_index_usage_stats.state", "sys.dm_db_index_usage_stats.user_access",
            "sys.dm_db_missing_index_columns.column_id", "sys.dm_db_missing_index_columns.column_name",
            "sys.dm_db_missing_index_columns.column_usage", "sys.dm_db_missing_index_details.database_id",
            "sys.dm_db_missing_index_details.avg_total_user_cost", "sys.dm_db_missing_index_details.avg_user_impact",
            "sys.dm_db_missing_index_details.equality_columns", "sys.dm_db_missing_index_details.included_columns",
            "sys.dm_db_missing_index_details.index_handle", "sys.dm_db_missing_index_details.inequality_columns",
            "sys.dm_db_missing_index_details.object_id", "sys.dm_db_missing_index_details.statement",
            "sys.dm_db_missing_index_details.user_scans", "sys.dm_db_missing_index_details.user_seeks",
            "sys.dm_db_missing_index_group_stats.avg_total_user_cost",
            "sys.dm_db_missing_index_group_stats.avg_user_impact",
            "sys.dm_db_missing_index_group_stats.equality_columns",
            "sys.dm_db_missing_index_group_stats.group_handle",
            "sys.dm_db_missing_index_group_stats.included_columns",
            "sys.dm_db_missing_index_group_stats.inequality_columns",
            "sys.dm_db_missing_index_group_stats.statement", "sys.dm_db_missing_index_group_stats.user_scans",
            "sys.dm_db_missing_index_group_stats.user_seeks", "sys.dm_db_missing_index_groups.avg_total_user_cost",
            "sys.dm_db_missing_index_groups.avg_user_impact", "sys.dm_db_missing_index_groups.equality_columns",
            "sys.dm_db_missing_index_groups.included_columns", "sys.dm_db_missing_index_groups.index_group_handle",
            "sys.dm_db_missing_index_groups.index_handle", "sys.dm_db_missing_index_groups.inequality_columns",
            "sys.dm_db_missing_index_groups.statement", "sys.dm_db_missing_index_groups.user_scans",
            "sys.dm_db_missing_index_groups.user_seeks", "sys.dm_db_partition_stats.index_id",
            "sys.dm_db_partition_stats.object_id", "sys.dm_db_partition_stats.row_count",
            "sys.dm_exec_cached_plans.cacheobjtype", "sys.dm_exec_cached_plans.dbid",
            "sys.dm_exec_cached_plans.millisecond", "sys.dm_exec_cached_plans.objectid",
            "sys.dm_exec_cached_plans.objtype", "sys.dm_exec_cached_plans.plan_handle",
            "sys.dm_exec_cached_plans.refcounts", "sys.dm_exec_cached_plans.second",
            "sys.dm_exec_cached_plans.size_in_bytes", "sys.dm_exec_cached_plans.total_elapsed_time",
            "sys.dm_exec_cached_plans.total_logical_writes", "sys.dm_exec_cached_plans.usecounts",
            "sys.dm_exec_connections.auth_scheme", "sys.dm_exec_connections.client_net_address",
            "sys.dm_exec_connections.encrypt_option", "sys.dm_exec_connections.endpoint_id",
            "sys.dm_exec_connections.local_net_address", "sys.dm_exec_connections.local_tcp_port",
            "sys.dm_exec_connections.net_transport", "sys.dm_exec_connections.protocol_type",
            "sys.dm_exec_connections.protocol_version", "sys.dm_exec_connections.section",
            "sys.dm_exec_connections.session_id", "sys.dm_exec_connections.summary",
            "sys.dm_exec_plan_attributes.attribute", "sys.dm_exec_plan_attributes.value",
            "sys.dm_exec_procedure_stats.database_id", "sys.dm_exec_procedure_stats.execution_count",
            "sys.dm_exec_procedure_stats.last_execution_time", "sys.dm_exec_procedure_stats.object_id",
            "sys.dm_exec_procedure_stats.total_elapsed_time", "sys.dm_exec_procedure_stats.total_logical_reads",
            "sys.dm_exec_procedure_stats.total_logical_writes", "sys.dm_exec_procedure_stats.total_physical_reads",
            "sys.dm_exec_procedure_stats.total_worker_time", "sys.dm_exec_query_plan.avg cpu time in ms",
            "sys.dm_exec_query_plan.dbid", "sys.dm_exec_query_plan.objectid", "sys.dm_exec_query_plan.query_plan",
            "sys.dm_exec_query_plan.rankio", "sys.dm_exec_query_plan.secondssavedperday",
            "sys.dm_exec_query_plan.total_elapsed_time", "sys.dm_exec_query_plan.total_mbsread",
            "sys.dm_exec_query_plan.total_mbswrite", "sys.dm_exec_requests.database_id",
            "sys.dm_exec_requests.section", "sys.dm_exec_requests.session_id", "sys.dm_exec_requests.summary",
            "sys.dm_exec_sessions.ansi_nulls", "sys.dm_exec_sessions.ansi_padding",
            "sys.dm_exec_sessions.ansi_warnings", "sys.dm_exec_sessions.arithabort",
            "sys.dm_exec_sessions.client_interface_name", "sys.dm_exec_sessions.client_version",
            "sys.dm_exec_sessions.concat_null_yields_null", "sys.dm_exec_sessions.host_name",
            "sys.dm_exec_sessions.login_name", "sys.dm_exec_sessions.nt_user_name",
            "sys.dm_exec_sessions.program_name", "sys.dm_exec_sessions.quoted_identifier",
            "sys.dm_exec_sessions.section", "sys.dm_exec_sessions.session_id", "sys.dm_exec_sessions.summary",
            "sys.dm_exec_sql_text.avg cpu time in ms", "sys.dm_exec_sql_text.dbid",
            "sys.dm_exec_sql_text.millisecond", "sys.dm_exec_sql_text.minute", "sys.dm_exec_sql_text.objectid",
            "sys.dm_exec_sql_text.rankio", "sys.dm_exec_sql_text.second", "sys.dm_exec_sql_text.text",
            "sys.dm_exec_sql_text.total_elapsed_time", "sys.dm_exec_sql_text.total_logical_writes",
            "sys.dm_exec_sql_text.total_mbsread", "sys.dm_exec_sql_text.total_mbswrite",
            "sys.dm_exec_sql_text.usecounts", "sys.dm_io_virtual_file_stats.database_id",
            "sys.dm_io_virtual_file_stats.file_id", "sys.dm_io_virtual_file_stats.io_stall",
            "sys.dm_io_virtual_file_stats.io_stall_read_ms", "sys.dm_io_virtual_file_stats.io_stall_write_ms",
            "sys.dm_io_virtual_file_stats.name", "sys.dm_io_virtual_file_stats.num_of_reads",
            "sys.dm_io_virtual_file_stats.num_of_writes",
            // 2026-11-19: SQL Server 2005+ per Microsoft docs; BELIEVED, not measured on 2008 (lane
            // sp-triage-cpu-units-and-io-gb: the GB/day figures read the byte counters, SpTriageIoBytesAndCpuUnitCensusTests).
            "sys.dm_io_virtual_file_stats.num_of_bytes_read", "sys.dm_io_virtual_file_stats.num_of_bytes_written",
            "sys.dm_os_buffer_descriptors.database_id",
            "sys.dm_os_performance_counters.cntr_type", "sys.dm_os_performance_counters.cntr_value",
            "sys.dm_os_performance_counters.counter_name", "sys.dm_os_performance_counters.instance_name",
            "sys.dm_os_performance_counters.object_name", "sys.dm_os_ring_buffers.record",
            "sys.dm_os_ring_buffers.ring_buffer_type", "sys.dm_os_ring_buffers.timestamp",
            "sys.dm_os_schedulers.active_workers_count", "sys.dm_os_schedulers.context_switches_count",
            "sys.dm_os_schedulers.cpu_id", "sys.dm_os_schedulers.current_tasks_count",
            "sys.dm_os_schedulers.current_workers_count", "sys.dm_os_schedulers.failed_to_create_worker",
            "sys.dm_os_schedulers.idle_switches_count", "sys.dm_os_schedulers.is_online",
            "sys.dm_os_schedulers.load_factor", "sys.dm_os_schedulers.parent_node_id",
            "sys.dm_os_schedulers.pending_disk_io_count", "sys.dm_os_schedulers.preemptive_switches_count",
            "sys.dm_os_schedulers.status", "sys.dm_os_schedulers.work_queue_count", "sys.dm_os_sys_info.cpu_count",
            "sys.dm_os_sys_info.cpu_ticks", "sys.dm_os_sys_info.hyperthread_ratio",
            "sys.dm_os_sys_info.max_workers_count", "sys.dm_os_sys_info.minute", "sys.dm_os_sys_info.ms_ticks",
            "sys.dm_os_sys_info.sqlserver_start_time", "sys.dm_os_sys_info.sqlserver_start_time_ms_ticks",
            "sys.dm_os_wait_stats.wait_time_ms", "sys.dm_os_wait_stats.wait_type",
            "sys.dm_os_wait_stats.waiting_tasks_count", "sys.dm_os_waiting_tasks.blocking_session_id",
            "sys.dm_os_waiting_tasks.resource_description", "sys.dm_os_waiting_tasks.session_id",
            "sys.dm_os_waiting_tasks.wait_duration_ms", "sys.dm_os_waiting_tasks.wait_type",
            "sys.endpoints.endpoint_id", "sys.endpoints.is_admin_endpoint", "sys.endpoints.name",
            "sys.endpoints.principal_id", "sys.endpoints.protocol", "sys.endpoints.protocol_desc",
            "sys.endpoints.state", "sys.endpoints.state_desc", "sys.endpoints.type", "sys.endpoints.type_desc",
            "sys.linked_logins.server_id", "sys.master_files.database_id", "sys.master_files.file_id",
            "sys.master_files.size", "sys.master_files.size_mbs", "sys.master_files.type", "sys.messages.eventcount",
            "sys.messages.hour", "sys.messages.language_id", "sys.messages.message_id", "sys.messages.text",
            "sys.objects.avg cpu time in ms", "sys.objects.avg_total_user_cost", "sys.objects.avg_user_impact",
            "sys.objects.equality_columns", "sys.objects.included_columns", "sys.objects.inequality_columns",
            "sys.objects.name", "sys.objects.object_id", "sys.objects.rankio", "sys.objects.schema_id",
            "sys.objects.statement", "sys.objects.type_desc", "sys.objects.user_scans", "sys.objects.user_seeks",
            "sys.schemas.avg cpu time in ms", "sys.schemas.name", "sys.schemas.rankio", "sys.schemas.schema_id",
            "sys.server_principals.create_date", "sys.server_principals.name", "sys.server_principals.principal_id",
            "sys.server_role_members.member_principal_id", "sys.server_role_members.role_principal_id",
            "sys.servers.is_linked", "sys.servers.name", "sys.servers.server_id", "sys.sysprocesses.database_id",
            "sys.sysprocesses.dbid", "sys.sysprocesses.name", "sys.sysprocesses.status",
            // Added 2026-11-19 (lane bundle-agent-job-history-limiter-checks): every column the SQL Agent job history
            // limiter block reads from the objects added above. BELIEVED on SQL Server 2008 from Microsoft's documentation,
            // not measured on a 2008 instance.
            "msdb.dbo.sysjobhistory.instance_id", "msdb.dbo.sysjobhistory.run_date", "msdb.dbo.sysjobs.enabled",
            "msdb.dbo.sysjobs.job_id", "msdb.dbo.sysjobschedules.job_id", "msdb.dbo.sysjobschedules.schedule_id",
            "msdb.dbo.sysjobsteps.command", "msdb.dbo.sysjobsteps.job_id", "msdb.dbo.sysschedules.enabled",
            "msdb.dbo.sysschedules.schedule_id", "sys.partitions.index_id", "sys.partitions.object_id",
            "sys.partitions.rows",
            // Added 2026-11-28 (lane bundle-client-run-scripts-and-client-asks): the columns the @Anonymise name map reads
            // statically. Each is on its object since SQL Server 2005 per Microsoft's documentation (sys.dm_exec_sessions,
            // sys.server_principals, sys.master_files, sys.traces); BELIEVED, not measured on a 2008 instance.
            "sys.dm_exec_sessions.nt_domain", "sys.dm_exec_sessions.original_login_name", "sys.master_files.physical_name",
            "sys.server_principals.type", "sys.traces.is_default", "sys.traces.path",
            // Added 2026-11-28 by the full build of the same lane: the @Anonymise map seeds each linked server's data source.
            // sys.servers.data_source is on sys.servers since SQL Server 2005 per Microsoft's documentation; BELIEVED, not
            // measured on a 2008 instance.
            "sys.servers.data_source",
            // Added 2026-12-01 (lane antigravity-waves-1-7-land, class K9): the volume read takes ONLINE files only
            // (mf.state = 0). sys.master_files.state is on sys.master_files since SQL Server 2005 per Microsoft's
            // documentation page "sys.master_files (Transact-SQL)"; BELIEVED, not measured on a 2008 instance.
            "sys.master_files.state",
        };

        /// <summary>Measured 2026-10-22 from the lane tip with this census: every built-in function name and user-type
        /// name sp_triage uses statically. HAND list: each is believed present on SQL Server 2008.</summary>
        internal static readonly HashSet<string> Sql2008BaselineBuiltins = new(StringComparer.Ordinal)
        {
            "ABS", "AVG", "BINARY_CHECKSUM", "CEILING", "CHAR", "CHARINDEX", "CHECKSUM_AGG", "COL_LENGTH", "COUNT", "COUNT_BIG", "DATABASEPROPERTYEX",
            "DATALENGTH", "DATEADD", "DATEDIFF", "DATEPART", "DB_ID", "DB_NAME", "DEFAULT_DOMAIN", "ERROR_MESSAGE", "ERROR_NUMBER",
            "FLOOR", "GETDATE", "GETUTCDATE", "HAS_DBACCESS", "HAS_PERMS_BY_NAME", "HASHBYTES", "IS_SRVROLEMEMBER", "ISDATE", "ISNULL", "LEN",
            "LOG", "LOWER", "LTRIM", "MAX", "MIN", "NCHAR", "OBJECT_ID", "OBJECT_NAME", "OBJECT_SCHEMA_NAME", "PARSENAME", "PATINDEX",
            "PWDCOMPARE", "QUOTENAME", "RAND", "RANK", "REPLACE", "REPLICATE", "REVERSE", "ROUND", "ROW_NUMBER",
            "RTRIM", "SERVERPROPERTY", "SQRT", "STDEVP", "STUFF", "SUBSTRING", "SUM", "TYPE SYSNAME", "UPPER",
            // DATALENGTH (SQL Server 2000+) and OBJECT_SCHEMA_NAME (2005 SP2+) were added 2026-10-27 from Microsoft's
            // documentation, not measured on a 2008 instance (lane bundle-sp-triage-fixes-b).
            // IS_SRVROLEMEMBER (SQL Server 2005+) was added 2026-11-06 from Microsoft documentation, not measured on 2008
            // (lane sp-triage-lowpriv-output: the @CanReadRegistry gate).
            // BINARY_CHECKSUM and CHECKSUM_AGG (SQL Server 2000+) were added 2026-11-14 from Microsoft documentation, not
            // measured on 2008 (lane sp-triage-section-18-index-suggestions: the missing-index name's hash of the include ids).
            // ISDATE (SQL Server 2000+) was added 2026-11-19 from Microsoft documentation, not measured on 2008 (lane
            // bundle-agent-job-history-limiter-checks: the run_date guard of the SQL Agent job history limiter block).
            "HOST_NAME",
            // HOST_NAME (SQL Server 2000+) was added 2026-11-28 from Microsoft documentation, not measured on 2008 (lane
            // bundle-client-run-scripts-and-client-asks: the @Anonymise map seeds the client machine name).
        };

#nullable disable
        // BEGIN Sql2008Census. C# 5 on purpose: the three baselines above were measured (2026-10-22) by compiling this
        // exact text with PowerShell Add-Type (no such script is in this repo), so keep it free of newer syntax and it can
        // be re-measured the same way.
        // It reads STRUCTURE: the ScriptDom parse tree of a script (a TSqlFragmentVisitor). The hand baselines its
        // findings are compared with are tripwires, as the facts above say.
        internal sealed class Sql2008Census : SD.TSqlFragmentVisitor
        {
            internal sealed class Hit { public string Obj; public string Column; public int Line; public bool Guarded; }
            private sealed class Src { public string Alias; public string Obj; }
            public readonly List<Hit> Objects = new List<Hit>();
            public readonly List<Hit> Columns = new List<Hit>();
            public readonly List<Hit> Builtins = new List<Hit>();
            public int LineOffset;
            private readonly List<HashSet<string>> _guards = new List<HashSet<string>>();
            private readonly List<List<Src>> _scopes = new List<List<Src>>();

            private static string V(SD.Identifier i) { return i == null ? null : i.Value.ToLowerInvariant(); }

            private static string Tail2(string dotted)
            {
                var p = dotted.Split('.');
                return p.Length < 2 ? null : p[p.Length - 2] + "." + p[p.Length - 1];
            }

            /// <summary>The system object a name points at, lower case: schema.name for schema sys or
            /// INFORMATION_SCHEMA in any database, msdb.schema.name for anything in msdb, dbo.name for a dbo.sys*
            /// compatibility view in master, tempdb or the current database; null for anything else.</summary>
            internal static string SystemKey(SD.SchemaObjectName s)
            {
                if (s == null || s.BaseIdentifier == null) return null;
                string db = V(s.DatabaseIdentifier), sc = V(s.SchemaIdentifier), b = V(s.BaseIdentifier);
                if (b.StartsWith("#") || b.StartsWith("@")) return null;
                if (sc == "sys" || sc == "information_schema") return sc + "." + b;
                if (db == "msdb") return "msdb." + (sc ?? "dbo") + "." + b;
                if ((sc == null || sc == "dbo") && (db == null || db == "master" || db == "tempdb") && b.StartsWith("sys")) return "dbo." + b;
                return null;
            }

            private static void Conjuncts(SD.BooleanExpression e, List<SD.BooleanExpression> into)
            {
                var p = e as SD.BooleanParenthesisExpression;
                if (p != null) { Conjuncts(p.Expression, into); return; }
                var b = e as SD.BooleanBinaryExpression;
                if (b != null && b.BinaryExpressionType == SD.BooleanBinaryExpressionType.And)
                {
                    Conjuncts(b.FirstExpression, into);
                    Conjuncts(b.SecondExpression, into);
                    return;
                }
                into.Add(e);
            }

            /// <summary>The objects an IF predicate proves present: each AND-ed term OBJECT_ID(N'..schema.name') IS NOT
            /// NULL, as schema.name. A term under OR or NOT proves nothing.</summary>
            internal static HashSet<string> ProvenPresent(SD.BooleanExpression predicate)
            {
                var set = new HashSet<string>();
                var terms = new List<SD.BooleanExpression>();
                Conjuncts(predicate, terms);
                foreach (var t in terms)
                {
                    var n = t as SD.BooleanIsNullExpression;
                    if (n == null || !n.IsNot) continue;
                    var f = n.Expression as SD.FunctionCall;
                    if (f == null || f.CallTarget != null || f.Parameters.Count < 1
                        || !string.Equals(f.FunctionName.Value, "OBJECT_ID", StringComparison.OrdinalIgnoreCase)) continue;
                    var lit = f.Parameters[0] as SD.StringLiteral;
                    if (lit == null) continue;
                    var k = Tail2(lit.Value.Replace("[", "").Replace("]", "").ToLowerInvariant());
                    if (k != null) set.Add(k);
                }
                return set;
            }

            private bool GuardedFor(string key)
            {
                var t = Tail2(key);
                foreach (var g in _guards) if (g.Contains(t)) return true;
                return false;
            }

            public override void ExplicitVisit(SD.IfStatement node)
            {
                node.Predicate.Accept(this);
                _guards.Add(ProvenPresent(node.Predicate));
                node.ThenStatement.Accept(this);
                _guards.RemoveAt(_guards.Count - 1);
                if (node.ElseStatement != null) node.ElseStatement.Accept(this);
            }

            private void Collect(SD.TableReference t, List<Src> l)
            {
                if (t == null) return;
                var nt = t as SD.NamedTableReference;
                if (nt != null) { l.Add(new Src { Alias = nt.Alias != null ? V(nt.Alias) : V(nt.SchemaObject.BaseIdentifier), Obj = SystemKey(nt.SchemaObject) }); return; }
                var ft = t as SD.SchemaObjectFunctionTableReference;
                if (ft != null) { l.Add(new Src { Alias = ft.Alias != null ? V(ft.Alias) : V(ft.SchemaObject.BaseIdentifier), Obj = SystemKey(ft.SchemaObject) }); return; }
                var qj = t as SD.QualifiedJoin;
                if (qj != null) { Collect(qj.FirstTableReference, l); Collect(qj.SecondTableReference, l); return; }
                var uj = t as SD.UnqualifiedJoin;
                if (uj != null) { Collect(uj.FirstTableReference, l); Collect(uj.SecondTableReference, l); return; }
                var jp = t as SD.JoinParenthesisTableReference;
                if (jp != null) { Collect(jp.Join, l); return; }
                var qd = t as SD.QueryDerivedTable;
                if (qd != null)
                {
                    var alias = qd.Alias != null ? V(qd.Alias) : "";
                    var through = StarSources(qd.QueryExpression);
                    if (through.Count == 0) l.Add(new Src { Alias = alias, Obj = null });
                    foreach (var o in through) l.Add(new Src { Alias = alias, Obj = o });
                    return;
                }
                var ta = t as SD.TableReferenceWithAlias;
                l.Add(new Src { Alias = ta != null && ta.Alias != null ? V(ta.Alias) : "", Obj = null });
            }

            private List<Src> FromOf(SD.FromClause f)
            {
                var l = new List<Src>();
                if (f != null) foreach (var t in f.TableReferences) Collect(t, l);
                return l;
            }

            /// <summary>The system objects a derived table's SELECT * (or alias.*) reaches: the system sources of its own
            /// FROM, all of them for *, the named alias's for alias.*. A UNION, or an explicit select list, passes none.</summary>
            private List<string> StarSources(SD.QueryExpression qe)
            {
                var r = new List<string>();
                var qp = qe as SD.QueryParenthesisExpression;
                while (qp != null) { qe = qp.QueryExpression; qp = qe as SD.QueryParenthesisExpression; }
                var qs = qe as SD.QuerySpecification;
                if (qs == null) return r;
                var inner = FromOf(qs.FromClause);
                foreach (var e in qs.SelectElements)
                {
                    var star = e as SD.SelectStarExpression;
                    if (star == null) continue;
                    string q = null;
                    if (star.Qualifier != null && star.Qualifier.Identifiers.Count > 0)
                        q = V(star.Qualifier.Identifiers[star.Qualifier.Identifiers.Count - 1]);
                    foreach (var s in inner)
                        if (s.Obj != null && (q == null || s.Alias == q) && !r.Contains(s.Obj)) r.Add(s.Obj);
                }
                return r;
            }

            public override void ExplicitVisit(SD.QuerySpecification n) { _scopes.Add(FromOf(n.FromClause)); base.ExplicitVisit(n); _scopes.RemoveAt(_scopes.Count - 1); }
            public override void ExplicitVisit(SD.UpdateSpecification n) { var l = FromOf(n.FromClause); Collect(n.Target, l); _scopes.Add(l); base.ExplicitVisit(n); _scopes.RemoveAt(_scopes.Count - 1); }
            public override void ExplicitVisit(SD.DeleteSpecification n) { var l = FromOf(n.FromClause); Collect(n.Target, l); _scopes.Add(l); base.ExplicitVisit(n); _scopes.RemoveAt(_scopes.Count - 1); }

            private void Obj(SD.SchemaObjectName s, int line)
            {
                var k = SystemKey(s);
                if (k != null) Objects.Add(new Hit { Obj = k, Line = line + LineOffset, Guarded = GuardedFor(k) });
            }
            public override void Visit(SD.NamedTableReference n) { Obj(n.SchemaObject, n.StartLine); }
            public override void Visit(SD.SchemaObjectFunctionTableReference n)
            {
                Obj(n.SchemaObject, n.StartLine);
                var s = n.SchemaObject;
                if (s != null && s.BaseIdentifier != null && s.SchemaIdentifier == null && s.DatabaseIdentifier == null && s.ServerIdentifier == null)
                    Bare(s.BaseIdentifier, n.StartLine);
            }
            public override void Visit(SD.GlobalFunctionTableReference n) { Bare(n.Name, n.StartLine); }
            public override void Visit(SD.BuiltInFunctionTableReference n) { Bare(n.Name, n.StartLine); }

            /// <summary>An unqualified table-valued function in FROM, keyed by its bare lower-case name: never guarded.</summary>
            private void Bare(SD.Identifier name, int line)
            {
                if (name != null) Objects.Add(new Hit { Obj = V(name), Line = line + LineOffset, Guarded = false });
            }

            public override void Visit(SD.ColumnReferenceExpression c)
            {
                if (c.ColumnType != SD.ColumnType.Regular || c.MultiPartIdentifier == null || _scopes.Count == 0) return;
                var ids = c.MultiPartIdentifier.Identifiers;
                var col = V(ids[ids.Count - 1]);
                var hits = new List<string>();
                if (ids.Count >= 2)
                {
                    var q = V(ids[ids.Count - 2]);
                    var found = false;
                    for (var i = _scopes.Count - 1; i >= 0 && !found; i--)
                        foreach (var s in _scopes[i])
                            if (s.Alias == q) { found = true; if (s.Obj != null && !hits.Contains(s.Obj)) hits.Add(s.Obj); }
                }
                else
                {
                    foreach (var s in _scopes[_scopes.Count - 1])
                        if (s.Obj != null && !hits.Contains(s.Obj)) hits.Add(s.Obj);
                }
                foreach (var h in hits)
                    Columns.Add(new Hit { Obj = h, Column = col, Line = c.StartLine + LineOffset, Guarded = GuardedFor(h) });
            }

            public override void Visit(SD.FunctionCall f)
            {
                var mt = f.CallTarget as SD.MultiPartIdentifierCallTarget;
                if (mt != null && mt.MultiPartIdentifier != null && mt.MultiPartIdentifier.Identifiers.Count > 0)
                {
                    // schema.fn(...) or db.schema.fn(...): a system function when the schema is sys or INFORMATION_SCHEMA, or
                    // the database is msdb; any other target is an XML method on a column (t.c.value(), n.nodes()).
                    var ids = mt.MultiPartIdentifier.Identifiers;
                    var sc = V(ids[ids.Count - 1]);
                    var db = ids.Count >= 2 ? V(ids[ids.Count - 2]) : null;
                    var fn = V(f.FunctionName);
                    string key = null;
                    if (sc == "sys" || sc == "information_schema") key = sc + "." + fn;
                    else if (db == "msdb") key = "msdb." + sc + "." + fn;
                    if (key != null) Objects.Add(new Hit { Obj = key, Line = f.StartLine + LineOffset, Guarded = GuardedFor(key) });
                }
                if (f.CallTarget != null) return;   // XML .value()/.nodes()/.exist() methods, and the system calls counted above
                var name = f.FunctionName.Value.ToUpperInvariant();
                if (name == "LOG" && f.Parameters.Count != 1) name = "LOG/" + f.Parameters.Count;   // the base argument is 2012+
                Builtins.Add(new Hit { Obj = name, Line = f.StartLine + LineOffset });
            }

            public override void Visit(SD.UserDataTypeReference u)
            {
                Builtins.Add(new Hit { Obj = "TYPE " + u.Name.BaseIdentifier.Value.ToUpperInvariant(), Line = u.StartLine + LineOffset });
            }
        }
        // END Sql2008Census
#nullable restore
    }

    /// <summary>ScriptHash and ScriptHashSource (R5, B-05): one hash; release vs operator-supplied from the footprint.</summary>
    public class ScriptHashSourceTests
    {
        [Fact]
        public void A_shipped_script_is_release_and_an_edited_one_is_operator_supplied()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var text = File.ReadAllText(Path.Combine(root, "scripts", "sp_Blitz.sql"));
            ScriptHashSource.For("scripts/sp_Blitz.sql", ScriptHash.Of(text)).Should().Be(ScriptHashSource.Release);
            ScriptHashSource.For("scripts\\sp_Blitz.sql", ScriptHash.Of(text)).Should().Be(ScriptHashSource.Release, "a backslash path is the same file");
            ScriptHashSource.For("scripts/sp_Blitz.sql", ScriptHash.Of(text + " ")).Should().Be(ScriptHashSource.OperatorSupplied);
            ScriptHashSource.For("scripts/not-shipped.sql", ScriptHash.Of(text)).Should().Be(ScriptHashSource.OperatorSupplied);
        }

        [Fact]
        public void The_hash_is_line_ending_blind()
        {
            ScriptHash.Of("a\r\nb\r\n").Should().Be(ScriptHash.Of("a\nb\n"));
            ScriptHash.Of("a\nb").Should().NotBe(ScriptHash.Of("a\nc"));
        }

        // ---- C13.7b, the signed-update arm (stage 2b ruling R8, critic C-12): five rows over a temp base directory ----

        private sealed class SignedDir : IDisposable
        {
            public readonly string Base = Path.Combine(Path.GetTempPath(), "fulldiag-signed-" + Guid.NewGuid().ToString("N"));
            public readonly string Text = "CREATE PROCEDURE dbo.sp_signed AS SELECT 1;\nGO\n";
            public string Sha => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Text))).ToLowerInvariant();
            public SignedDir(bool withManifest = true, string? listedSha = null)
            {
                var dir = Path.Combine(Base, "scripts");
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(Path.Combine(dir, "sp_signed.sql"), System.Text.Encoding.UTF8.GetBytes(Text));
                if (!withManifest) return;
                var manifest = "{\"schema\":\"sqltriage-script-manifest/1\",\"release\":\"r1\",\"generatedUtc\":\"2026-10-12T00:00:00Z\","
                    + "\"files\":[{\"name\":\"sp_signed.sql\",\"sha256\":\"" + (listedSha ?? Sha) + "\",\"bytes\":" + Text.Length + "}]}";
                File.WriteAllBytes(Path.Combine(dir, "scripts-manifest.json"), System.Text.Encoding.UTF8.GetBytes(manifest));
                File.WriteAllBytes(Path.Combine(dir, "scripts-manifest.json.sig"), new byte[] { 1, 2, 3 });
            }
            public void Dispose() { try { Directory.Delete(Base, true); } catch { } }
        }

        [Fact]
        public void Signed_no_manifest_falls_through()
        {
            using var d = new SignedDir(withManifest: false);
            ScriptHash.Of(d.Text).Should().Be(d.Sha, "an LF, BOM-less UTF-8 text hashes alike raw and normalised");
            ScriptHashSource.For("scripts/sp_signed.sql", d.Sha, d.Base, (_, _) => true).Should().Be(ScriptHashSource.OperatorSupplied);
        }

        [Fact]
        public void Signed_verified_listed_raw_and_text_match_is_signed_update()
        {
            using var d = new SignedDir();
            ScriptHashSource.For("scripts/sp_signed.sql", ScriptHash.Of(d.Text), d.Base, (_, _) => true).Should().Be(ScriptHashSource.SignedUpdate);
            ScriptHashSource.SignedUpdate.Should().Be("signed update");
        }

        [Fact]
        public void Signed_verifier_false_falls_through()
        {
            using var d = new SignedDir();
            ScriptHashSource.For("scripts/sp_signed.sql", d.Sha, d.Base, (_, _) => false).Should().Be(ScriptHashSource.OperatorSupplied);
            ScriptHashSource.For("scripts/sp_signed.sql", d.Sha, d.Base).Should().Be(ScriptHashSource.OperatorSupplied,
                "the real verifier: the placeholder key (or a garbage signature) fails closed");
        }

        [Fact]
        public void Signed_listed_but_raw_mismatch_falls_through()
        {
            using var d = new SignedDir(listedSha: new string('a', 64));
            ScriptHashSource.For("scripts/sp_signed.sql", new string('a', 64), d.Base, (_, _) => true).Should().Be(ScriptHashSource.OperatorSupplied);
        }

        [Fact]
        public void Signed_raw_match_but_the_text_sent_differs_falls_through()
        {
            using var d = new SignedDir();
            ScriptHashSource.For("scripts/sp_signed.sql", ScriptHash.Of(d.Text + "-- edited in memory"), d.Base, (_, _) => true)
                .Should().Be(ScriptHashSource.OperatorSupplied, "the arm binds the signed file to the text being sent");
        }

        [Fact]
        public void Signed_list_parser_refuses_what_it_does_not_understand()
        {
            SignedScriptList.Parse(null).Should().BeNull();
            SignedScriptList.Parse(System.Text.Encoding.UTF8.GetBytes("{\"schema\":\"other/1\"}")).Should().BeNull();
            SignedScriptList.Parse(System.Text.Encoding.UTF8.GetBytes("{\"schema\":\"sqltriage-script-manifest/1\",\"release\":\"r\","
                + "\"generatedUtc\":\"2026-10-12T00:00:00Z\",\"files\":[{\"name\":\"../x.sql\",\"sha256\":\"" + new string('a', 64) + "\",\"bytes\":1}]}"))
                .Should().BeNull("a name with a folder part is refused");
            SignedScriptList.Parse(System.Text.Encoding.UTF8.GetBytes("{\"schema\":\"sqltriage-script-manifest/1\",\"release\":\"r\","
                + "\"generatedUtc\":\"2026-10-12T00:00:00Z\",\"files\":[{\"name\":\"x.sql\",\"sha256\":\"" + new string('a', 64) + "\",\"bytes\":1}]}"))!
                .Should().ContainKey("x.sql");
        }
    }
}
