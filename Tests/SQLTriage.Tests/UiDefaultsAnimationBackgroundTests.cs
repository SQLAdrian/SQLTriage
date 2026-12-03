/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane ui-defaults-animation-background (2026-10-11). Adrian: "the default setting should have ui animation
    /// disabled, if i toggle the switch nothing happens, and default background should be flat."
    ///
    /// INVARIANT: every animated surface reads the ONE "Enable UI Animations" setting through ONE place per side.
    /// Server side that is IUserSettingsService.GetEnableAnimations (charts: ChartThemeService). Client side it is
    /// window.uiMotion in wwwroot/scripts/bgConfig.js (CSS via body.no-animations, the wave/particle canvases via
    /// uiMotion.enabled()). The default is OFF on both sides.
    ///
    /// WHY THE SWITCH DID NOTHING (d7d9ee69): ChartThemeService was handed the settings and discarded them
    /// (`_ = userSettings`), and BaseChart hard-coded Animations.Enabled = true, so every chart animated whatever the
    /// switch said. The canvases read only prefers-reduced-motion. The body class reached CSS animations alone.
    ///
    /// The source checks below scan CHARACTERS: they are TRIPWIRES, not structural guarantees (CLAUDE.md rule 2).
    /// The guarantee is the shared owner each site calls.
    /// </summary>
    public class UiDefaultsAnimationBackgroundTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "sqlt-uidefaults-" + Guid.NewGuid().ToString("N"));

        public UiDefaultsAnimationBackgroundTests() => Directory.CreateDirectory(_dir);
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private static string Read(params string[] parts)
            => File.ReadAllText(Path.Combine(new[] { RawPassedScan.RepoRoot().FullName }.Concat(parts).ToArray()));

        private UserSettingsService Settings(string? json = null)
        {
            var path = Path.Combine(_dir, "user-settings-" + Guid.NewGuid().ToString("N") + ".json");
            if (json != null) File.WriteAllText(path, json);
            return new UserSettingsService(path);
        }

        // ── Defaults ─────────────────────────────────────────────────────────────

        [Fact]
        public void A_fresh_install_has_ui_animations_off()
            => Assert.False(Settings().GetEnableAnimations());

        [Fact]
        public void An_existing_file_without_the_key_reads_off_and_an_explicit_choice_is_kept()
        {
            // "Unset" = the key is absent from user-settings.json; it deserialises to the property default (false).
            // A saved true is the user's choice (the default was never true in git history) and is never flipped.
            Assert.False(Settings("{ \"ZoomLevel\": 125 }").GetEnableAnimations());
            Assert.True(Settings("{ \"EnableAnimations\": true }").GetEnableAnimations());
        }

        [Fact]
        public void Both_hosts_start_the_page_with_animations_off_before_the_circuit_applies_the_setting()
        {
            Assert.Matches(new Regex("<body class=\"no-animations\">"), Read("wwwroot", "index.html"));
            Assert.Matches(new Regex("<body class=\"no-animations\">"), Read("Components", "ServerApp.razor"));
        }

        [Fact]
        public void The_desktop_start_screen_stays_readable_with_animations_off()
        {
            // Gate H1: .term-line starts at opacity 0 and only the termReveal animation shows it. The page now
            // starts with no-animations, so the kill switch cancelled the reveal and the start screen was blank.
            Assert.Matches(new Regex(@"body\.no-animations\s+\.term-line\s*\{\s*opacity:\s*1"), Read("wwwroot", "index.html"));
        }

        [Fact]
        public void The_backdrop_defaults_to_flat()
        {
            // bgConfig.js, waveBg.js and particleBg.js each read localStorage 'clippy.bg' and fall back to 'none'.
            foreach (var f in new[] { "bgConfig.js", "waveBg.js", "particleBg.js" })
                Assert.Matches(new Regex(@"getItem\(['""]clippy\.bg['""]\)\s*\|\|\s*['""]none['""]"), Read("wwwroot", "scripts", f));
        }

        [Fact]
        public void The_flat_layout_background_is_one_solid_colour()
        {
            // Every rule whose selector is exactly .app-layout: none may paint a gradient.
            var css = Read("wwwroot", "css", "app.css");
            var blocks = Regex.Matches(css, @"(?m)^\s*\.app-layout\s*\{([^}]*)\}");
            Assert.NotEmpty(blocks);
            foreach (Match b in blocks)
                Assert.DoesNotContain("gradient", Regex.Replace(b.Groups[1].Value, @"/\*.*?\*/", "", RegexOptions.Singleline));
        }

        // ── The switch takes effect ──────────────────────────────────────────────

        [Fact]
        public void ChartAnimationsFollowTheSwitch()
        {
            // RED on d7d9ee69: Animations.Enabled was hard-coded true.
            var settings = Settings();
            var charts = new ChartThemeService(settings);

            settings.SetEnableAnimations(false);
            Assert.False(charts.GetLineOptions<object>("t", "y").Chart.Animations.Enabled);
            Assert.False(charts.GetDonutOptions<object>("t").Chart.Animations.Enabled);
            Assert.False(charts.GetBarOptions<object>("t", "x").Chart.Animations.Enabled);

            settings.SetEnableAnimations(true);   // read per call, never cached
            Assert.True(charts.GetLineOptions<object>("t", "y").Chart.Animations.Enabled);
        }

        [Fact]
        public void Every_csharp_caller_applies_the_switch_through_uiMotion_set()
        {
            // Tripwire: no app source outside Tests toggles the body class itself; the three callers go through
            // window.uiMotion.set (MainLayout on first render, StatusBar wand, Settings > Appearance).
            var root = RawPassedScan.RepoRoot().FullName;
            var offenders = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
                .Where(p => p.EndsWith(".razor") || p.EndsWith(".cs"))
                .Where(p => !p.Contains(Path.DirectorySeparatorChar + "Tests" + Path.DirectorySeparatorChar)
                         && !p.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                         && !p.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
                .Where(p => File.ReadAllText(p).Contains("classList.toggle('no-animations'"))
                .ToList();
            Assert.Empty(offenders);
            foreach (var f in new[] { Path.Combine("Components", "Layout", "MainLayout.razor"),
                                      Path.Combine("Components", "Layout", "StatusBar.razor"),
                                      Path.Combine("Pages", "Settings.razor.cs") })
                Assert.Contains("\"uiMotion.set\"", File.ReadAllText(Path.Combine(root, f)));
        }

        [Fact]
        public void The_backdrop_canvases_ask_uiMotion_before_they_move()
        {
            // Tripwire: outside its declaration, its one assignment and still() itself, no canvas code reads
            // reduceMotion directly; every motion decision goes through still(), which asks window.uiMotion.
            foreach (var f in new[] { "waveBg.js", "particleBg.js" })
            {
                var js = Read("wwwroot", "scripts", f);
                Assert.Contains("window.uiMotion && !window.uiMotion.enabled()", js);
                var direct = js.Split('\n').Where(l => l.Contains("reduceMotion")
                    && !l.Contains("var ") && !l.Contains("reduceMotion = !!") && !l.Contains("function still()")).ToList();
                Assert.Empty(direct);
            }
        }
    }
}
