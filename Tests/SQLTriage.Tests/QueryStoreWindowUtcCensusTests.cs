/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// <b>INV-1.</b> A Query Store reader never compares Query Store times (<c>start_time</c>, <c>end_time</c>,
    /// <c>last_execution_time</c>, <c>first_execution_time</c>, ...) with a local clock (<c>GETDATE()</c>,
    /// <c>SYSDATETIME()</c>, <c>CURRENT_TIMESTAMP</c>). It uses <c>GETUTCDATE()</c>, <c>SYSUTCDATETIME()</c>, or
    /// <c>SYSDATETIMEOFFSET()</c>. Simplest form enforced here: a reader's text holds none of the three local clocks.
    ///
    /// <para><b>INV-2 (structure + character check).</b> Readers are enumerated structurally:
    /// (a) <c>Config/dashboard-config.json</c> and <c>Config/alert-definitions.json</c> are parsed as JSON and every
    /// string value containing <c>query_store</c> (case-insensitive) is taken as a reader;
    /// (b) Roslyn parses every <c>*.cs</c> file under <c>Data/</c> and takes each whole string-literal expression
    /// (a literal, an interpolated string, or a <c>+</c> chain of literals) whose text contains <c>query_store</c>
    /// (case-insensitive), never the other literals of the same member (for example, a sibling plan-cache literal
    /// reading <c>sys.dm_exec_query_stats.creation_time</c> in local time is not a Query Store reader).
    /// Within each reader the local-clock check is a character regex (<see cref="LocalClockRegex"/>):
    /// a tripwire inside a structural enumeration.</para>
    ///
    /// <para><b>Scope.</b> This census covers <c>Config/dashboard-config.json</c>, <c>Config/alert-definitions.json</c>
    /// and <c>Data/**/*.cs</c>. <c>Config/dashboard-config.superseded.json</c> is not scanned: it is the register of
    /// old bodies, never run as written. Out of scope: <c>.razor</c> files, <c>Config/sql-checks-*.json</c>,
    /// <c>Config/code_enhanced_final_validated.json</c>, <c>scripts/*.sql</c>, <c>BPScripts/</c>,
    /// <c>ConfigScripts/</c>, <c>Deploy/**</c>.</para>
    /// </summary>
    public sealed class QueryStoreWindowUtcCensusTests
    {
        private readonly ITestOutputHelper _out;

        public QueryStoreWindowUtcCensusTests(ITestOutputHelper output) => _out = output;

        internal static readonly string[] JsonConfigFiles =
        {
            "Config/dashboard-config.json",
            "Config/alert-definitions.json",
        };

        /// <summary>
        /// Reviewed allow-list of Query Store readers permitted to hold a local-clock token, keyed by
        /// <see cref="ReaderSite.AllowKey"/>, each with a one-line reason. Stale entries go red.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, string> AllowedOffenders =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
            };

        /// <summary>
        /// Character check inside each enumerated reader (case-insensitive): <c>GETDATE(</c>, <c>SYSDATETIME(</c>
        /// (with optional whitespace before <c>(</c>; does not match <c>SYSDATETIMEOFFSET(</c> or <c>GETUTCDATE(</c>),
        /// or bare <c>CURRENT_TIMESTAMP</c>.
        /// </summary>
        internal static readonly Regex LocalClockRegex = new(
            @"\b(GETDATE|SYSDATETIME)\s*\(|\bCURRENT_TIMESTAMP\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        internal static readonly Regex AnyClockRegex = new(
            @"\b(GETDATE|SYSDATETIME|GETUTCDATE|SYSUTCDATETIME|SYSDATETIMEOFFSET)\s*\(|\bCURRENT_TIMESTAMP\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        internal sealed record ReaderSite(
            string AllowKey,
            string File,
            string Target,
            string Text,
            IReadOnlyList<string> ClocksFound,
            IReadOnlyList<string> LocalClocks);

        private static bool HasBuildOutputSegment(string fullPath, string rootFullName)
        {
            var rel = Path.GetRelativePath(rootFullName, fullPath);
            var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return parts.Any(p =>
                string.Equals(p, "bin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "obj", StringComparison.OrdinalIgnoreCase));
        }

        internal static IReadOnlyList<string> FindClocks(Regex rx, string text) =>
            rx.Matches(text)
                .Select(m => Regex.Replace(m.Value, @"\s+", "").ToUpperInvariant())
                .ToList();

        internal static List<ReaderSite> ReadJsonReaders(string rootFullName)
        {
            var sites = new List<ReaderSite>();
            foreach (var relFile in JsonConfigFiles)
            {
                var fullPath = Path.Combine(rootFullName, relFile.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(fullPath), $"Expected config file not found: {fullPath}");

                using var doc = JsonDocument.Parse(File.ReadAllText(fullPath));
                WalkJson(doc.RootElement, relFile, "$", null, null, sites);
            }
            return sites;
        }

        private static void WalkJson(
            JsonElement element,
            string relFile,
            string jsonPath,
            string? ownerId,
            string? propertyName,
            List<ReaderSite> sites)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    var currentId = ownerId;
                    if (element.TryGetProperty("id", out var idProp) &&
                        idProp.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrEmpty(idProp.GetString()))
                    {
                        currentId = idProp.GetString();
                    }
                    foreach (var prop in element.EnumerateObject())
                    {
                        WalkJson(prop.Value, relFile, $"{jsonPath}.{prop.Name}", currentId, prop.Name, sites);
                    }
                    break;
                }
                case JsonValueKind.Array:
                {
                    var idx = 0;
                    foreach (var item in element.EnumerateArray())
                    {
                        WalkJson(item, relFile, $"{jsonPath}[{idx}]", ownerId, propertyName, sites);
                        idx++;
                    }
                    break;
                }
                case JsonValueKind.String:
                {
                    var text = element.GetString() ?? string.Empty;
                    if (!text.Contains("query_store", StringComparison.OrdinalIgnoreCase))
                        break;

                    var target = ownerId is not null
                        ? (propertyName is not null ? $"{ownerId}.{propertyName}" : ownerId)
                        : jsonPath;
                    var allowKey = $"{relFile}:{target}";
                    sites.Add(new ReaderSite(
                        allowKey,
                        relFile,
                        target,
                        text,
                        FindClocks(AnyClockRegex, text),
                        FindClocks(LocalClockRegex, text)));
                    break;
                }
            }
        }

        private static ExpressionSyntax UnwrapParens(ExpressionSyntax expr)
        {
            while (expr is ParenthesizedExpressionSyntax p)
                expr = p.Expression;
            return expr;
        }

        private static bool IsStringOrInterpolatedLiteral(ExpressionSyntax expr)
        {
            expr = UnwrapParens(expr);
            return expr is InterpolatedStringExpressionSyntax ||
                   (expr is LiteralExpressionSyntax lit &&
                    (lit.IsKind(SyntaxKind.StringLiteralExpression) ||
                     lit.IsKind(SyntaxKind.Utf8StringLiteralExpression)));
        }

        private static bool IsStringExpression(ExpressionSyntax expr)
        {
            expr = UnwrapParens(expr);
            if (IsStringOrInterpolatedLiteral(expr))
                return true;
            if (expr is BinaryExpressionSyntax bin && bin.IsKind(SyntaxKind.AddExpression))
                return IsStringExpression(bin.Left) || IsStringExpression(bin.Right);
            return false;
        }

        private static bool HasEnclosingStringAddChain(ExpressionSyntax expr)
        {
            SyntaxNode? parent = expr.Parent;
            while (parent is ParenthesizedExpressionSyntax)
                parent = parent.Parent;
            return parent is BinaryExpressionSyntax parentAdd &&
                   parentAdd.IsKind(SyntaxKind.AddExpression) &&
                   IsStringExpression(parentAdd);
        }

        private static void AppendStringExpressionText(ExpressionSyntax expr, StringBuilder sb)
        {
            expr = UnwrapParens(expr);
            if (expr is LiteralExpressionSyntax lit &&
                (lit.IsKind(SyntaxKind.StringLiteralExpression) ||
                 lit.IsKind(SyntaxKind.Utf8StringLiteralExpression)))
            {
                sb.Append(lit.Token.ValueText);
                return;
            }

            if (expr is InterpolatedStringExpressionSyntax interp)
            {
                foreach (var part in interp.Contents)
                {
                    if (part is InterpolatedStringTextSyntax textPart)
                        sb.Append(textPart.TextToken.ValueText);
                    else
                        sb.Append(' ');
                }
                return;
            }

            if (expr is BinaryExpressionSyntax bin && bin.IsKind(SyntaxKind.AddExpression) && IsStringExpression(bin))
            {
                AppendStringExpressionText(bin.Left, sb);
                AppendStringExpressionText(bin.Right, sb);
                return;
            }

            sb.Append(' ');
        }

        internal static List<ReaderSite> ExtractCSharpQueryStoreReaders(SyntaxNode root, string relFile)
        {
            var sites = new List<ReaderSite>();
            foreach (var expr in root.DescendantNodes().OfType<ExpressionSyntax>())
            {
                if (expr is ParenthesizedExpressionSyntax)
                    continue;
                if (!IsStringExpression(expr) || HasEnclosingStringAddChain(expr))
                    continue;

                var sb = new StringBuilder();
                AppendStringExpressionText(expr, sb);
                var text = sb.ToString();
                if (!text.Contains("query_store", StringComparison.OrdinalIgnoreCase))
                    continue;

                var typeName = expr.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? "?";
                var memberName = expr.Ancestors().Select(a => a switch
                {
                    MethodDeclarationSyntax md => md.Identifier.ValueText,
                    ConstructorDeclarationSyntax => ".ctor",
                    PropertyDeclarationSyntax pd => pd.Identifier.ValueText,
                    IndexerDeclarationSyntax => "this[]",
                    FieldDeclarationSyntax fd => fd.Declaration.Variables.FirstOrDefault()?.Identifier.ValueText,
                    _ => null,
                }).FirstOrDefault(n => n is not null) ?? "?";

                var line = expr.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                var memberKey = $"{typeName}.{memberName}";
                sites.Add(new ReaderSite(
                    $"{relFile}:{memberKey}",
                    relFile,
                    $"{memberKey}:{line}",
                    text,
                    FindClocks(AnyClockRegex, text),
                    FindClocks(LocalClockRegex, text)));
            }
            return sites;
        }

        internal static List<ReaderSite> ReadCSharpReaders(string rootFullName)
        {
            var dataDir = Path.Combine(rootFullName, "Data");
            Assert.True(Directory.Exists(dataDir), $"Expected Data directory at {dataDir}");

            var csFiles = Directory.EnumerateFiles(dataDir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !HasBuildOutputSegment(f, rootFullName))
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
            Assert.True(csFiles.Count >= 50, $"Expected Data/ to hold at least 50 .cs files, found {csFiles.Count}");

            var sites = new List<ReaderSite>();
            foreach (var file in csFiles)
            {
                var rel = Path.GetRelativePath(rootFullName, file).Replace('\\', '/');
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), DdlHoleProvenance.ParseOptions, file);
                sites.AddRange(ExtractCSharpQueryStoreReaders(tree.GetRoot(), rel));
            }
            return sites;
        }

        [Fact]
        public void Every_query_store_reader_compares_windows_in_utc_or_is_on_the_reviewed_allow_list()
        {
            var rootFullName = RawPassedScan.RepoRoot().FullName;
            var jsonReaders = ReadJsonReaders(rootFullName);
            var csReaders = ReadCSharpReaders(rootFullName);
            var allReaders = jsonReaders.Concat(csReaders).ToList();

            foreach (var r in allReaders)
            {
                var clocks = r.ClocksFound.Count == 0 ? "none" : string.Join(",", r.ClocksFound);
                _out.WriteLine($"{r.File}\t{r.Target}\tclocks={clocks}");
            }

            Assert.True(
                allReaders.Count >= 12,
                $"Expected at least 12 Query Store readers across Config JSON and Data/**/*.cs, found {allReaders.Count} (json={jsonReaders.Count}, cs={csReaders.Count}).");

            var blankReasons = AllowedOffenders
                .Where(kv => string.IsNullOrWhiteSpace(kv.Value))
                .Select(kv => kv.Key)
                .ToList();

            var offendingSites = allReaders.Where(r => r.LocalClocks.Count > 0).ToList();
            var offendingKeys = offendingSites
                .Select(r => r.AllowKey)
                .Distinct(StringComparer.Ordinal)
                .ToHashSet(StringComparer.Ordinal);

            var unexpected = offendingSites
                .Where(r => !AllowedOffenders.ContainsKey(r.AllowKey))
                .Select(r => $"{r.File} ({r.Target}): local clock [{string.Join(", ", r.LocalClocks)}]")
                .ToList();

            var staleAllowed = AllowedOffenders.Keys
                .Where(k => !offendingKeys.Contains(k))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();

            Assert.True(
                blankReasons.Count == 0 && unexpected.Count == 0 && staleAllowed.Count == 0,
                "INV-1/INV-2 QueryStoreWindowUtcCensusTests failed.\n" +
                (unexpected.Count > 0
                    ? "Query Store reader(s) using a local clock (use GETUTCDATE(), SYSUTCDATETIME() or SYSDATETIMEOFFSET()):\n  " +
                      string.Join("\n  ", unexpected) + "\n"
                    : "") +
                (staleAllowed.Count > 0
                    ? "Stale AllowedOffenders entry(ies) that no longer offend (remove them): " +
                      string.Join(", ", staleAllowed) + "\n"
                    : "") +
                (blankReasons.Count > 0
                    ? "AllowedOffenders entry(ies) with blank reason: " + string.Join(", ", blankReasons)
                    : ""));
        }

        [Theory]
        [InlineData("WHERE i.start_time >= DATEADD(HOUR, -24, GETDATE())", true)]
        [InlineData("WHERE i.start_time >= DATEADD(HOUR, -24, getdate ())", true)]
        [InlineData("WHERE i.start_time >= SYSDATETIME()", true)]
        [InlineData("WHERE i.start_time >= sysdatetime ()", true)]
        [InlineData("WHERE p.last_execution_time < CURRENT_TIMESTAMP", true)]
        [InlineData("WHERE i.start_time >= DATEADD(HOUR, -24, GETUTCDATE())", false)]
        [InlineData("WHERE i.start_time >= DATEADD(DAY, -60, SYSUTCDATETIME())", false)]
        [InlineData("SELECT DATEDIFF_BIG(second, MIN(i.start_time), SYSDATETIMEOFFSET())", false)]
        [InlineData("SELECT current_timestamp_utc FROM t", false)]
        public void Local_clock_tripwire_matches_local_clocks_and_ignores_utc_and_offset_clocks(string sql, bool expectLocalClock)
        {
            var found = FindClocks(LocalClockRegex, sql);
            Assert.Equal(expectLocalClock, found.Count > 0);
        }

        [Fact]
        public void CSharp_extractor_takes_each_string_expression_whole_and_ignores_sibling_plan_cache_literals()
        {
            const string sample = @"
namespace Sample
{
    internal sealed class Probe
    {
        private const string ChainOffender =
            ""SELECT 1 FROM sys.database_query_store_options ""
            + ""WHERE EXISTS (SELECT 1 FROM sys.query_store_plan p WHERE p.last_compile_start_time >= SYSDATETIME());"";

        public void Gather(string tag)
        {
            const string planSql = ""SELECT MIN(qs.creation_time), GETDATE() FROM sys.dm_exec_query_stats qs;"";
            const string qsSql = ""SELECT 1 FROM sys.query_store_runtime_stats_interval i WHERE i.start_time >= SYSUTCDATETIME();"";
            var interpOffender = $""SELECT {tag} FROM sys.query_store_plan WHERE last_execution_time >= CURRENT_TIMESTAMP;"";
            _ = planSql + qsSql + interpOffender;
        }
    }
}";
            var tree = CSharpSyntaxTree.ParseText(sample, DdlHoleProvenance.ParseOptions);
            var readers = ExtractCSharpQueryStoreReaders(tree.GetRoot(), "Data/Sample.cs");

            // planSql does not mention query_store, so only ChainOffender, qsSql, and interpOffender are readers.
            Assert.Equal(3, readers.Count);
            var offenders = readers.Where(r => r.LocalClocks.Count > 0).ToList();
            Assert.Equal(2, offenders.Count);
            Assert.Contains(offenders, r => r.AllowKey == "Data/Sample.cs:Probe.ChainOffender" && r.LocalClocks.Contains("SYSDATETIME("));
            Assert.Contains(offenders, r => r.AllowKey == "Data/Sample.cs:Probe.Gather" && r.LocalClocks.Contains("CURRENT_TIMESTAMP"));
            Assert.Contains(readers, r => r.AllowKey == "Data/Sample.cs:Probe.Gather" && r.LocalClocks.Count == 0 && r.ClocksFound.Contains("SYSUTCDATETIME("));
        }
    }
}
