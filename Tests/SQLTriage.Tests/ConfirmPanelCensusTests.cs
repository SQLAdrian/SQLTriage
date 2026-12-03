/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Census of modal and confirm-before-write panels across the product (.razor and .razor.cs).
    /// HONESTY RULE: a scan of .razor text is a TRIPWIRE, NOT THE GUARANTEE.
    ///
    /// Enumerates overlay/backdrop panels and inline confirm panels, recording per site:
    /// file, line, CSS class of backdrop/overlay, role="dialog" presence, and whether
    /// it is a position:fixed overlay or an inline block.
    /// </summary>
    public class ConfirmPanelCensusTests
    {
        private readonly ITestOutputHelper _out;
        public ConfirmPanelCensusTests(ITestOutputHelper output) => _out = output;

        public sealed record CensusSite(
            string File,
            int Line,
            string CssClass,
            bool HasRoleDialog,
            string PanelType,
            string Snippet);

        private static HashSet<string> FindFixedPositionClasses(DirectoryInfo root)
        {
            var fixedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cssDirs = new[]
            {
                Path.Combine(root.FullName, "wwwroot", "css"),
                Path.Combine(root.FullName, "Components"),
                Path.Combine(root.FullName, "Pages"),
            };

            foreach (var dir in cssDirs)
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var cssFile in Directory.EnumerateFiles(dir, "*.css", SearchOption.AllDirectories))
                {
                    var norm = cssFile.Replace('\\', '/');
                    if (norm.Contains("/bin/") || norm.Contains("/obj/") || norm.Contains("/.git/"))
                        continue;

                    var cssText = File.ReadAllText(cssFile);
                    foreach (Match ruleMatch in Regex.Matches(cssText, @"\.([A-Za-z0-9_-]+)\s*\{([^}]*)\}"))
                    {
                        var className = ruleMatch.Groups[1].Value;
                        var body = ruleMatch.Groups[2].Value;
                        if (Regex.IsMatch(body, @"\bposition\s*:\s*fixed\b", RegexOptions.IgnoreCase))
                        {
                            fixedClasses.Add(className);
                        }
                    }
                }
            }

            return fixedClasses;
        }

        public static (List<CensusSite> Overlays, List<CensusSite> Inlines) ScanPanels(DirectoryInfo root)
        {
            var overlays = new List<CensusSite>();
            var inlines = new List<CensusSite>();
            var fixedClasses = FindFixedPositionClasses(root);

            var targetDirs = new[]
            {
                Path.Combine(root.FullName, "Components"),
                Path.Combine(root.FullName, "Pages"),
            };

            foreach (var dir in targetDirs)
            {
                if (!Directory.Exists(dir)) continue;

                foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(file);
                    if (ext != ".razor" && ext != ".cs") continue;

                    var normFile = file.Replace('\\', '/');
                    if (normFile.Contains("/bin/") || normFile.Contains("/obj/") || normFile.Contains("/.git/"))
                        continue;

                    var rel = Path.GetRelativePath(root.FullName, file).Replace('\\', '/');
                    var lines = File.ReadAllLines(file);

                    if (ext == ".razor")
                    {
                        for (int i = 0; i < lines.Length; i++)
                        {
                            var line = lines[i];
                            var m = Regex.Match(line, @"class\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
                            if (m.Success)
                            {
                                var clsStr = m.Groups[1].Value;
                                var tokens = clsStr.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                                // Match backdrop/overlay container classes once per site (do not match inner modal-dialog)
                                var matchedTokens = tokens.Where(t =>
                                    t.IndexOf("backdrop", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    t.IndexOf("overlay", StringComparison.OrdinalIgnoreCase) >= 0).ToList();

                                if (matchedTokens.Count > 0)
                                {
                                    // Check whether this element or its inner dialog element within nearby lines carries role="dialog"
                                    int start = Math.Max(0, i - 1);
                                    int count = Math.Min(lines.Length - start, 5);
                                    var chunk = string.Join("\n", lines.Skip(start).Take(count));
                                    bool hasRole = chunk.IndexOf("role=\"dialog\"", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                   chunk.IndexOf("role='dialog'", StringComparison.OrdinalIgnoreCase) >= 0;

                                    bool isFixed = matchedTokens.Any(t => fixedClasses.Contains(t));
                                    string panelType = isFixed ? "position:fixed overlay" : "inline block (no position:fixed)";

                                    var site = new CensusSite(
                                        rel,
                                        i + 1,
                                        string.Join(" ", matchedTokens),
                                        hasRole,
                                        panelType,
                                        line.Trim());

                                    if (isFixed)
                                    {
                                        overlays.Add(site);
                                    }
                                    else
                                    {
                                        inlines.Add(site);
                                    }
                                }
                            }
                        }
                    }

                    // Check for inline confirm boolean fields (including _confirmingRotation, _confirmingForceRotation, etc.)
                    if (!rel.EndsWith("Confirm.razor", StringComparison.OrdinalIgnoreCase) &&
                        !rel.EndsWith("ConfirmRenderTests.cs", StringComparison.OrdinalIgnoreCase))
                    {
                        for (int i = 0; i < lines.Length; i++)
                        {
                            var line = lines[i];
                            var m = Regex.Match(
                                line,
                                @"^\s*(?:(?:private|protected|public|internal)\s+)?bool\s+(_?[A-Za-z0-9_]*confirm[A-Za-z0-9_]*)\b",
                                RegexOptions.IgnoreCase);
                            if (m.Success && !line.Contains("=>") && !Regex.IsMatch(m.Groups[1].Value, @"^confirmed$", RegexOptions.IgnoreCase))
                            {
                                var varName = m.Groups[1].Value;
                                inlines.Add(new CensusSite(
                                    rel,
                                    i + 1,
                                    "field:" + varName,
                                    false,
                                    "inline block",
                                    line.Trim()));
                            }
                        }
                    }
                }
            }

            return (overlays, inlines);
        }

        [Fact]
        public void Confirm_panels_and_overlays_census()
        {
            var root = RawPassedScan.RepoRoot();
            var (overlays, inlines) = ScanPanels(root);

            _out.WriteLine($"=== POSITION:FIXED OVERLAY PANELS CENSUS (Total: {overlays.Count}) ===");
            _out.WriteLine(string.Format("{0,-45} | {1,-28} | {2,-10} | Type", "File:Line", "Class", "RoleDialog"));
            _out.WriteLine(new string('-', 100));

            foreach (var s in overlays)
            {
                var loc = $"{s.File}:{s.Line}";
                _out.WriteLine(string.Format("{0,-45} | {1,-28} | {2,-10} | {3}", loc, s.CssClass, s.HasRoleDialog, s.PanelType));
            }

            _out.WriteLine($"\n=== INLINE CONFIRM / OVERLAY PANELS CENSUS (Total: {inlines.Count}) ===");
            _out.WriteLine(string.Format("{0,-45} | {1,-32} | {2,-10} | Type", "File:Line", "Class / Field", "RoleDialog"));
            _out.WriteLine(new string('-', 105));

            foreach (var s in inlines)
            {
                var loc = $"{s.File}:{s.Line}";
                _out.WriteLine(string.Format("{0,-45} | {1,-32} | {2,-10} | {3}", loc, s.CssClass, s.HasRoleDialog, s.PanelType));
            }

            // (a) assert it saw more than 10 overlay sites (so an empty scan cannot pass)
            overlays.Count.Should().BeGreaterThan(10, "census must detect at least 10 position:fixed overlay sites");

            // (b) assert that FullDiagnosticsConfirm.razor carries role="dialog"
            var fdConfirmSite = overlays.FirstOrDefault(s => s.File.EndsWith("FullDiagnosticsConfirm.razor", StringComparison.OrdinalIgnoreCase));
            fdConfirmSite.Should().NotBeNull("FullDiagnosticsConfirm.razor must be in the overlay census");
            fdConfirmSite!.HasRoleDialog.Should().BeTrue("FullDiagnosticsConfirm.razor must carry role=\"dialog\"");

            // Assert inline scan catches ExportPack.razor.cs confirm fields beyond the 8 seed fields
            inlines.Should().Contain(s => s.File.EndsWith("ExportPack.razor.cs", StringComparison.OrdinalIgnoreCase) && s.CssClass == "field:_confirmingRotation");
            inlines.Should().Contain(s => s.File.EndsWith("ExportPack.razor.cs", StringComparison.OrdinalIgnoreCase) && s.CssClass == "field:_confirmingForceRotation");

            // (c) print every other site count
            var withRoleCount = overlays.Count(s => s.HasRoleDialog);
            var missingRoleCount = overlays.Count - withRoleCount;
            var inlineFieldCount = inlines.Count(s => s.CssClass.StartsWith("field:", StringComparison.Ordinal));
            var inlineOverlayClassCount = inlines.Count - inlineFieldCount;
            _out.WriteLine($"\nSUMMARY: position:fixed overlays: {overlays.Count} (with role=\"dialog\": {withRoleCount}, missing role=\"dialog\": {missingRoleCount}). Inline sites: {inlines.Count} ({inlineFieldCount} inline confirm bool fields + {inlineOverlayClassCount} non-fixed overlay classes).");
        }
    }
}
