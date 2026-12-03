/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The Full Diagnostics confirm component alone (lane service-first-u8-stage2b, ruling R4, critic C-08), rendered with
    /// the house HtmlRenderer (pattern Gated/PainNowPanelRenderTests.cs), no bUnit: (a) the render, (b) the tick truth
    /// table, (c) the handlers on an instance, (d) the IL binding of "Install and run". It also writes the FULL rendered
    /// dialog for the five shipped enabled scripts (one server, and Run All with two) for the product owner's wording
    /// review: to $FULLDIAG_DIALOG_TEXT_OUT when set (builder/dialog-text.txt), and always to the test output.
    /// </summary>
    public class FullAuditConfirmRenderTests
    {
        private readonly ITestOutputHelper _out;
        public FullAuditConfirmRenderTests(ITestOutputHelper output) => _out = output;

        internal static async Task<string> RenderHtml(IReadOnlyList<ScriptDisclosure> disclosure, string serverName,
            IReadOnlyList<string>? serverNames = null, string? note = null, bool? keep = null, bool? reinstall = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            await using var provider = services.BuildServiceProvider();
            var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
            await using var renderer = new HtmlRenderer(provider, loggerFactory);
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var parameters = new Dictionary<string, object?>
                {
                    [nameof(FullDiagnosticsConfirm.Disclosure)] = disclosure,
                    [nameof(FullDiagnosticsConfirm.ServerName)] = serverName,
                    [nameof(FullDiagnosticsConfirm.ServerNames)] = serverNames,
                    [nameof(FullDiagnosticsConfirm.RunModeNote)] = note,
                };
                if (keep is bool k) parameters[nameof(FullDiagnosticsConfirm.KeepProcedures)] = k;
                if (reinstall is bool r) parameters[nameof(FullDiagnosticsConfirm.ReinstallProcedures)] = r;
                var output = await renderer.RenderComponentAsync<FullDiagnosticsConfirm>(ParameterView.FromDictionary(parameters));
                return output.ToHtmlString();
            });
        }

        /// <summary>HTML to the text an operator reads: one line per block element, entities decoded.</summary>
        internal static string ToText(string html)
        {
            var t = Regex.Replace(html, @"</(div|h3|li|label|button|p|ul)>", "\n", RegexOptions.IgnoreCase);
            t = Regex.Replace(t, @"<[^>]+>", "");
            t = WebUtility.HtmlDecode(t);
            return string.Join("\n", t.Split('\n').Select(l => Regex.Replace(l, @"\s+", " ").Trim()).Where(l => l.Length > 0));
        }

        private static ScriptDisclosure Fixture() =>
            RawDiagnosticsDisclosure.Analyse("f.sql", "CREATE PROCEDURE dbo.p AS SELECT 1;", null) with { EditedSinceMeasured = false, RuntimeObjectsMeasured = true };

        /// <summary>The clean-up checkbox element of a rendered dialog.</summary>
        internal static string Box(string html) => Regex.Match(html, @"<input[^>]*type=""checkbox""[^>]*>").Value;

        /// <summary>(a) title, the DescribeForConfirm text, the clean-up box present and NOT checked, the two buttons. Keep is
        /// left at the parameter default (true) here; KeepProcedures_sets_the_box_on_open covers both values.</summary>
        [Fact]
        public async Task Renders_the_title_text_an_unticked_box_and_two_buttons()
        {
            var d = new[] { Fixture() };
            var html = await RenderHtml(d, "SQL01");
            var text = ToText(html);
            _out.WriteLine(text);
            text.Should().StartWith("What Full Diagnostics will change on SQL01");
            foreach (var line in RawDiagnosticsDisclosure.DescribeForConfirm(d, "SQL01").Split('\n'))
                text.Should().Contain(line, "every DescribeForConfirm line is rendered");
            var box = Box(html);
            box.Should().NotBeEmpty("the clean-up checkbox is present");
            box.Should().NotContain("checked", "the clean-up box is UNTICKED when the dialog opens under the default Keep=true (INV-8m)");
            text.Should().Contain(RawDiagnosticsDisclosure.CleanupCheckboxLabel);
            Regex.Matches(html, @"<button[^>]*>\s*Cancel\s*</button>").Count.Should().Be(1);
            Regex.Matches(html, @"<button[^>]*>\s*Install and run\s*</button>").Count.Should().Be(1);
        }

        /// <summary>The reinstall box: off by default with no note; on, the box is ticked and the dialog says the procedures are
        /// dropped and re-created. The clean-up box stays the first checkbox and keeps its own state.</summary>
        [Theory]
        [InlineData(null, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public async Task ReinstallProcedures_sets_its_box_and_the_dialog_says_what_it_does(bool? reinstall, bool on)
        {
            var html = await RenderHtml(new[] { Fixture() }, "SQL01", reinstall: reinstall);
            var boxes = Regex.Matches(html, @"<input[^>]*type=""checkbox""[^>]*>");
            boxes.Count.Should().Be(2);
            boxes[0].Value.Should().NotContain("checked", "the clean-up box does not follow the reinstall setting");
            var text = ToText(html);
            text.Should().Contain(RawDiagnosticsDisclosure.ReinstallCheckboxLabel);
            if (on)
            {
                boxes[1].Value.Should().Contain("checked");
                text.Should().Contain(RawDiagnosticsDisclosure.ReinstallLine);
                RawDiagnosticsDisclosure.ReinstallLine.Should().Contain("drop and re-create");
            }
            else
            {
                boxes[1].Value.Should().NotContain("checked");
                text.Should().NotContain(RawDiagnosticsDisclosure.ReinstallLine);
            }
        }

        /// <summary>(a2) INV-FP2: the Keep setting sets the box on open. Keep=true: unticked; Keep=false: ticked.</summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task KeepProcedures_sets_the_box_on_open(bool keep, bool ticked)
        {
            var box = Box(await RenderHtml(new[] { Fixture() }, "SQL01", keep: keep));
            box.Should().NotBeEmpty("the clean-up checkbox is present");
            if (ticked) box.Should().Contain("checked", "Keep=false starts the clean-up box TICKED (INV-FP2)");
            else box.Should().NotContain("checked", "Keep=true starts the clean-up box UNTICKED (INV-FP2)");
        }

        /// <summary>(b) The tick rule as a truth table, for both Keep values | return current, or ignore keep: red.</summary>
        [Theory]
        [InlineData(true, true, false, true, false)]     // Keep on. opening: unticked
        [InlineData(false, true, false, true, false)]
        [InlineData(true, false, true, true, false)]     // disclosure changed: unticked
        [InlineData(false, false, true, true, false)]
        [InlineData(true, false, false, true, true)]     // same disclosure, not opening: the operator's tick
        [InlineData(false, false, false, true, false)]
        [InlineData(true, true, true, true, false)]
        [InlineData(true, true, false, false, true)]     // Keep off. opening: ticked
        [InlineData(false, true, false, false, true)]
        [InlineData(true, false, true, false, true)]     // disclosure changed: ticked
        [InlineData(false, false, true, false, true)]
        [InlineData(true, false, false, false, true)]    // same disclosure, not opening: the operator's tick
        [InlineData(false, false, false, false, false)]
        [InlineData(false, true, true, false, true)]
        public void NextTick_truth_table(bool current, bool opening, bool changed, bool keep, bool expected)
        {
            var a = new object();
            var b = changed ? new object() : a;
            FullDiagnosticsConfirm.NextTick(current, a, b, opening, keep).Should().Be(expected);
        }

        private static MethodInfo Private(string name) =>
            typeof(FullDiagnosticsConfirm).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

        /// <summary>(c) InstallAndRun raises OnInstallAndRun with the tick; Cancel raises only OnCancel.</summary>
        [Fact]
        public async Task Only_Install_and_run_raises_OnInstallAndRun_with_the_tick()
        {
            var seen = new List<bool>();
            var cancels = 0;
            var c = new FullDiagnosticsConfirm
            {
                OnInstallAndRun = new EventCallback<bool>(null, (Action<bool>)(b => seen.Add(b))),
                OnCancel = new EventCallback(null, (Action)(() => cancels++)),
            };
            await (Task)Private("Cancel").Invoke(c, null)!;
            seen.Should().BeEmpty();
            cancels.Should().Be(1);

            await (Task)Private("InstallAndRun").Invoke(c, null)!;
            typeof(FullDiagnosticsConfirm).GetField("_tick", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(c, true);
            await (Task)Private("InstallAndRun").Invoke(c, null)!;
            seen.Should().Equal(false, true);
            cancels.Should().Be(1);
        }

        /// <summary>(d) IL: the only body that raises OnInstallAndRun (get_OnInstallAndRun + EventCallback&lt;bool&gt;.InvokeAsync)
        /// is InstallAndRun, and BuildRenderTree takes a pointer to it exactly once, for the "Install and run" button.</summary>
        [Fact]
        public void Install_and_run_is_the_only_raiser_and_is_bound_only_to_its_button()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "the raiser set and the BuildRenderTree binding of FullDiagnosticsConfirm (2026-10-12, Release)");
            var t = typeof(FullDiagnosticsConfirm);
            var getter = t.GetProperty(nameof(FullDiagnosticsConfirm.OnInstallAndRun))!.GetMethod!;
            var raisers = ProductIl.Types(ProductIl.Product).Where(x => ProductIl.OuterType(x) == t)
                .SelectMany(ProductIl.Methods)
                .Where(m => ProductIl.Callees(m).Contains(getter)
                    && ProductIl.Callees(m).Any(c => c.Name == "InvokeAsync" && c.DeclaringType == typeof(EventCallback<bool>)))
                .Select(m => ProductIl.OwnerOf(m).Name).Distinct().ToList();
            raisers.Should().BeEquivalentTo(new[] { "InstallAndRun" });

            var brt = t.GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var il = brt.GetMethodBody()!.GetILAsByteArray()!;
            var ins = SessionSafetyAnalyzer.Decode(il);
            var target = Private("InstallAndRun");
            var at = ins.Select((x, i) => (x, i)).Where(p => (p.x.Op == OpCodes.Ldftn || p.x.Op == OpCodes.Ldvirtftn)
                && SessionSafetyAnalyzer.Resolve(brt.Module, p.x.Token, brt) == target).Select(p => p.i).ToList();
            at.Should().ContainSingle("Install and run is bound once");
            var nextText = ins.Skip(at[0]).Where(x => x.Op == OpCodes.Ldstr).Select(x => brt.Module.ResolveString(x.Token))
                .FirstOrDefault(s => !s.StartsWith("on", StringComparison.Ordinal));
            nextText.Should().Be("Install and run", "the handler is the onclick of the Install and run button");
        }

        /// <summary>The FULL rendered dialog for the five shipped enabled scripts, one server and Run All with two servers,
        /// for Adrian's wording review (CLAUDE.md rule 9), once per Keep setting value (INV-FP2: only the box state differs).
        /// Written by this test, never typed.</summary>
        [Fact]
        public async Task Writes_the_rendered_dialog_for_the_shipped_scripts()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var enabled = ShippedScripts.Entries(root).Where(e => e.Enabled)
                .Select(e => new ScriptConfiguration { Name = e.Name, ScriptPath = e.ScriptPath, ExecutionParameters = e.ExecutionParameters, Enabled = true })
                .ToList();
            enabled.Should().HaveCount(5);
            var d = RawDiagnosticsDisclosure.ForSelected(enabled, root);
            var doc = "FULL DIAGNOSTICS CONFIRM DIALOG - rendered by FullAuditConfirmRenderTests.Writes_the_rendered_dialog_for_the_shipped_scripts\n"
                + "(HtmlRenderer over Components/Shared/FullDiagnosticsConfirm.razor; scripts: the five enabled entries of Config/script-configurations.json)\n";
            foreach (var keep in new[] { true, false })
            {
                var oneHtml = await RenderHtml(d, "SQL01", keep: keep);
                var one = ToText(oneHtml);
                var all = ToText(await RenderHtml(d, "2 servers", new[] { "SQL01", "SQL02\\INST1" }, FullDiagnosticsConfirm.RunAllNote(false, 2), keep));
                var allParallel = ToText(await RenderHtml(d, "2 servers", new[] { "SQL01", "SQL02\\INST1" }, FullDiagnosticsConfirm.RunAllNote(true, 2), keep));
                var ticked = Box(oneHtml).Contains("checked");
                doc += $"\n##### Setting \"Keep the Full Diagnostics procedures on the server after a run\" = {(keep ? "ON (default)" : "OFF")}: "
                    + $"the clean-up box opens {(ticked ? "TICKED" : "UNTICKED")} (read from the rendered checkbox) #####\n\n"
                    + "=== 1. Run Selected / a row's Run, one server (all five scripts selected) ===\n" + one + "\n\n"
                    + "=== 2. Run All, two servers, Sequential ===\n" + all + "\n\n"
                    + "=== 3. Run All, two servers, Parallel (only the note differs) ===\n" + allParallel + "\n";
                one.Should().StartWith("What Full Diagnostics will change on SQL01");
                all.Should().StartWith("What Full Diagnostics will change on 2 servers");
                all.Should().Contain("SQL02\\INST1");
                ticked.Should().Be(!keep, "the box opens at !Keep (INV-FP2)");
            }
            _out.WriteLine(doc);
            var path = Environment.GetEnvironmentVariable("FULLDIAG_DIALOG_TEXT_OUT");
            if (!string.IsNullOrWhiteSpace(path))
                File.WriteAllText(path, doc.Replace("\n", Environment.NewLine));
        }
        /// <summary>
        /// (e) Accessibility, dialog role, modal state, focusability and labelledby (lane sqltriage-fulldiag-confirm-below-fold, Acceptance 1 &amp; 5).
        /// Asserts the rendered component has role="dialog", aria-modal="true", tabindex="-1", and an aria-labelledby
        /// matching the id on the title element. Saves one rendered HTML sample to evidence/dialog.html.
        /// </summary>
        [Fact]
        public async Task Renders_dialog_with_accessibility_and_focus_attributes()
        {
            var d = new[] { Fixture() };
            var html = await RenderHtml(d, "SQL01");

            html.Should().Contain("role=\"dialog\"");
            html.Should().Contain("aria-modal=\"true\"");
            html.Should().Contain("tabindex=\"-1\"");

            // aria-labelledby equals the id on the title element
            var labelledByMatch = Regex.Match(html, "aria-labelledby=\"([^\"]+)\"");
            labelledByMatch.Success.Should().BeTrue("dialog must have an aria-labelledby attribute");
            var titleId = labelledByMatch.Groups[1].Value;
            titleId.Should().NotBeNullOrWhiteSpace();

            var idPattern = "(?s)<h3[^>]*id=\"" + Regex.Escape(titleId) + "\"[^>]*>(.*?)</h3>";
            var titleMatch = Regex.Match(html, idPattern);
            titleMatch.Success.Should().BeTrue($"title h3 element must have id matching aria-labelledby ('{titleId}')");
            titleMatch.Groups[1].Value.Should().Contain("What Full Diagnostics will change on SQL01");

            var evidenceDir = Environment.GetEnvironmentVariable("FULLDIAG_EVIDENCE_DIR");
            if (!string.IsNullOrWhiteSpace(evidenceDir))
            {
                Directory.CreateDirectory(evidenceDir);
                File.WriteAllText(Path.Combine(evidenceDir, "dialog.html"), "<!-- markup only (no CSS applied) -->" + Environment.NewLine + html);
            }
        }

        // INVARIANT (guarded by SQLTriage.Tests.FullAuditConfirmRenderTests):
        // - INV-1 link 1: FullAudit.AskThenRun calls UserSettingsService.GetKeepDiagnosticProcedures and stores the result into _pendingKeep.
        // - INV-1 link 2: FullAudit's render code passes the "KeepProcedures" parameter from _pendingKeep to FullDiagnosticsConfirm.
        // - INV-1 link 3a + 3b: Settings.OnKeepDiagnosticProceduresChanged calls UserSettingsService.SetKeepDiagnosticProcedures, and
        //   Settings's render code takes a delegate (ldftn/ldvirtftn) to OnKeepDiagnosticProceduresChanged so the toggle at Pages/Settings.razor:568 stays bound.
        // - INV-2: Every entry point reaches the confirm step through AskThenRun (already guarded by FullAuditEntryPointCensusTests.Confirmed_methods_are_only_handed_to_AskThenRun).

        /// <summary>
        /// (f1) INV-1 link 1 (lane fulldiag-keep-setting-wiring-census): FullAudit.AskThenRun calls
        /// UserSettingsService.GetKeepDiagnosticProcedures and stores the result into _pendingKeep.
        /// </summary>
        [Fact]
        public void AskThenRun_reads_GetKeepDiagnosticProcedures()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "FullAudit.AskThenRun IL call to UserSettingsService.GetKeepDiagnosticProcedures (2026-10-20, Release)");

            var fullAudit = ProductIl.Product.GetType("SQLTriage.Pages.FullAudit", throwOnError: true)!;
            var askThenRun = fullAudit.GetMethod("AskThenRun", ProductIl.All);
            askThenRun.Should().NotBeNull("FullAudit.AskThenRun is the single opener for the confirm step");

            var getKeep = typeof(SQLTriage.Data.UserSettingsService).GetMethod(
                nameof(SQLTriage.Data.UserSettingsService.GetKeepDiagnosticProcedures), ProductIl.All);
            getKeep.Should().NotBeNull();

            var pendingKeepField = fullAudit.GetField("_pendingKeep", ProductIl.All);
            pendingKeepField.Should().NotBeNull();

            ProductIl.Callees(askThenRun!).Should().Contain(getKeep!,
                "FullAudit.AskThenRun must call UserSettingsService.GetKeepDiagnosticProcedures (INV-1 link 1)");
            ProductIl.Fields(askThenRun!).Should().Contain(f => f.Op == OpCodes.Stfld && f.Field == pendingKeepField,
                "FullAudit.AskThenRun must store the setting into _pendingKeep");
        }

        /// <summary>
        /// (f2) INV-1 link 2 (lane fulldiag-keep-setting-wiring-census): FullAudit's render code passes the
        /// "KeepProcedures" parameter from _pendingKeep to FullDiagnosticsConfirm.
        /// </summary>
        [Fact]
        public void FullAudit_render_passes_KeepProcedures_to_FullDiagnosticsConfirm()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "FullAudit render tree passing KeepProcedures to FullDiagnosticsConfirm (2026-10-20, Release)");

            var fullAudit = ProductIl.Product.GetType("SQLTriage.Pages.FullAudit", throwOnError: true)!;
            var pendingKeepField = fullAudit.GetField("_pendingKeep", ProductIl.All);
            pendingKeepField.Should().NotBeNull();

            var methods = ProductIl.Types(ProductIl.Product)
                .Where(x => ProductIl.OuterType(x) == fullAudit)
                .SelectMany(ProductIl.Methods)
                .ToList();
            methods.Should().NotBeEmpty("liveness: FullAudit methods decoded");

            var opensConfirm = methods.Any(m => ProductIl.Callees(m).Any(c =>
                c.Name == "OpenComponent" && c is MethodInfo { IsGenericMethod: true } mi
                && mi.GetGenericArguments().SequenceEqual(new[] { typeof(FullDiagnosticsConfirm) })));
            opensConfirm.Should().BeTrue("liveness: FullAudit renders FullDiagnosticsConfirm");

            var stringsLoaded = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in methods)
            {
                byte[]? il = null;
                try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
                if (il is not { Length: > 0 }) continue;
                foreach (var ins in SessionSafetyAnalyzer.Decode(il))
                {
                    if (ins.Op != OpCodes.Ldstr) continue;
                    try { stringsLoaded.Add(m.Module.ResolveString(ins.Token)); } catch { }
                }
            }

            stringsLoaded.Should().Contain(nameof(FullDiagnosticsConfirm.KeepProcedures),
                "FullAudit's render code must pass the KeepProcedures parameter to FullDiagnosticsConfirm (INV-1 link 2)");

            var readsPendingKeep = methods.Any(m =>
                ProductIl.Fields(m).Any(f => f.Op == OpCodes.Ldfld && f.Field == pendingKeepField));
            readsPendingKeep.Should().BeTrue(
                "FullAudit's render code must read _pendingKeep when passing KeepProcedures to FullDiagnosticsConfirm");
        }

        /// <summary>
        /// (f3) INV-1 link 3a + 3b (lane fulldiag-keep-setting-wiring-census): Settings.OnKeepDiagnosticProceduresChanged
        /// calls UserSettingsService.SetKeepDiagnosticProcedures, and Settings's render code takes a delegate (ldftn) to
        /// OnKeepDiagnosticProceduresChanged so the toggle at Pages/Settings.razor:568 is bound to it (critic C14).
        /// </summary>
        [Fact]
        public void Settings_OnKeepDiagnosticProceduresChanged_calls_SetKeepDiagnosticProcedures_and_is_bound()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "Settings.OnKeepDiagnosticProceduresChanged IL call to UserSettingsService.SetKeepDiagnosticProcedures and ldftn binding (2026-10-20, Release)");

            var settingsType = ProductIl.Product.GetType("SQLTriage.Pages.Settings", throwOnError: true)!;
            var handler = settingsType.GetMethod("OnKeepDiagnosticProceduresChanged", ProductIl.All);
            handler.Should().NotBeNull("Settings.OnKeepDiagnosticProceduresChanged handles the Keep toggle");

            var setKeep = typeof(SQLTriage.Data.UserSettingsService).GetMethod(
                nameof(SQLTriage.Data.UserSettingsService.SetKeepDiagnosticProcedures), ProductIl.All);
            setKeep.Should().NotBeNull();

            ProductIl.Callees(handler!).Should().Contain(setKeep!,
                "Settings.OnKeepDiagnosticProceduresChanged must call UserSettingsService.SetKeepDiagnosticProcedures (INV-1 link 3a)");

            var settingsMethods = ProductIl.Types(ProductIl.Product)
                .Where(x => ProductIl.OuterType(x) == settingsType)
                .SelectMany(ProductIl.Methods)
                .ToList();
            settingsMethods.Should().NotBeEmpty("liveness: Settings methods decoded");

            var boundViaLdftn = false;
            foreach (var m in settingsMethods)
            {
                byte[]? il = null;
                try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { }
                if (il is not { Length: > 0 }) continue;
                foreach (var ins in SessionSafetyAnalyzer.Decode(il))
                {
                    if (ins.Op != OpCodes.Ldftn && ins.Op != OpCodes.Ldvirtftn) continue;
                    var resolved = SessionSafetyAnalyzer.Resolve(m.Module, ins.Token, m);
                    if (resolved == handler)
                    {
                        boundViaLdftn = true;
                        break;
                    }
                }
                if (boundViaLdftn) break;
            }

            boundViaLdftn.Should().BeTrue(
                "Settings's render code must take a delegate (ldftn) to OnKeepDiagnosticProceduresChanged so the toggle at Pages/Settings.razor:568 stays bound (INV-1 link 3b, critic C14)");
        }

    }
}
