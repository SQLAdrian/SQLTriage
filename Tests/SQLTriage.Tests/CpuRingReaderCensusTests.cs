/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>One SQL-bearing text of the product: where it is, and what it says.</summary>
    /// <param name="File">Repo-relative path, forward slashes (a Razor page by its <c>.razor</c> path).</param>
    /// <param name="Member"><c>Type.Member</c> for C#, the enclosing <c>id</c> values and the property for JSON
    /// (<c>live/live.cpu:sqlServer</c>), empty for a <c>.sql</c> file.</param>
    /// <param name="Kind">One of the <see cref="ProductSqlTexts"/> kinds.</param>
    /// <param name="Text">The text as the program holds it; a part that is not a literal reads <c>{?}</c>.</param>
    /// <param name="Line">The 1-based line in the source file (the <c>.razor</c> line for a page), 0 when not known.</param>
    internal sealed record ProductSqlText(string File, string Member, string Kind, string Text, int Line)
    {
        /// <summary><c>File::Member</c>, or the file alone for a <c>.sql</c> file.</summary>
        public string Key => Member.Length == 0 ? File : File + "::" + Member;

        /// <summary>The text with T-SQL comments removed (<see cref="SqlScan.StripComments"/>).</summary>
        public string Sql => _sql ??= SqlScan.StripComments(Text);
        private string? _sql;

        /// <summary>The key, with the line when it is known: for a failure message.</summary>
        public string Site => Line > 0 ? $"{Key} (line {Line})" : Key;
    }

    /// <summary>
    /// EVERY SQL-BEARING TEXT THE PRODUCT SHIPS, ENUMERATED FROM STRUCTURE (lane antigravity-waves-1-7-land, classes K3,
    /// K4 and K9; brief ruling R6: generic-engine SQL in Config JSON is in scope of every SQL class).
    ///
    /// <para><b>Sources.</b> (1) every string expression in the product's <c>.cs</c> files, from a Roslyn syntax tree:
    /// a string literal, an interpolated string, or a <c>+</c> chain of them is ONE text, and a part that is not a
    /// literal (a constant's name, an interpolation hole) reads <c>{?}</c>; (2) the same over the C# the Razor
    /// generator wrote for every page, read through <see cref="RazorGeneratedSources"/> (no <c>.razor</c> text is
    /// read); (3) every string value of the three Config JSON files, from a JSON parse; (4) every <c>.sql</c> file in
    /// scripts, BPScripts and ConfigScripts, whole.</para>
    ///
    /// <para><b>What the callers do with a text is a TRIPWIRE, and each says so.</b> The SITES come from structure. The
    /// SQL inside a text is then read as characters (after comments are removed), because a C# literal that holds
    /// <c>{?}</c> or doubled-quote dynamic SQL is not a statement a SQL parser accepts. A census built on this helper
    /// names that limit in its own comment.</para>
    ///
    /// <para><b>What it cannot see.</b> SQL assembled at run time from parts that are not literals in one expression
    /// (a StringBuilder, a format string filled later); SQL in a resource or a file outside the folders above. Two
    /// such files ship today and EVERY census built on this helper shares the gap: <c>Config/script-configurations.json</c>
    /// (run by DiagnosticScriptRunner) and <c>Data/Services/Portal/Export/identity_manifest.sql</c>.</para>
    /// </summary>
    internal static class ProductSqlTexts
    {
        internal const string KindCs = "cs";
        internal const string KindRazor = "razor";
        internal const string KindJson = "json";
        internal const string KindSql = "sql";

        /// <summary>What a non-literal part of a C# string expression reads as.</summary>
        internal const string Hole = "{?}";

        internal static readonly string[] JsonFiles =
        {
            "Config/alert-definitions.json", "Config/dashboard-config.json", "Config/ruleset.json",
        };

        internal static readonly string[] SqlFolders = { "scripts", "BPScripts", "ConfigScripts" };

        /// <summary>The Config JSON texts and the shipped <c>.sql</c> files: needs no product assembly.</summary>
        internal static List<ProductSqlText> ReadShippedFiles()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var texts = new List<ProductSqlText>();

            foreach (var rel in JsonFiles)
            {
                var path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(path), $"HARNESS: {rel} is not on disk under {root}");
                texts.AddRange(FromJson(rel, File.ReadAllText(path)));
            }

            foreach (var folder in SqlFolders)
            {
                var dir = Path.Combine(root, folder);
                Assert.True(Directory.Exists(dir), $"HARNESS: the folder {folder} is not on disk under {root}");
                foreach (var file in Directory.EnumerateFiles(dir, "*.sql", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.Ordinal))
                    texts.Add(new ProductSqlText(folder + "/" + Path.GetFileName(file), "", KindSql, File.ReadAllText(file), 0));
            }

            return texts;
        }

        /// <summary>Everything: the product's <c>.cs</c> files, its Razor pages (from the compiled assembly's embedded
        /// PDB, so a Debug build fails here and never skips), the Config JSON and the shipped <c>.sql</c> files.</summary>
        internal static List<ProductSqlText> ReadAll(ITestOutputHelper output, string whatIsRead)
        {
            var texts = new List<ProductSqlText>();
            foreach (var (path, tree) in ProductSyntax.ReadTrees(output, whatIsRead))
                texts.AddRange(FromSyntaxTree(path, path.EndsWith(".razor", StringComparison.Ordinal) ? KindRazor : KindCs, tree));
            var fromCode = texts.Count;

            texts.AddRange(ReadShippedFiles());
            output.WriteLine($"SQL-bearing texts read: {fromCode} string expressions from the product's code, "
                           + $"{texts.Count(t => t.Kind == KindJson)} Config JSON strings and {texts.Count(t => t.Kind == KindSql)} .sql files");
            return texts;
        }

        private static bool IsStringNode(SyntaxNode node) =>
            node is InterpolatedStringExpressionSyntax
            || (node is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression));

        private static bool IsChainLink(SyntaxNode? node) =>
            node is ParenthesizedExpressionSyntax
            || (node is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression));

        /// <summary>Every string expression of one syntax tree, each <c>+</c> chain as one text.</summary>
        internal static List<ProductSqlText> FromSyntaxTree(string path, string kind, SyntaxTree tree)
        {
            var texts = new List<ProductSqlText>();
            var seen = new HashSet<SyntaxNode>();
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                if (!IsStringNode(node)) continue;

                var top = node;
                while (IsChainLink(top.Parent)) top = top.Parent!;
                if (!seen.Add(top)) continue;

                var line = tree.GetMappedLineSpan(top.Span).StartLinePosition.Line + 1;
                texts.Add(new ProductSqlText(path, MemberOf(top), kind, Flatten(top), line));
            }

            return texts;
        }

        /// <summary>The text of a string expression, left to right. Iterative: a statement built from several hundred
        /// <c>+</c> parts is a tree that deep.</summary>
        private static string Flatten(SyntaxNode top)
        {
            var sb = new StringBuilder();
            var stack = new Stack<SyntaxNode>();
            stack.Push(top);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (node is ParenthesizedExpressionSyntax parenthesized)
                {
                    stack.Push(parenthesized.Expression);
                }
                else if (node is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression))
                {
                    stack.Push(binary.Right);
                    stack.Push(binary.Left);
                }
                else if (node is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
                {
                    sb.Append(literal.Token.ValueText);
                }
                else if (node is InterpolatedStringExpressionSyntax interpolated)
                {
                    foreach (var part in interpolated.Contents)
                    {
                        if (part is InterpolatedStringTextSyntax text) sb.Append(text.TextToken.ValueText);
                        else sb.Append(Hole);
                    }
                }
                else
                {
                    sb.Append(Hole);
                }
            }

            return sb.ToString();
        }

        /// <summary><c>Type.Member</c> of the declaration that holds a node: the innermost method, constructor,
        /// property or field, and the innermost type.</summary>
        private static string MemberOf(SyntaxNode node)
        {
            string? member = null;
            foreach (var ancestor in node.AncestorsAndSelf())
            {
                if (member == null)
                {
                    if (ancestor is MethodDeclarationSyntax method) member = method.Identifier.Text;
                    else if (ancestor is ConstructorDeclarationSyntax) member = ".ctor";
                    else if (ancestor is PropertyDeclarationSyntax property) member = property.Identifier.Text;
                    else if (ancestor is FieldDeclarationSyntax field)
                    {
                        var variable = field.Declaration.Variables.FirstOrDefault(v => v.Span.Contains(node.Span))
                                       ?? field.Declaration.Variables.First();
                        member = variable.Identifier.Text;
                    }
                }

                if (ancestor is BaseTypeDeclarationSyntax type) return type.Identifier.Text + "." + (member ?? "<type>");
            }

            return member ?? "<file>";
        }

        /// <summary>Every string value of a JSON document. The member is the <c>id</c> of each enclosing object that
        /// has one, outermost first, then the property name: <c>instance/instance.disk_space:sqlServer</c>.</summary>
        internal static List<ProductSqlText> FromJson(string path, string json)
        {
            var texts = new List<ProductSqlText>();
            using var doc = JsonDocument.Parse(json);
            WalkJson(doc.RootElement, new List<string>(), "", path, texts);
            return texts;
        }

        private static void WalkJson(JsonElement element, List<string> ids, string property, string path, List<ProductSqlText> into)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var pushed = false;
                if (element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    ids.Add(id.GetString() ?? "");
                    pushed = true;
                }

                foreach (var p in element.EnumerateObject()) WalkJson(p.Value, ids, p.Name, path, into);
                if (pushed) ids.RemoveAt(ids.Count - 1);
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray()) WalkJson(item, ids, property, path, into);
            }
            else if (element.ValueKind == JsonValueKind.String)
            {
                into.Add(new ProductSqlText(path, string.Join("/", ids) + ":" + property, KindJson, element.GetString() ?? "", 0));
            }
        }
    }

    /// <summary>
    /// The product's C# as SYNTAX TREES: every product <c>.cs</c> file from disk, and the C# the Razor generator wrote
    /// for every page, read through <see cref="RazorGeneratedSources"/> (no <c>.razor</c> text is read). Both halves are
    /// parsed with the preprocessor symbols the build used, so an <c>#if</c> region reads as the compiler read it.
    /// </summary>
    internal static class ProductSyntax
    {
        /// <summary>(repo-relative path, tree) for every product source; a Razor page by its <c>.razor</c> path. The
        /// Razor half comes from the compiled assembly's embedded PDB: a Debug build fails here, it never skips.</summary>
        internal static List<(string Path, SyntaxTree Tree)> ReadTrees(ITestOutputHelper output, string whatIsRead)
        {
            var product = typeof(ConfigFileHelper).Assembly;
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(product, output, whatIsRead);

            var root = RawPassedScan.RepoRoot().FullName;
            var symbols = RazorGeneratedSources.PreprocessorSymbols(product.Location);
            var options = new CSharpParseOptions(preprocessorSymbols: symbols);

            var trees = new List<(string Path, SyntaxTree Tree)>();
            foreach (var file in ProductCsFiles(root))
            {
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                trees.Add((rel, CSharpSyntaxTree.ParseText(File.ReadAllText(file), options, path: rel)));
            }

            var csFiles = trees.Count;
            foreach (var doc in RazorGeneratedSources.Read(product.Location))
                trees.Add((doc.RazorPath, RazorGeneratedSources.Parse(doc, symbols)));

            output.WriteLine($"product sources parsed: {csFiles} .cs files from disk, {trees.Count - csFiles} Razor-generated documents from the embedded PDB");
            Assert.True(csFiles > 100, $"liveness: only {csFiles} product .cs files were found under {root}");
            Assert.True(trees.Count > csFiles, "liveness: no Razor-generated document was read from the product assembly");
            return trees;
        }

        /// <summary>The product's own .cs files: the folders the product compiles from, never Tests, bin or obj
        /// (the same set PageCsvCellCensusTests reads). Data/Services/Analysis is removed from the compile.</summary>
        private static IEnumerable<string> ProductCsFiles(string root)
        {
            var sep = Path.DirectorySeparatorChar;
            var files = new List<string>(Directory.EnumerateFiles(root, "*.cs", SearchOption.TopDirectoryOnly));
            foreach (var folder in new[] { "Data", "Pages", "Components", "Cli", "Mcp" })
            {
                var dir = Path.Combine(root, folder);
                if (Directory.Exists(dir)) files.AddRange(Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories));
            }

            return files
                .Where(f => !f.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase)
                         && !f.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase)
                         && !f.Contains($"{sep}Data{sep}Services{sep}Analysis{sep}", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.Ordinal);
        }

        /// <summary>STRUCTURE: the tree holds an object creation <c>new typeName(...)</c> (the rightmost name of the
        /// created type). A target-typed <c>new(...)</c> is not seen.</summary>
        internal static bool Creates(SyntaxTree tree, string typeName) =>
            tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Any(o => RightmostName(o.Type) == typeName);

        /// <summary>CHARACTERS: the source text holds the word anywhere, a comment included.</summary>
        internal static bool Mentions(SyntaxTree tree, string word) =>
            tree.GetText().ToString().Contains(word, StringComparison.Ordinal);

        private static string RightmostName(TypeSyntax type) =>
            type is QualifiedNameSyntax qualified ? qualified.Right.Identifier.Text
            : type is IdentifierNameSyntax identifier ? identifier.Identifier.Text
            : type.ToString();

        private static SyntaxNode RootOf(string relPath)
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, relPath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), $"HARNESS: {relPath} is not on disk");
            return CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: relPath).GetRoot();
        }

        /// <summary><c>owner.member</c>, with the owner named bare or through its namespace.</summary>
        private static bool IsMemberOf(ExpressionSyntax expression, string owner, string member) =>
            expression is MemberAccessExpressionSyntax access
            && access.Name.Identifier.Text == member
            && (access.Expression is IdentifierNameSyntax bare ? bare.Identifier.Text == owner
                : access.Expression is MemberAccessExpressionSyntax qualified && qualified.Name.Identifier.Text == owner);

        /// <summary>STRUCTURE: for each method name declared in one product .cs file, how many calls of
        /// <c>owner.member(...)</c> its body holds (overloads of one name are summed).</summary>
        internal static Dictionary<string, int> CallsPerMethod(string relPath, string owner, string member) =>
            RootOf(relPath).DescendantNodes().OfType<MethodDeclarationSyntax>()
                .GroupBy(m => m.Identifier.Text, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => g.Sum(m => m.DescendantNodes().OfType<InvocationExpressionSyntax>().Count(i => IsMemberOf(i.Expression, owner, member))),
                    StringComparer.Ordinal);

        /// <summary>STRUCTURE: how many times one product .cs file reads <c>owner.member</c> as a value (not a call).</summary>
        internal static int ValueReads(string relPath, string owner, string member) =>
            RootOf(relPath).DescendantNodes().OfType<MemberAccessExpressionSyntax>()
                .Count(m => IsMemberOf(m, owner, member) && !(m.Parent is InvocationExpressionSyntax));

        /// <summary>STRUCTURE: how many calls of <c>owner.member(...)</c> in one product .cs file pass the literal
        /// <c>false</c> as an argument.</summary>
        internal static int CallsPassingFalse(string relPath, string owner, string member) =>
            RootOf(relPath).DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Count(i => IsMemberOf(i.Expression, owner, member)
                         && i.ArgumentList.Arguments.Any(a => a.Expression.IsKind(SyntaxKind.FalseLiteralExpression)));
    }

    /// <summary>
    /// Character helpers over a SQL text. TRIPWIRE tools, not a parser: they read characters. They exist because the
    /// texts <see cref="ProductSqlTexts"/> returns are not always statements a SQL parser accepts.
    /// </summary>
    internal static class SqlScan
    {
        /// <summary>The text with <c>--</c> and <c>/* */</c> comments replaced by one space each. A quote starts a
        /// string literal (a doubled quote stays inside it), and nothing inside a string literal is a comment.</summary>
        internal static string StripComments(string s)
        {
            var sb = new StringBuilder(s.Length);
            var n = s.Length;
            var i = 0;
            while (i < n)
            {
                var c = s[i];
                if (c == '\'')
                {
                    var j = i + 1;
                    while (j < n)
                    {
                        if (s[j] == '\'')
                        {
                            if (j + 1 < n && s[j + 1] == '\'') { j += 2; continue; }
                            break;
                        }

                        j++;
                    }

                    var end = Math.Min(j + 1, n);
                    sb.Append(s, i, end - i);
                    i = end;
                }
                else if (c == '-' && i + 1 < n && s[i + 1] == '-')
                {
                    var j = s.IndexOf('\n', i);
                    sb.Append(' ');
                    i = j < 0 ? n : j;
                }
                else if (c == '/' && i + 1 < n && s[i + 1] == '*')
                {
                    var depth = 1;
                    var j = i + 2;
                    while (j < n && depth > 0)
                    {
                        if (s[j] == '/' && j + 1 < n && s[j + 1] == '*') { depth++; j += 2; }
                        else if (s[j] == '*' && j + 1 < n && s[j + 1] == '/') { depth--; j += 2; }
                        else j++;
                    }

                    sb.Append(' ');
                    i = j;
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }

            return sb.ToString();
        }

        /// <summary>The text between an opening parenthesis and its match. <paramref name="afterOpen"/> is the index
        /// just past the opening parenthesis. An unmatched one returns the rest of the text.</summary>
        internal static string BalancedArgument(string text, int afterOpen)
        {
            var depth = 1;
            var j = afterOpen;
            while (j < text.Length && depth > 0)
            {
                if (text[j] == '(') depth++;
                else if (text[j] == ')') depth--;
                j++;
            }

            return depth == 0 ? text.Substring(afterOpen, j - 1 - afterOpen) : text.Substring(afterOpen);
        }

        /// <summary>Every place <paramref name="needle"/> occurs in <paramref name="text"/>, as [start, end).</summary>
        internal static List<(int Start, int End)> Spans(string text, string needle)
        {
            var spans = new List<(int, int)>();
            if (needle.Length == 0) return spans;
            for (var i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + 1, StringComparison.Ordinal))
                spans.Add((i, i + needle.Length));
            return spans;
        }

        internal static bool Inside(IEnumerable<(int Start, int End)> spans, int position) =>
            spans.Any(s => s.Start <= position && position < s.End);

        /// <summary>One line of a text for a failure message.</summary>
        internal static string Clip(string s, int max = 160)
        {
            var flat = Regex.Replace(s, @"\s+", " ").Trim();
            return flat.Length <= max ? flat : flat.Substring(0, max) + "...";
        }
    }

    /// <summary>
    /// <c>Data/Services/VolumeStatsSql.cs</c>, reached by REFLECTION. Why: the red-first step compiles these tests
    /// against the lane's base, where that file does not exist yet; a direct reference would stop the whole test
    /// assembly compiling there. A missing type or member is an assertion failure that names it.
    /// </summary>
    internal static class SharedVolumeSql
    {
        internal const string TypeName = "SQLTriage.Data.Services.VolumeStatsSql";

        private static Type Shared()
        {
            var type = typeof(ConfigFileHelper).Assembly.GetType(TypeName, throwOnError: false);
            Assert.True(type != null, $"{TypeName} is not in the product assembly. Data/Services/VolumeStatsSql.cs holds the one text "
                                    + "for reading sys.dm_os_volume_stats once per folder and for splitting a server file path.");
            return type!;
        }

        private static string Constant(string name)
        {
            var field = Shared().GetField(name, BindingFlags.Public | BindingFlags.Static);
            Assert.True(field != null && field.IsLiteral, $"{TypeName}.{name} is not a public constant.");
            return (string)field!.GetRawConstantValue()!;
        }

        private static string Call(string name, string column)
        {
            var method = Shared().GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
            Assert.True(method != null, $"{TypeName}.{name}(string) is not a public static method.");
            return (string)method!.Invoke(null, new object[] { column })!;
        }

        internal static string DirKeyExpr => Constant("DirKeyExpr");
        internal static string OnlineFilter => Constant("OnlineFilter");
        internal static string FolderRepresentativesCte => Constant("FolderRepresentativesCte");
        internal static string CursorFolderVolumesCte => Constant("CursorFolderVolumesCte");
        internal static string CursorFolderVolumesJoin => Constant("CursorFolderVolumesJoin");
        internal static string FileNameOf(string column) => Call("FileNameOf", column);
        internal static string FolderWithSeparatorOf(string column) => Call("FolderWithSeparatorOf", column);
    }

    /// <summary>
    /// The rule of class K3, shared by the whole-product census and the shipped-body test below.
    ///
    /// <para><b>INVARIANT (K3, lane antigravity-waves-1-7-land; queue item
    /// ring-buffer-cpu-readers-move-to-app-side-parser).</b> Every reader of <c>sys.dm_os_ring_buffers</c>
    /// RING_BUFFER_SCHEDULER_MONITOR parses the records app-side with <c>CpuRingRecord</c>, or is on
    /// <see cref="Rows"/> with the reason it cannot. Every first-party reader filters
    /// <c>record LIKE N'%&lt;SystemHealth&gt;%'</c> on the server, so a record without SystemHealth is never sent
    /// or shredded (W3-11), and the newest record a <c>TOP (1)</c> keeps is one that has a CPU sample.</para>
    ///
    /// <para><b>TRIPWIRE, stated plainly.</b> The reader SITES are enumerated from structure
    /// (<see cref="ProductSqlTexts"/>). Whether a text is a reader, whether it filters and whether it shreds XML
    /// on the server are read from its CHARACTERS: a reader is a text that holds the predicate
    /// <c>ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR'</c>, and the filter must be the next term after
    /// that predicate (<c>AND record LIKE ...</c>). A reader that names the buffer type another way (a variable,
    /// an IN list) is not seen. That part is a tripwire, not the guarantee.</para>
    /// </summary>
    internal static class CpuRingRule
    {
        internal enum Disposition
        {
            /// <summary>First-party SQL that shreds the record on the server because no app code sits behind it.
            /// It must still filter SystemHealth.</summary>
            ServerSide,

            /// <summary>Text this product ships as its author published it. Not changed, not checked.</summary>
            ThirdParty,
        }

        internal sealed record Row(Disposition Disposition, string Why);

        /// <summary>
        /// Every reader that does NOT parse app-side, keyed by <see cref="ProductSqlText.Key"/> (a <c>.sql</c> file
        /// and a third-party JSON file by its path alone). A server-side shred with no row fails; so does a row
        /// that matches no reader. An app-side reader (the text returns <c>record</c> and holds no XML method) needs
        /// no row.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, Row> Rows = new Dictionary<string, Row>(StringComparer.Ordinal)
        {
            ["Config/alert-definitions.json::cpu_sql_usage:query"] = new(Disposition.ServerSide,
                "generic alert engine: the evaluator runs the body and reads ONE number, so no record can come back to "
                + "CpuRingRecord. frequencySeconds 900. It reads the newest record that carries SystemHealth (TOP (1) after the filter)."),
            ["Config/alert-definitions.json::cpu_os_usage:query"] = new(Disposition.ServerSide,
                "generic alert engine, one number (as cpu_sql_usage). frequencySeconds 900. Newest record that carries SystemHealth."),
            ["Config/alert-definitions.json::processor_under_utilization:query"] = new(Disposition.ServerSide,
                "generic alert engine, one number (as cpu_sql_usage). frequencySeconds 21600. Newest record that carries SystemHealth."),
            ["Config/dashboard-config.json::live/live.cpu:sqlServer"] = new(Disposition.ServerSide,
                "generic panel engine: the panel body returns the value the stat card shows. Refresh 5 s. It copies the filtered "
                + "rows to a table variable with no sort (RingBufferPanelNoSortCensusTests) and shreds the ONE newest record."),
            ["Config/dashboard-config.json::correlation/corr.cpu_pct:sqlServer"] = new(Disposition.ServerSide,
                "generic panel engine, a TREND: it keeps the newest 60 records (about one per minute) because the chart draws an "
                + "hour of CPU, so one record is not all it needs. Refresh 60 s. Filtered before the XML of the 60 kept rows is read."),
            ["scripts/SQLDBA.ORG.sp_triage.sql"] = new(Disposition.ServerSide,
                "a T-SQL script the server runs with no app code behind it (the CPU history step and the CPU warning step): it must "
                + "shred on the server. Both readers filter SystemHealth."),
            ["BPScripts/Estimate server power and tuning headroom.sql"] = new(Disposition.ServerSide,
                "a T-SQL script run on the server from the Best Practice page, with no app code behind it; "
                + "PowerEstimateService is its app-side twin."),

            ["Config/ruleset.json"] = new(Disposition.ThirdParty,
                "Microsoft's SQL Assessment ruleset (the file's own \"name\": \"Microsoft ruleset\"), kept as published. "
                + "Its two readers filter SystemHealth and average two hours of records."),
            ["scripts/Check_BP_Servers.sql"] = new(Disposition.ThirdParty, "third-party script, kept as published (lane brief K3)."),
            ["BPScripts/Install-All-Scripts.sql"] = new(Disposition.ThirdParty, "third-party script bundle, kept as published (lane brief K3)."),
        };

        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        /// <summary>The predicate that makes a text a reader. One or two quotes: SQL inside dynamic SQL doubles them.</summary>
        internal static readonly Regex ReaderPredicate =
            new(@"ring_buffer_type\s*=\s*N?'{1,2}RING_BUFFER_SCHEDULER_MONITOR'{1,2}", Options);

        /// <summary>The SystemHealth filter as the NEXT term after the predicate.</summary>
        private static readonly Regex FilterNext =
            new(@"\G\s+AND\s+(?:\w+\.)?\[?record\]?\s+LIKE\s*N?'{1,2}%<SystemHealth>%'{1,2}", Options);

        /// <summary>An XML method or an XML conversion: the record is shredded on the server.</summary>
        private static readonly Regex ServerShred =
            new(@"\.value\s*\(|\.nodes\s*\(|CONVERT\s*\(\s*XML\b|AS\s+XML\s*\)", Options);

        internal static bool IsReader(ProductSqlText text) => ReaderPredicate.IsMatch(text.Sql);

        /// <summary>The problems of a set of texts under <paramref name="rows"/>, and one line per reader in
        /// <paramref name="seen"/>.</summary>
        internal static List<string> Judge(IEnumerable<ProductSqlText> texts, IReadOnlyDictionary<string, Row> rows, List<string> seen)
        {
            var problems = new List<string>();
            foreach (var text in texts.Where(IsReader))
            {
                var row = rows.TryGetValue(text.Key, out var byKey) ? byKey : rows.TryGetValue(text.File, out var byFile) ? byFile : null;
                var sql = text.Sql;
                var readers = ReaderPredicate.Matches(sql).Cast<Match>().ToList();
                var unfiltered = readers.Count(m => !FilterNext.Match(sql, m.Index + m.Length).Success);
                var shreds = ServerShred.IsMatch(sql);
                seen.Add($"{text.Site}: {readers.Count} reader(s), {unfiltered} with no SystemHealth filter, "
                         + (shreds ? "shreds on the server" : "returns the record (app-side)")
                         + (row == null ? "" : $" [{row.Disposition}: {row.Why}]"));

                if (row?.Disposition == Disposition.ThirdParty) continue;

                if (unfiltered > 0)
                    problems.Add($"NO SystemHealth FILTER {text.Site}: {unfiltered} of {readers.Count} reader(s) of RING_BUFFER_SCHEDULER_MONITOR "
                                 + "do not put AND record LIKE N'%<SystemHealth>%' right after the ring_buffer_type test. Without it the server "
                                 + "sends (or shreds) records that carry no CPU sample, and a TOP (1) can keep one. Add the filter, as "
                                 + "ResourceHistoryCollectorService.CpuBatchSql does.");

                if (shreds && row == null)
                    problems.Add($"SERVER-SIDE SHRED WITH NO ROW {text.Site}: this text reads the scheduler monitor ring buffer and calls an XML "
                                 + "method on the monitored server. Return the record as text and parse it with CpuRingRecord, or add a row to "
                                 + "CpuRingRule.Rows with the reason it cannot.");

                if (!shreds && row != null)
                    problems.Add($"ROW FOR AN APP-SIDE READER {text.Site}: CpuRingRule.Rows says it shreds on the server, and the text holds no "
                                 + "XML method. Delete the row.");
            }

            return problems;
        }

        /// <summary>Rows that match no reader in <paramref name="texts"/>.</summary>
        internal static List<string> StaleRows(IReadOnlyCollection<ProductSqlText> texts, IReadOnlyDictionary<string, Row> rows, Func<string, bool> inScope)
        {
            var readers = texts.Where(IsReader).ToList();
            return rows.Keys.Where(inScope)
                .Where(key => !readers.Any(t => t.Key == key || t.File == key))
                .OrderBy(k => k, StringComparer.Ordinal)
                .Select(key => $"STALE ROW {key}: CpuRingRule.Rows names it and no reader of RING_BUFFER_SCHEDULER_MONITOR was found there. "
                               + "Delete the row, or correct its key.")
                .ToList();
        }
    }

    /// <summary>
    /// THE WHOLE-PRODUCT CENSUS of class K3 (the rule and its limits: <see cref="CpuRingRule"/>). Scope: every product
    /// <c>.cs</c> file, every Razor page, the Config JSON files, scripts/*.sql, BPScripts/*.sql and ConfigScripts/*.sql.
    /// No count is pinned; each kind of source must yield at least one reader, and one named reader is a control.
    /// The SITES are read from STRUCTURE (<see cref="ProductSqlTexts"/>: Roslyn syntax trees, Razor-generated C#, a
    /// JSON parse, whole .sql files). What a text does with the ring buffer is read from its CHARACTERS: that part is
    /// a TRIPWIRE, not the guarantee, as <see cref="CpuRingRule"/> says.
    /// </summary>
    public sealed class CpuRingReaderCensusTests
    {
        private readonly ITestOutputHelper _out;

        public CpuRingReaderCensusTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void Every_scheduler_monitor_reader_filters_SystemHealth_and_every_server_side_shred_has_its_reason()
        {
            var texts = ProductSqlTexts.ReadAll(_out, "the SQL texts the CPU ring reader census reads (Razor pages come from a Release build only)");

            var seen = new List<string>();
            var problems = CpuRingRule.Judge(texts, CpuRingRule.Rows, seen);
            problems.AddRange(CpuRingRule.StaleRows(texts, CpuRingRule.Rows, _ => true));
            foreach (var line in seen.OrderBy(s => s, StringComparer.Ordinal)) _out.WriteLine("READER " + line);

            // Haystack before needle: each kind of source must yield a reader, and the reference reader must be seen
            // as app-side and filtered, or the instrument is blind.
            var readers = texts.Where(CpuRingRule.IsReader).ToList();
            foreach (var kind in new[] { ProductSqlTexts.KindCs, ProductSqlTexts.KindJson, ProductSqlTexts.KindSql })
                Assert.True(readers.Any(r => r.Kind == kind), $"liveness: no reader of RING_BUFFER_SCHEDULER_MONITOR was found in any {kind} source");
            Assert.True(readers.Any(r => r.File == "Data/Services/ResourceHistoryCollectorService.cs"),
                "liveness: the reference reader in Data/Services/ResourceHistoryCollectorService.cs was not found");

            Assert.True(problems.Count == 0, $"{problems.Count} problem(s):{Environment.NewLine}" + string.Join(Environment.NewLine, problems));
        }

        private static ProductSqlText Text(string file, string member, string sql) =>
            new(file, member, ProductSqlTexts.KindCs, sql, 1);

        private static readonly IReadOnlyDictionary<string, CpuRingRule.Row> NoRows = new Dictionary<string, CpuRingRule.Row>();

        [Fact]
        public void Control_a_reader_with_no_filter_is_named_and_a_filtered_one_is_not()
        {
            const string unfiltered = "SELECT record FROM sys.dm_os_ring_buffers WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR';";
            const string filtered = "SELECT record FROM sys.dm_os_ring_buffers WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%';";
            const string dynamicSql = "EXEC sys.sp_executesql N'SELECT record FROM sys.dm_os_ring_buffers WHERE ring_buffer_type = N''RING_BUFFER_SCHEDULER_MONITOR'' AND record LIKE N''%<SystemHealth>%'';';";

            Assert.Contains("NO SystemHealth FILTER", Assert.Single(CpuRingRule.Judge(new[] { Text("a.cs", "A.M", unfiltered) }, NoRows, new List<string>())));
            Assert.Empty(CpuRingRule.Judge(new[] { Text("a.cs", "A.M", filtered) }, NoRows, new List<string>()));
            Assert.Empty(CpuRingRule.Judge(new[] { Text("a.cs", "A.M", dynamicSql) }, NoRows, new List<string>()));

            // A filter that is only in a comment is no filter.
            var commented = unfiltered + " -- AND record LIKE N'%<SystemHealth>%'";
            Assert.Contains("NO SystemHealth FILTER", Assert.Single(CpuRingRule.Judge(new[] { Text("a.cs", "A.M", commented) }, NoRows, new List<string>())));

            // A text that only mentions the buffer's name is not a reader.
            Assert.Empty(CpuRingRule.Judge(new[] { Text("a.cs", "A.M", "PRINT 'recent RING_BUFFER_SCHEDULER_MONITOR records';") }, NoRows, new List<string>()));
        }

        [Fact]
        public void Control_a_server_side_shred_needs_a_row_and_a_row_needs_a_shred()
        {
            const string shred = "SELECT CONVERT(XML, record).value('(./Record/@id)[1]', 'int') FROM sys.dm_os_ring_buffers "
                               + "WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%';";
            const string appSide = "SELECT record FROM sys.dm_os_ring_buffers WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%';";
            var rows = new Dictionary<string, CpuRingRule.Row> { ["a.cs::A.M"] = new(CpuRingRule.Disposition.ServerSide, "control") };
            var thirdParty = new Dictionary<string, CpuRingRule.Row> { ["a.cs"] = new(CpuRingRule.Disposition.ThirdParty, "control") };

            Assert.Contains("SERVER-SIDE SHRED WITH NO ROW", Assert.Single(CpuRingRule.Judge(new[] { Text("a.cs", "A.M", shred) }, NoRows, new List<string>())));
            Assert.Empty(CpuRingRule.Judge(new[] { Text("a.cs", "A.M", shred) }, rows, new List<string>()));
            Assert.Contains("ROW FOR AN APP-SIDE READER", Assert.Single(CpuRingRule.Judge(new[] { Text("a.cs", "A.M", appSide) }, rows, new List<string>())));

            // A third-party file is not checked, and a row that matches no reader is stale.
            Assert.Empty(CpuRingRule.Judge(new[] { Text("a.cs", "A.M", shred.Replace(" AND record LIKE N'%<SystemHealth>%'", "")) }, thirdParty, new List<string>()));
            Assert.Contains("STALE ROW", Assert.Single(CpuRingRule.StaleRows(new[] { Text("b.cs", "B.M", appSide) }, rows, _ => true)));
        }

        [Fact]
        public void Control_the_comment_stripper_keeps_strings_and_drops_comments()
        {
            Assert.Equal("SELECT '--x'  , 1  ", SqlScan.StripComments("SELECT '--x' /* a /* b */ c */, 1 -- tail"));
            Assert.Equal("N'it''s -- not a comment'", SqlScan.StripComments("N'it''s -- not a comment'"));
            Assert.Equal("a, (b)", SqlScan.BalancedArgument("f(a, (b)) + 1", 2));
        }
    }

    /// <summary>
    /// K3, THE SHIPPED BODIES THIS LANE'S STAGE A1 CHANGED: the Config JSON alert and panel bodies and
    /// scripts/SQLDBA.ORG.sp_triage.sql. Same rule as the census above (<see cref="CpuRingRule"/>), over those files
    /// only, so it is red before the change and green after it whatever the C# readers do. It needs no product
    /// assembly. At the lane's base the three CPU alerts and panel live.cpu had no SystemHealth filter, and both
    /// sp_triage readers held <c>record LIKE'%%'</c>, which matches every record.
    /// </summary>
    public sealed class CpuRingShippedBodyTests
    {
        private readonly ITestOutputHelper _out;

        public CpuRingShippedBodyTests(ITestOutputHelper output) => _out = output;

        private static bool InScope(string file) =>
            file.StartsWith("Config/", StringComparison.Ordinal) || file == "scripts/SQLDBA.ORG.sp_triage.sql";

        [Fact]
        public void Every_shipped_config_body_and_sp_triage_reader_filters_SystemHealth()
        {
            var texts = ProductSqlTexts.ReadShippedFiles().Where(t => InScope(t.File)).ToList();

            var seen = new List<string>();
            var problems = CpuRingRule.Judge(texts, CpuRingRule.Rows, seen);
            problems.AddRange(CpuRingRule.StaleRows(texts, CpuRingRule.Rows, InScope));
            foreach (var line in seen) _out.WriteLine("READER " + line);

            var readers = texts.Where(CpuRingRule.IsReader).Select(t => t.Key).ToList();
            foreach (var expected in new[]
                     {
                         "Config/alert-definitions.json::cpu_sql_usage:query",
                         "Config/alert-definitions.json::cpu_os_usage:query",
                         "Config/alert-definitions.json::processor_under_utilization:query",
                         "Config/dashboard-config.json::live/live.cpu:sqlServer",
                         "scripts/SQLDBA.ORG.sp_triage.sql",
                     })
                Assert.True(readers.Contains(expected), $"liveness: the reader {expected} was not found; found: {string.Join(", ", readers)}");

            Assert.True(problems.Count == 0, $"{problems.Count} problem(s):{Environment.NewLine}" + string.Join(Environment.NewLine, problems));
        }

        /// <summary>The three alert bodies read ONE record: the newest that carries SystemHealth.</summary>
        [Theory]
        [InlineData("cpu_sql_usage")]
        [InlineData("cpu_os_usage")]
        [InlineData("processor_under_utilization")]
        public void A_cpu_alert_reads_the_newest_record_that_carries_SystemHealth(string alertId)
        {
            var body = ProductSqlTexts.ReadShippedFiles().Single(t => t.Key == $"Config/alert-definitions.json::{alertId}:query").Sql;
            Assert.Contains("SELECT TOP (1) CONVERT(XML, record) AS record FROM sys.dm_os_ring_buffers "
                          + "WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%' ORDER BY [timestamp] DESC",
                body, StringComparison.Ordinal);
        }
    }
}
