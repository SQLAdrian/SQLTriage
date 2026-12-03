/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane gemini-tables-build batch 3, item fullaudit-could-not-run-rows-never-show-on-the-page (critic B3-F1..F5, 2026-11-05).
    /// INVARIANT: every surface that shows a /fullaudit script result (every IL owner that reads ScriptExecutionResult.ExecutionTime)
    /// also reads the skipped-step count, and every printed sentence comes from ONE member, DiagnosticScriptRunner.CouldNotRunText.
    /// This class holds: the count (DiagnosticScriptRunner.CountStepsCouldNotRun) as unit cases; the sentence; the note component
    /// the page mounts, RENDERED with the house HtmlRenderer (pattern FullAuditConfirmRenderTests, no bUnit); the TRIPWIRE that
    /// the page mounts that note on the script card AND the Execution Summary row; the IL presence of the count at the read; and
    /// the auto-export JSON. The census over every surface is DiagnosticProcedureInstallCheckTests.Every_result_surface_shows_the_steps_that_could_not_run.
    /// The live run is StepsCouldNotRunLiveTests. NOT here: the page itself rendered with a result (it needs the page's whole
    /// service graph and a selected server; the tripwire binds the two mounts instead).
    /// </summary>
    public class StepsCouldNotRunTests
    {
        private readonly ITestOutputHelper _out;
        public StepsCouldNotRunTests(ITestOutputHelper output) => _out = output;

        private const string OtherId = "00000000-0000-0000-0000-000000000001";

        private static ScriptConfiguration Config(string id, string scriptPath) =>
            new() { Id = id, Name = "fixture", ScriptPath = scriptPath };

        private static ScriptConfiguration SpTriage() => Config(DiagnosticScriptRunner.SpTriageConfigId, DiagnosticScriptRunner.SpTriageScriptFile);

        /// <summary>Output rows as ReadOutputRowsAsync builds them: one key per column, a SQL NULL as null.</summary>
        private static List<Dictionary<string, object>> Rows(string sectionKey, params string?[] sections) =>
            sections.Select(s => new Dictionary<string, object> { ["ID"] = "1", [sectionKey] = s!, ["Summary"] = "summary" }).ToList();

        // -- the count ---------------------------------------------------------------------------------------------------------

        [Fact]
        public void Counts_the_could_not_run_rows_of_an_sp_triage_run()
        {
            var rows = Rows("Section", "Server", "Could not run", "Database", "Could not run", "Could not run", "Could not run");
            DiagnosticScriptRunner.CountStepsCouldNotRun(SpTriage(), rows).Should().Be(4);
        }

        [Theory]
        [InlineData("Section")]
        [InlineData("SECTION")]
        [InlineData("section")]
        public void The_section_column_is_found_case_insensitively(string key)
        {
            var rows = Rows(key, "Could not run", "Server", "Could not run");
            DiagnosticScriptRunner.CountStepsCouldNotRun(SpTriage(), rows).Should().Be(2);
        }

        [Theory]
        [InlineData("Could not run", 1)]
        [InlineData("could not run", 1)]
        [InlineData("COULD NOT RUN", 1)]
        [InlineData("  Could not run  ", 1)]
        [InlineData("Could not", 0)]
        [InlineData("Could not run: Top queries", 0)]
        [InlineData("", 0)]
        [InlineData(null, 0)]
        public void The_section_value_is_trimmed_and_compared_case_insensitively(string? value, int expected)
        {
            DiagnosticScriptRunner.CountStepsCouldNotRun(SpTriage(), Rows("Section", value)).Should().Be(expected);
        }

        [Theory]
        [InlineData(DiagnosticScriptRunner.SpTriageConfigId, "anything.sql", 1)]
        [InlineData("B55522C5-2C13-4FFD-9399-A0D7104CC00E", "anything.sql", 1)]
        [InlineData(OtherId, "SQLDBA.ORG.sp_triage.sql", 1)]
        [InlineData(OtherId, "scripts/SQLDBA.ORG.sp_triage.sql", 1)]
        [InlineData(OtherId, "sp_Blitz.sql", null)]
        [InlineData(OtherId, "SQLDBA.ORG.sp_triage.sql.bak", null)]
        public void Sp_triage_is_found_by_its_Id_or_its_script_path_and_nothing_else_is_counted(string id, string path, int? expected)
        {
            DiagnosticScriptRunner.CountStepsCouldNotRun(Config(id, path), Rows("Section", "Could not run")).Should().Be(expected);
        }

        [Fact]
        public void No_section_column_counts_nothing_and_prints_nothing()
        {
            var count = DiagnosticScriptRunner.CountStepsCouldNotRun(SpTriage(), Rows("Area", "Could not run", "Could not run"));
            count.Should().BeNull("an output query without a Section column cannot say what could not run (shape row 15)");
            DiagnosticScriptRunner.CouldNotRunText(count).Should().BeNull();
        }

        [Fact]
        public void No_rows_counts_zero_and_no_output_counts_nothing()
        {
            var zero = DiagnosticScriptRunner.CountStepsCouldNotRun(SpTriage(), new List<Dictionary<string, object>>());
            zero.Should().Be(0, "an output that returned no rows had no step it could not run (shape row 14)");
            DiagnosticScriptRunner.CouldNotRunText(zero).Should().BeNull();
            DiagnosticScriptRunner.CountStepsCouldNotRun(SpTriage(), null).Should().BeNull("no output query ran");
        }

        // -- the one sentence --------------------------------------------------------------------------------------------------

        [Theory]
        [InlineData(null, null)]
        [InlineData(0, null)]
        [InlineData(1, "1 step(s) could not run")]
        [InlineData(4, "4 step(s) could not run")]
        public void The_sentence_is_the_ruled_wording_or_nothing(int? count, string? expected)
        {
            DiagnosticScriptRunner.CouldNotRunText(count).Should().Be(expected);
        }

        // -- the shipped entry -------------------------------------------------------------------------------------------------

        [Fact]
        public void The_shipped_sp_triage_entry_is_the_one_counted_and_its_output_has_a_Section_column()
        {
            var configs = JsonSerializer.Deserialize<List<ScriptConfiguration>>(ShippedConfig.ReadAllText("script-configurations.json"),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            var counted = configs.Where(DiagnosticScriptRunner.IsSpTriage).ToList();
            counted.Should().ContainSingle("only sp_triage writes Could not run rows");
            counted[0].Id.Should().Be(DiagnosticScriptRunner.SpTriageConfigId);
            counted[0].ScriptPath.Should().EndWith(DiagnosticScriptRunner.SpTriageScriptFile);
            Regex.IsMatch(counted[0].SqlQueryForOutput, @"\bSection\b").Should().BeTrue("the shipped output query returns the column the count reads");
        }

        // -- the note the page mounts, rendered --------------------------------------------------------------------------------

        /// <summary>Renders StepsCouldNotRunNote with the house HtmlRenderer. Also used by StepsCouldNotRunLiveTests.</summary>
        internal static async Task<string> RenderNote(int? count)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            await using var provider = services.BuildServiceProvider();
            var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
            await using var renderer = new HtmlRenderer(provider, loggerFactory);
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var parameters = new Dictionary<string, object?> { [nameof(StepsCouldNotRunNote.Count)] = count };
                var output = await renderer.RenderComponentAsync<StepsCouldNotRunNote>(ParameterView.FromDictionary(parameters));
                return output.ToHtmlString();
            });
        }

        [Theory]
        [InlineData(4, "4 step(s) could not run")]
        [InlineData(1, "1 step(s) could not run")]
        [InlineData(0, null)]
        [InlineData(null, null)]
        public async Task The_note_renders_the_one_sentence_or_nothing(int? count, string? expected)
        {
            var html = await RenderNote(count);
            _out.WriteLine("count=" + (count?.ToString() ?? "null") + " html=[" + html + "]");
            if (expected is null)
            {
                html.Trim().Should().BeEmpty("a count of null or 0 renders nothing (shape row 14)");
            }
            else
            {
                Regex.Matches(html, "class=\"steps-could-not-run\"").Count.Should().Be(1);
                html.Should().Contain(expected);
                html.Should().NotContain("see CSV", "the ruled wording has no '(see CSV)'");
            }
        }

        /// <summary>
        /// TRIPWIRE, a character scan of two .razor files: NOT a guarantee (a reformatted mount, or one moved into another block,
        /// can defeat it). The IL census cannot tell the script card from the Execution Summary row, because both render in the
        /// page's one BuildRenderTree; this scan holds them apart. It asserts: exactly two mounts of StepsCouldNotRunNote bound to
        /// result.StepsCouldNotRun, the first between the script card's div and the Execution Summary heading, the second inside
        /// the Execution Summary table; the inverted "Exported to CSV" cell is gone (B3-F2: it showed only when the output query
        /// returned zero rows, when nothing was exported); and the note prints only through CouldNotRunText.
        /// </summary>
        [Fact]
        public void The_page_mounts_the_note_on_the_card_and_the_summary_row()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var page = File.ReadAllText(Path.Combine(root, "Pages", "FullAudit.razor"));
            var mounts = Regex.Matches(page, @"<SQLTriage\.Components\.Shared\.StepsCouldNotRunNote\s+Count=""@result\.StepsCouldNotRun""\s*/>")
                .Select(m => m.Index).ToList();
            mounts.Should().HaveCount(2, "one mount on the script card, one on the Execution Summary row");
            var card = page.IndexOf("<div class=\"script-result ", StringComparison.Ordinal);
            var summary = page.IndexOf("<h2>Execution Summary</h2>", StringComparison.Ordinal);
            card.Should().BePositive("the script card's result div is where the first mount is looked for");
            summary.Should().BeGreaterThan(card, "the Execution Summary heading follows the script cards");
            var tableEnd = page.IndexOf("</table>", summary, StringComparison.Ordinal);
            tableEnd.Should().BeGreaterThan(summary);
            mounts[0].Should().BeInRange(card, summary, "the first mount sits in the script card");
            mounts[1].Should().BeInRange(summary, tableEnd, "the second mount sits in the Execution Summary table");
            page.Should().NotContain("Exported to CSV", "B3-F2: the cell showed only when nothing was exported");

            var note = File.ReadAllText(Path.Combine(root, "Components", "Shared", "StepsCouldNotRunNote.razor"));
            Regex.Matches(note, @"DiagnosticScriptRunner\.CouldNotRunText\(Count\)").Count.Should().Be(1);
            note.Should().NotContain("step(s)", "the sentence lives only in DiagnosticScriptRunner.CouldNotRunText");
            page.Should().NotContain("step(s)", "the sentence lives only in DiagnosticScriptRunner.CouldNotRunText");
        }

        // -- the runner counts at the read, and the JSON carries it --------------------------------------------------------------

        /// <summary>STRUCTURE (IL): ExecuteScriptAsync's state machine counts the rows it read and stores the count. Deleting that
        /// line leaves every unit case above green, and only the live test would see it.</summary>
        [Fact]
        public void The_runner_counts_the_rows_it_reads()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "none: pins call PRESENCES in ExecuteScriptAsync's state machine");
            var m = typeof(DiagnosticScriptRunner).GetMethod(nameof(DiagnosticScriptRunner.ExecuteScriptAsync))!;
            var callees = ProductIl.WithStateMachine(m).SelectMany(ProductIl.Callees).ToList();
            callees.Should().Contain(c => ProductIl.Is(c, typeof(DiagnosticScriptRunner), nameof(DiagnosticScriptRunner.CountStepsCouldNotRun)));
            callees.Should().Contain(c => ProductIl.Is(c, typeof(ScriptExecutionResult), "set_" + nameof(ScriptExecutionResult.StepsCouldNotRun)));
        }

        /// <summary>The auto-export JSON is JsonSerializer.Serialize(results, WriteIndented) in FullAudit.AutoExportAuditResults, so
        /// it carries the property by serialisation; this pins that the property serialises under its own name.</summary>
        [Fact]
        public void The_auto_export_json_carries_the_count()
        {
            var json = JsonSerializer.Serialize(
                new List<ScriptExecutionResult> { new() { ScriptName = "SQLDBA.ORG.sp_triage", StepsCouldNotRun = 4 } },
                new JsonSerializerOptions { WriteIndented = true });
            json.Should().Contain("\"StepsCouldNotRun\": 4");
        }
    }
}
