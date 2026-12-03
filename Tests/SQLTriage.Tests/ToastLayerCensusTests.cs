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
    /// A scan of CSS and razor TEXT is a TRIPWIRE, NOT THE GUARANTEE; the guarantee is the desk's 1024x768 hit-test (lane toasts-cover-modal-buttons).
    /// </summary>
    public class ToastLayerCensusTests
    {
        private readonly ITestOutputHelper _out;

        public ToastLayerCensusTests(ITestOutputHelper output) => _out = output;

        private sealed record OverlayLayerSite(string File, int Line, string Kind, int Z);

        private static Dictionary<string, List<int>> ResolveClassZIndices(DirectoryInfo root)
        {
            var classZ = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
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
                        foreach (Match zMatch in Regex.Matches(body, @"(?<![A-Za-z0-9_-])z-index\s*:\s*(-?\d+)\b", RegexOptions.IgnoreCase))
                        {
                            if (int.TryParse(zMatch.Groups[1].Value, out int z))
                            {
                                if (!classZ.TryGetValue(className, out var list))
                                {
                                    list = new List<int>();
                                    classZ[className] = list;
                                }
                                list.Add(z);
                            }
                        }
                    }
                }
            }

            return classZ;
        }

        private static List<string> FindStackingContextTrapRules(DirectoryInfo root)
        {
            var traps = new List<string>();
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

                    var rel = Path.GetRelativePath(root.FullName, cssFile).Replace('\\', '/');
                    var cssText = File.ReadAllText(cssFile);
                    var stripped = Regex.Replace(cssText, @"/\*[\s\S]*?\*/", "");
                    foreach (Match blockMatch in Regex.Matches(stripped, @"([^{}]+)\{([^}]*)\}"))
                    {
                        var selectorGroup = blockMatch.Groups[1].Value;
                        var body = blockMatch.Groups[2].Value;
                        bool hasPosition = Regex.IsMatch(body, @"\bposition\s*:", RegexOptions.IgnoreCase);
                        bool hasZIndex = Regex.IsMatch(body, @"(?<![A-Za-z0-9_-])z-index\s*:", RegexOptions.IgnoreCase);
                        if (!hasPosition || !hasZIndex)
                            continue;

                        foreach (var rawSel in selectorGroup.Split(','))
                        {
                            var sel = rawSel.Trim();
                            if (Regex.IsMatch(sel, @"\.(?:app-layout|app-content|page-fade-in)\s*$", RegexOptions.IgnoreCase))
                            {
                                traps.Add($"{rel} ({sel})");
                            }
                        }
                    }
                }
            }

            return traps;
        }

        private static List<OverlayLayerSite> ScanInlineFixedOverlays(DirectoryInfo root)
        {
            var inlineSites = new List<OverlayLayerSite>();
            var targetDirs = new[]
            {
                Path.Combine(root.FullName, "Components"),
                Path.Combine(root.FullName, "Pages"),
            };

            foreach (var dir in targetDirs)
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.razor", SearchOption.AllDirectories))
                {
                    var norm = file.Replace('\\', '/');
                    if (norm.Contains("/bin/") || norm.Contains("/obj/") || norm.Contains("/.git/"))
                        continue;

                    var rel = Path.GetRelativePath(root.FullName, file).Replace('\\', '/');
                    var lines = File.ReadAllLines(file);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        var line = lines[i];
                        foreach (Match styleMatch in Regex.Matches(line, @"style\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase))
                        {
                            var styleBody = styleMatch.Groups[1].Value;
                            if (!Regex.IsMatch(styleBody, @"\bposition\s*:\s*fixed\b", RegexOptions.IgnoreCase))
                                continue;

                            var zMatch = Regex.Match(styleBody, @"(?<![A-Za-z0-9_-])z-index\s*:\s*(-?\d+)\b", RegexOptions.IgnoreCase);
                            if (zMatch.Success && int.TryParse(zMatch.Groups[1].Value, out int z))
                            {
                                inlineSites.Add(new OverlayLayerSite(rel, i + 1, "inline", z));
                            }
                        }
                    }
                }
            }

            return inlineSites;
        }

        [Fact]
        public void Toast_layer_sits_below_every_modal_and_overlay_layer()
        {
            var root = RawPassedScan.RepoRoot();

            var appCssPath = Path.Combine(root.FullName, "wwwroot", "css", "app.css");
            var appCss = File.ReadAllText(appCssPath);
            var appCssStripped = Regex.Replace(appCss, @"/\*[\s\S]*?\*/", "");
            var toastRuleMatches = Regex.Matches(appCssStripped, @"(?<![A-Za-z0-9_-])\.toast-container\s*\{([^}]*)\}");
            toastRuleMatches.Count.Should().Be(1, "wwwroot/css/app.css must define exactly one .toast-container rule");

            var toastBody = toastRuleMatches[0].Groups[1].Value;
            var toastZMatch = Regex.Match(toastBody, @"(?<![A-Za-z0-9_-])z-index\s*:\s*(-?\d+)\b", RegexOptions.IgnoreCase);
            toastZMatch.Success.Should().BeTrue(".toast-container rule in wwwroot/css/app.css must set z-index");
            int toastZ = int.Parse(toastZMatch.Groups[1].Value);

            var classZMap = ResolveClassZIndices(root);
            var (overlays, _) = ConfirmPanelCensusTests.ScanPanels(root);

            var sites = new List<OverlayLayerSite>();
            var unresolved = new List<string>();

            foreach (var overlay in overlays)
            {
                var fullPath = Path.Combine(root.FullName, overlay.File);
                var fileLines = File.ReadAllLines(fullPath);
                var siteLine = overlay.Line >= 1 && overlay.Line <= fileLines.Length
                    ? fileLines[overlay.Line - 1]
                    : overlay.Snippet;

                int? inlineZ = null;
                var styleMatch = Regex.Match(siteLine, @"style\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
                if (styleMatch.Success)
                {
                    var zm = Regex.Match(styleMatch.Groups[1].Value, @"(?<![A-Za-z0-9_-])z-index\s*:\s*(-?\d+)\b", RegexOptions.IgnoreCase);
                    if (zm.Success && int.TryParse(zm.Groups[1].Value, out int parsedInlineZ))
                    {
                        inlineZ = parsedInlineZ;
                    }
                }

                var tokens = overlay.CssClass.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                var tokenMinZs = new List<int>();
                foreach (var token in tokens)
                {
                    if (classZMap.TryGetValue(token, out var zs) && zs.Count > 0)
                    {
                        tokenMinZs.Add(zs.Min());
                    }
                }

                int? resolvedZ = inlineZ ?? (tokenMinZs.Count > 0 ? tokenMinZs.Min() : null);
                if (resolvedZ == null)
                {
                    unresolved.Add($"{overlay.File}:{overlay.Line} ({overlay.CssClass})");
                }
                else
                {
                    sites.Add(new OverlayLayerSite(overlay.File, overlay.Line, overlay.CssClass, resolvedZ.Value));
                }
            }

            unresolved.Should().BeEmpty("every ScanPanels overlay site must resolve to a z-index from its class or inline style");

            var inlineSites = ScanInlineFixedOverlays(root);
            sites.AddRange(inlineSites);

            sites.Count.Should().BeGreaterOrEqualTo(30, "census must find at least 30 overlay sites so an empty scan goes red");

            var sorted = sites
                .OrderBy(s => s.Z)
                .ThenBy(s => s.File, StringComparer.Ordinal)
                .ThenBy(s => s.Line)
                .ToList();

            _out.WriteLine($"Toast z-index (.toast-container): {toastZ}");
            foreach (var s in sorted)
            {
                _out.WriteLine($"{s.File}:{s.Line} | {s.Kind} | {s.Z}");
            }

            var traps = FindStackingContextTrapRules(root);
            traps.Should().BeEmpty("no CSS rule ending in .app-layout, .app-content or .page-fade-in may set both position and z-index (INV-3 stacking-context trap)");

            var belowOrEqual = sorted.Where(s => s.Z <= toastZ).ToList();
            belowOrEqual.Should().BeEmpty(
                $"every modal and overlay layer must have z-index strictly greater than .toast-container ({toastZ}), but found: " +
                string.Join(", ", belowOrEqual.Select(s => $"{s.File}:{s.Line} ({s.Kind}={s.Z})")));
        }
    }
}
