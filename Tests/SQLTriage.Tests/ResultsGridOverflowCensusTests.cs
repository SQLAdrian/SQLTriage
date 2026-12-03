/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// A scan of CSS TEXT is a TRIPWIRE, NOT THE GUARANTEE; the guarantee is the desk's live harness probe on /audit (lane audit-grid-clip).
    /// </summary>
    public class ResultsGridOverflowCensusTests
    {
        private sealed record CssRule(
            string Source,
            string RawSelectorGroup,
            IReadOnlyList<string> Selectors,
            string Body);

        private sealed record CssDeclaration(
            string Property,
            string Value,
            bool Important);

        private static readonly Regex BlockCommentRegex =
            new(@"/\*[\s\S]*?\*/", RegexOptions.Compiled);

        private static readonly Regex ImportRegex =
            new(@"@import\s+(?:url\(\s*[""']?(?<u1>[^""')\s]+)[""']?\s*\)|[""'](?<u2>[^""']+)[""'])\s*;",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex MediaPrintStartRegex =
            new(@"@media\s+(?:only\s+)?print\b[^{;]*\{",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex ImportantSuffixRegex =
            new(@"!\s*important\s*$",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex WhitespaceRunRegex =
            new(@"\s+", RegexOptions.Compiled);

        private static string StripComments(string css) =>
            BlockCommentRegex.Replace(css, string.Empty);

        private static string ReadWithoutComments(string filePath, ISet<string> filesRead)
        {
            var full = Path.GetFullPath(filePath);
            filesRead.Add(full);
            return StripComments(File.ReadAllText(full));
        }

        private static string ExpandImports(
            string filePath,
            string cssRootDir,
            ISet<string> filesRead,
            ISet<string> activeStack)
        {
            var full = Path.GetFullPath(filePath);
            Assert.True(File.Exists(full), $"Imported stylesheet does not exist: {full}");
            if (!activeStack.Add(full))
            {
                return string.Empty;
            }

            try
            {
                var stripped = ReadWithoutComments(full, filesRead);
                return ImportRegex.Replace(stripped, m =>
                {
                    var rel = m.Groups["u1"].Success ? m.Groups["u1"].Value : m.Groups["u2"].Value;
                    var target = Path.GetFullPath(
                        Path.Combine(cssRootDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                    return "\n" + ExpandImports(target, cssRootDir, filesRead, activeStack) + "\n";
                });
            }
            finally
            {
                activeStack.Remove(full);
            }
        }

        private static int FindMatchingCloseBrace(string css, int openBraceIndex, int end)
        {
            int depth = 0;
            char quote = '\0';
            for (int i = openBraceIndex; i < end; i++)
            {
                char c = css[i];
                if (quote != '\0')
                {
                    if (c == '\\' && i + 1 < end)
                    {
                        i++;
                        continue;
                    }

                    if (c == quote)
                    {
                        quote = '\0';
                    }

                    continue;
                }

                if (c == '"' || c == '\'')
                {
                    quote = c;
                    continue;
                }

                if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }
                }
            }

            return end;
        }

        private static string DropMediaPrintBlocks(string cssWithoutComments)
        {
            var sb = new StringBuilder(cssWithoutComments.Length);
            int pos = 0;
            while (pos < cssWithoutComments.Length)
            {
                var m = MediaPrintStartRegex.Match(cssWithoutComments, pos);
                if (!m.Success)
                {
                    sb.Append(cssWithoutComments, pos, cssWithoutComments.Length - pos);
                    break;
                }

                sb.Append(cssWithoutComments, pos, m.Index - pos);
                int openBrace = m.Index + m.Length - 1;
                int closeBrace = FindMatchingCloseBrace(cssWithoutComments, openBrace, cssWithoutComments.Length);
                sb.Append('\n');
                pos = closeBrace < cssWithoutComments.Length ? closeBrace + 1 : cssWithoutComments.Length;
            }

            return sb.ToString();
        }

        private static bool IsNonSelectorAtBlock(string header)
        {
            int kwEnd = 1;
            while (kwEnd < header.Length && (char.IsLetterOrDigit(header[kwEnd]) || header[kwEnd] == '-'))
            {
                kwEnd++;
            }

            var kw = header.Substring(0, kwEnd).ToLowerInvariant();
            return kw is "@keyframes"
                or "@-webkit-keyframes"
                or "@-moz-keyframes"
                or "@font-face"
                or "@page"
                or "@property"
                or "@counter-style";
        }

        private static IReadOnlyList<string> SplitSelectorList(string selectorGroup)
        {
            var result = new List<string>();
            int segStart = 0;
            char quote = '\0';
            int parenDepth = 0;
            int bracketDepth = 0;

            for (int i = 0; i < selectorGroup.Length; i++)
            {
                char c = selectorGroup[i];
                if (quote != '\0')
                {
                    if (c == '\\' && i + 1 < selectorGroup.Length)
                    {
                        i++;
                        continue;
                    }

                    if (c == quote)
                    {
                        quote = '\0';
                    }

                    continue;
                }

                if (c == '"' || c == '\'')
                {
                    quote = c;
                    continue;
                }

                if (c == '(') parenDepth++;
                else if (c == ')' && parenDepth > 0) parenDepth--;
                else if (c == '[') bracketDepth++;
                else if (c == ']' && bracketDepth > 0) bracketDepth--;
                else if (c == ',' && parenDepth == 0 && bracketDepth == 0)
                {
                    var piece = WhitespaceRunRegex.Replace(
                        selectorGroup.Substring(segStart, i - segStart).Trim(), " ");
                    if (piece.Length > 0)
                    {
                        result.Add(piece);
                    }

                    segStart = i + 1;
                }
            }

            var tail = WhitespaceRunRegex.Replace(
                selectorGroup.Substring(segStart).Trim(), " ");
            if (tail.Length > 0)
            {
                result.Add(tail);
            }

            return result;
        }

        private static List<CssRule> CollectRules(string screenCss, string source)
        {
            var rules = new List<CssRule>();
            WalkRules(screenCss, 0, screenCss.Length, source, rules);
            return rules;
        }

        private static void WalkRules(string css, int start, int end, string source, List<CssRule> output)
        {
            int i = start;
            while (i < end)
            {
                while (i < end && (char.IsWhiteSpace(css[i]) || css[i] == '}'))
                {
                    i++;
                }

                if (i >= end)
                {
                    break;
                }

                int bracePos = -1;
                int semiPos = -1;
                char quote = '\0';
                int parenDepth = 0;
                for (int k = i; k < end; k++)
                {
                    char c = css[k];
                    if (quote != '\0')
                    {
                        if (c == '\\' && k + 1 < end)
                        {
                            k++;
                            continue;
                        }

                        if (c == quote)
                        {
                            quote = '\0';
                        }

                        continue;
                    }

                    if (c == '"' || c == '\'')
                    {
                        quote = c;
                        continue;
                    }

                    if (c == '(')
                    {
                        parenDepth++;
                        continue;
                    }

                    if (c == ')' && parenDepth > 0)
                    {
                        parenDepth--;
                        continue;
                    }

                    if (parenDepth == 0)
                    {
                        if (c == ';')
                        {
                            semiPos = k;
                            break;
                        }

                        if (c == '{')
                        {
                            bracePos = k;
                            break;
                        }
                    }
                }

                if (semiPos >= 0)
                {
                    i = semiPos + 1;
                    continue;
                }

                if (bracePos < 0)
                {
                    break;
                }

                string header = css.Substring(i, bracePos - i).Trim();
                int closeBrace = FindMatchingCloseBrace(css, bracePos, end);
                int innerStart = bracePos + 1;
                int innerEnd = closeBrace;

                if (header.StartsWith("@", StringComparison.Ordinal))
                {
                    if (!IsNonSelectorAtBlock(header))
                    {
                        WalkRules(css, innerStart, innerEnd, source, output);
                    }
                }
                else if (header.Length > 0)
                {
                    var selectors = SplitSelectorList(header);
                    if (selectors.Count > 0)
                    {
                        var body = css.Substring(innerStart, innerEnd - innerStart);
                        output.Add(new CssRule(source, header, selectors, body));
                    }
                }

                i = closeBrace < end ? closeBrace + 1 : end;
            }
        }

        private static List<CssDeclaration> ParseDeclarations(string body)
        {
            var decls = new List<CssDeclaration>();
            int segStart = 0;
            char quote = '\0';
            int parenDepth = 0;

            for (int i = 0; i <= body.Length; i++)
            {
                bool atEnd = i == body.Length;
                char c = atEnd ? ';' : body[i];

                if (!atEnd)
                {
                    if (quote != '\0')
                    {
                        if (c == '\\' && i + 1 < body.Length)
                        {
                            i++;
                            continue;
                        }

                        if (c == quote)
                        {
                            quote = '\0';
                        }

                        continue;
                    }

                    if (c == '"' || c == '\'')
                    {
                        quote = c;
                        continue;
                    }

                    if (c == '(')
                    {
                        parenDepth++;
                        continue;
                    }

                    if (c == ')' && parenDepth > 0)
                    {
                        parenDepth--;
                        continue;
                    }
                }

                if (atEnd || (c == ';' && parenDepth == 0))
                {
                    var seg = body.Substring(segStart, i - segStart).Trim();
                    segStart = i + 1;
                    if (seg.Length == 0)
                    {
                        continue;
                    }

                    int colon = seg.IndexOf(':');
                    if (colon <= 0)
                    {
                        continue;
                    }

                    var prop = seg.Substring(0, colon).Trim().ToLowerInvariant();
                    var rawVal = seg.Substring(colon + 1).Trim();
                    bool important = ImportantSuffixRegex.IsMatch(rawVal);
                    var cleanVal = ImportantSuffixRegex.Replace(rawVal, string.Empty).Trim();
                    if (prop.Length > 0 && cleanVal.Length > 0)
                    {
                        decls.Add(new CssDeclaration(prop, cleanVal, important));
                    }
                }
            }

            return decls;
        }

        private static string? EffectiveOverflowX(CssRule rule)
        {
            string? effective = null;
            bool important = false;
            foreach (var decl in ParseDeclarations(rule.Body))
            {
                if (decl.Property != "overflow-x" && decl.Property != "overflow")
                {
                    continue;
                }

                if (important && !decl.Important)
                {
                    continue;
                }

                var tokens = decl.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length == 0)
                {
                    continue;
                }

                effective = tokens[0].ToLowerInvariant();
                if (decl.Important)
                {
                    important = true;
                }
            }

            return effective;
        }

        private static string? ResolvePropertyAcrossRules(IEnumerable<CssRule> matchingRules, string propertyName)
        {
            string? effective = null;
            bool important = false;
            foreach (var rule in matchingRules)
            {
                foreach (var decl in ParseDeclarations(rule.Body))
                {
                    if (!string.Equals(decl.Property, propertyName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (important && !decl.Important)
                    {
                        continue;
                    }

                    effective = WhitespaceRunRegex.Replace(decl.Value.Trim(), " ").ToLowerInvariant();
                    if (decl.Important)
                    {
                        important = true;
                    }
                }
            }

            return effective;
        }

        private static (List<CssRule> Rules, HashSet<string> FilesRead) BuildAppScreenCascade(DirectoryInfo root)
        {
            var cssRoot = Path.Combine(root.FullName, "wwwroot", "css");
            var appCss = Path.Combine(cssRoot, "app.css");
            var filesRead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var activeStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var inlined = ExpandImports(appCss, cssRoot, filesRead, activeStack);
            var screenOnly = DropMediaPrintBlocks(inlined);
            var rules = CollectRules(screenOnly, "wwwroot/css/app.css (cascade)");
            return (rules, filesRead);
        }

        private static List<string> EnumerateAllCssFiles(DirectoryInfo root)
        {
            var files = new List<string>();
            var cssDir = Path.Combine(root.FullName, "wwwroot", "css");
            if (Directory.Exists(cssDir))
            {
                files.AddRange(Directory.EnumerateFiles(cssDir, "*.css", SearchOption.AllDirectories));
            }

            foreach (var dirName in new[] { "Pages", "Components" })
            {
                var dir = Path.Combine(root.FullName, dirName);
                if (Directory.Exists(dir))
                {
                    files.AddRange(Directory.EnumerateFiles(dir, "*.razor.css", SearchOption.AllDirectories));
                }
            }

            return files
                .Where(f =>
                {
                    var norm = f.Replace('\\', '/');
                    return !norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                        && !norm.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                        && !norm.Contains("/.git/", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
        }

        [Fact]
        public void Screen_cascade_resolves_results_grid_overflow_x_to_scroll_or_auto()
        {
            var root = RawPassedScan.RepoRoot();
            var (rules, filesRead) = BuildAppScreenCascade(root);

            Assert.True(
                filesRead.Count >= 10,
                $"Expected app.css cascade scan to read at least 10 CSS files, read {filesRead.Count}.");

            var exactResultsGridRules = rules
                .Where(r => r.Selectors.Any(s => string.Equals(s, ".results-grid", StringComparison.Ordinal)))
                .ToList();

            Assert.NotEmpty(exactResultsGridRules);

            var lastRule = exactResultsGridRules[^1];
            var effectiveX = EffectiveOverflowX(lastRule);

            Assert.True(
                effectiveX == "auto" || effectiveX == "scroll",
                $"Last .results-grid screen rule in app.css cascade must resolve overflow-x to 'auto' or 'scroll', got '{effectiveX ?? "<unset>"}' (body: {lastRule.Body.Trim()}).");
        }

        [Fact]
        public void No_screen_rule_clips_any_selector_ending_in_results_grid()
        {
            var root = RawPassedScan.RepoRoot();
            var cssFiles = EnumerateAllCssFiles(root);
            var filesRead = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var offenders = new List<string>();

            foreach (var file in cssFiles)
            {
                var rel = Path.GetRelativePath(root.FullName, file).Replace('\\', '/');
                var stripped = ReadWithoutComments(file, filesRead);
                var screenOnly = DropMediaPrintBlocks(stripped);
                var rules = CollectRules(screenOnly, rel);

                foreach (var rule in rules)
                {
                    var matchingSelectors = rule.Selectors
                        .Where(s => s.EndsWith(".results-grid", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (matchingSelectors.Count == 0)
                    {
                        continue;
                    }

                    foreach (var decl in ParseDeclarations(rule.Body))
                    {
                        if (decl.Property != "overflow"
                            && decl.Property != "overflow-x"
                            && decl.Property != "overflow-y")
                        {
                            continue;
                        }

                        var tokens = decl.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (tokens.Any(t =>
                                string.Equals(t, "hidden", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(t, "clip", StringComparison.OrdinalIgnoreCase)))
                        {
                            offenders.Add($"{rel} ({string.Join(", ", matchingSelectors)} -> {decl.Property}: {decl.Value})");
                        }
                    }
                }
            }

            Assert.True(
                filesRead.Count >= 10,
                $"Expected directory CSS scan to read at least 10 CSS files, read {filesRead.Count}.");

            Assert.True(
                offenders.Count == 0,
                "Screen CSS rules must never clip .results-grid on either axis: " + string.Join("; ", offenders));
        }

        [Fact]
        public void Expanded_detail_wraps_long_tokens_and_error_pre_preserves_wrapped_lines()
        {
            var root = RawPassedScan.RepoRoot();
            var (rules, filesRead) = BuildAppScreenCascade(root);

            Assert.True(
                filesRead.Count >= 10,
                $"Expected app.css cascade scan to read at least 10 CSS files, read {filesRead.Count}.");

            var expandedDetailRules = rules
                .Where(r => r.Selectors.Any(s => string.Equals(s, ".expanded-detail", StringComparison.Ordinal)))
                .ToList();
            Assert.NotEmpty(expandedDetailRules);
            Assert.Equal("anywhere", ResolvePropertyAcrossRules(expandedDetailRules, "overflow-wrap"));

            var errorTextRules = rules
                .Where(r => r.Selectors.Any(s => string.Equals(s, ".detail-error-text", StringComparison.Ordinal)))
                .ToList();
            Assert.NotEmpty(errorTextRules);
            Assert.Equal("pre-wrap", ResolvePropertyAcrossRules(errorTextRules, "white-space"));
        }
    }
}
