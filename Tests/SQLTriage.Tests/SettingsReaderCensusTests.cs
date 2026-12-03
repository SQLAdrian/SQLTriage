/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-1 (lane settings-without-readers-census, seeded by the animation-switch fix at dev 961a64fe):
    /// every public <c>Get*</c> method on <c>Data/UserSettingsService.cs</c> has at least one reader in
    /// product code outside the settings service, its interface and the Settings page, or is a named row
    /// in <see cref="Debt"/> with its reason.
    ///
    /// <para><b>Two halves.</b> The C# half is STRUCTURAL: it parses every product <c>*.cs</c> file under
    /// the fixed scan roots with Roslyn (<see cref="CSharpSyntaxTree"/>) and inspects each
    /// <see cref="InvocationExpressionSyntax"/> for its rightmost simple name
    /// (<see cref="MemberAccessExpressionSyntax"/>, <see cref="MemberBindingExpressionSyntax"/> for
    /// conditional access <c>x?.GetY()</c>, or <see cref="SimpleNameSyntax"/>). The Razor half is a
    /// character-scan TRIPWIRE: <c>*.razor</c> files are not parsed as C# here, so this half scans
    /// characters for <c>.&lt;GetterName&gt;(</c>.</para>
    ///
    /// <para><b>Known masking gap.</b> Readers are matched by NAME, so a same-named method on another
    /// type counts as a reader.</para>
    /// </summary>
    public class SettingsReaderCensusTests
    {
        private readonly ITestOutputHelper _out;

        public SettingsReaderCensusTests(ITestOutputHelper output) => _out = output;

        private const string UserSettingsServiceRelative = "Data/UserSettingsService.cs";
        private const string UserSettingsInterfaceRelative = "Data/Services/IUserSettingsService.cs";

        internal static readonly string[] ScanRoots =
        {
            "Cli",
            "Components",
            "Data",
            "Mcp",
            "Pages",
            "Properties",
        };

        /// <summary>
        /// Frozen unread getters on <c>UserSettingsService</c>, each with its reason. Stored as an array
        /// so a duplicate entry can exist and be named by the no-duplicates fact.
        /// </summary>
        public static readonly (string Name, string Reason)[] Debt =
        {
            ("GetNoPantsDisclaimerAccepted", "read only by the Settings page, where it gates the one-time No-Pants disclaimer (Pages/Settings.razor.cs:1247); not a broken switch; keep"),
            ("GetShowRemediationCost", "no reader outside the settings service and the Settings page (scout S4, 2026-10-21); wire or remove: queue/settings-saved-but-unread-wire-or-remove.md"),
            ("GetComplianceTier", "no reader outside the settings service and the Settings page (scout S4, 2026-10-21); wire or remove: queue/settings-saved-but-unread-wire-or-remove.md"),
            ("GetConsultancyName", "no reader outside the settings service and the Settings page (scout S4, 2026-10-21); wire or remove: queue/settings-saved-but-unread-wire-or-remove.md"),
            ("GetEngagementDuration", "no reader outside the settings service and the Settings page (scout S4, 2026-10-21); wire or remove: queue/settings-saved-but-unread-wire-or-remove.md"),
            ("GetMonthlyOpexPerServerNZD", "no reader outside the settings service and the Settings page (scout S4, 2026-10-21); wire or remove: queue/settings-saved-but-unread-wire-or-remove.md"),
        };

        internal sealed record CensusSnapshot(
            IReadOnlyDictionary<string, int> Getters,
            int TotalCsFiles,
            int ScannedCsFiles,
            int ScannedRazorFiles,
            IReadOnlyDictionary<string, List<string>> ReadersByGetter);

        private static readonly Lazy<CensusSnapshot> CachedSnapshot = new(BuildSnapshot);

        internal static string? InvokedName(InvocationExpressionSyntax invocation)
        {
            SimpleNameSyntax? name = invocation.Expression switch
            {
                MemberAccessExpressionSyntax m => m.Name,
                MemberBindingExpressionSyntax b => b.Name,
                SimpleNameSyntax s => s,
                _ => null,
            };
            return name?.Identifier.ValueText;
        }

        internal static List<string> ParseInvokedNames(string csharpSource, string path = "")
        {
            var tree = CSharpSyntaxTree.ParseText(csharpSource, DdlHoleProvenance.ParseOptions, path);
            var names = new List<string>();
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var invoked = InvokedName(invocation);
                if (invoked is not null)
                    names.Add(invoked);
            }
            return names;
        }

        private static bool HasBuildOutputSegment(string fullPath, string rootFullName)
        {
            var rel = Path.GetRelativePath(rootFullName, fullPath);
            var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return parts.Any(p =>
                string.Equals(p, "bin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "obj", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsExcludedCSharpFile(string relPath)
        {
            if (string.Equals(relPath, UserSettingsServiceRelative, StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(relPath, UserSettingsInterfaceRelative, StringComparison.OrdinalIgnoreCase))
                return true;
            if (relPath.StartsWith("Pages/Settings", StringComparison.OrdinalIgnoreCase) &&
                relPath.EndsWith(".razor.cs", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        private static bool IsExcludedRazorFile(string relPath)
        {
            return relPath.StartsWith("Pages/Settings", StringComparison.OrdinalIgnoreCase) &&
                   relPath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase);
        }

        internal static Dictionary<string, int> ParseUserSettingsGetters(string rootFullName)
        {
            var path = Path.Combine(rootFullName, UserSettingsServiceRelative.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), $"{UserSettingsServiceRelative} not found under repo root: {path}");

            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), DdlHoleProvenance.ParseOptions, path);
            var serviceClass = tree.GetRoot()
                .DescendantNodes()
                .OfType<ClassDeclarationSyntax>()
                .Single(c => c.Identifier.ValueText == "UserSettingsService");

            var getters = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var method in serviceClass.Members.OfType<MethodDeclarationSyntax>())
            {
                if (!method.Modifiers.Any(SyntaxKind.PublicKeyword))
                    continue;
                var name = method.Identifier.ValueText;
                if (!name.StartsWith("Get", StringComparison.Ordinal))
                    continue;
                var line = method.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                getters[name] = line;
            }
            return getters;
        }

        private static CensusSnapshot BuildSnapshot()
        {
            var root = RawPassedScan.RepoRoot();
            var rootFullName = root.FullName;

            foreach (var relDir in ScanRoots)
            {
                var dirPath = Path.Combine(rootFullName, relDir);
                Assert.True(Directory.Exists(dirPath), $"Expected scan root '{relDir}' to exist at {dirPath}");
            }

            var getters = ParseUserSettingsGetters(rootFullName);

            var allCsFiles = new List<string>();
            allCsFiles.AddRange(Directory
                .EnumerateFiles(rootFullName, "*.cs", SearchOption.TopDirectoryOnly)
                .Where(f => !HasBuildOutputSegment(f, rootFullName)));

            var allRazorFiles = new List<string>();
            allRazorFiles.AddRange(Directory
                .EnumerateFiles(rootFullName, "*.razor", SearchOption.TopDirectoryOnly)
                .Where(f => !HasBuildOutputSegment(f, rootFullName)));

            foreach (var relDir in ScanRoots)
            {
                var dirPath = Path.Combine(rootFullName, relDir);
                allCsFiles.AddRange(Directory
                    .EnumerateFiles(dirPath, "*.cs", SearchOption.AllDirectories)
                    .Where(f => !HasBuildOutputSegment(f, rootFullName)));
                allRazorFiles.AddRange(Directory
                    .EnumerateFiles(dirPath, "*.razor", SearchOption.AllDirectories)
                    .Where(f => !HasBuildOutputSegment(f, rootFullName)));
            }

            allCsFiles = allCsFiles.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.Ordinal).ToList();
            allRazorFiles = allRazorFiles.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.Ordinal).ToList();

            var readersByGetter = getters.Keys.ToDictionary(
                k => k,
                _ => new List<string>(),
                StringComparer.Ordinal);

            var scannedCs = 0;
            foreach (var file in allCsFiles)
            {
                var rel = Path.GetRelativePath(rootFullName, file).Replace('\\', '/');
                if (IsExcludedCSharpFile(rel))
                    continue;
                scannedCs++;

                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), DdlHoleProvenance.ParseOptions, file);
                foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var name = InvokedName(invocation);
                    if (name is null || !readersByGetter.TryGetValue(name, out var sites))
                        continue;
                    var line = invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    sites.Add($"{rel}:{line}");
                }
            }

            var scannedRazor = 0;
            foreach (var file in allRazorFiles)
            {
                var rel = Path.GetRelativePath(rootFullName, file).Replace('\\', '/');
                if (IsExcludedRazorFile(rel))
                    continue;
                scannedRazor++;

                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    var lineText = lines[i];
                    if (lineText.IndexOf(".Get", StringComparison.Ordinal) < 0)
                        continue;

                    foreach (var (getter, sites) in readersByGetter)
                    {
                        if (lineText.Contains("." + getter + "(", StringComparison.Ordinal))
                            sites.Add($"{rel}:{i + 1}");
                    }
                }
            }

            return new CensusSnapshot(getters, allCsFiles.Count, scannedCs, scannedRazor, readersByGetter);
        }

        [Fact]
        public void InvokedName_SelfTest_Finds_Conditional_Member_And_Simple_Calls()
        {
            const string sample = "class Probe { void M() { a?.GetX(); a.GetX(); GetX(); } }";
            var calls = ParseInvokedNames(sample).Where(n => n == "GetX").ToList();
            Assert.Equal(3, calls.Count);
        }

        [Fact]
        public void Every_Getter_With_No_Reader_Is_In_The_Debt_List()
        {
            var snap = CachedSnapshot.Value;

            Assert.NotEmpty(snap.Getters);
            _out.WriteLine($"UserSettingsService public Get* count: {snap.Getters.Count}");

            Assert.True(snap.TotalCsFiles > 500,
                $"Expected scan roots to hold more than 500 .cs files, but found {snap.TotalCsFiles}.");
            _out.WriteLine($"Scan roots .cs files: {snap.TotalCsFiles} total ({snap.ScannedCsFiles} scanned after exclusions); .razor files scanned: {snap.ScannedRazorFiles}");

            var debtNames = new HashSet<string>(Debt.Select(d => d.Name), StringComparer.Ordinal);

            var unreadGetters = snap.Getters
                .Where(kv => snap.ReadersByGetter[kv.Key].Count == 0)
                .OrderBy(kv => kv.Value)
                .ToList();

            _out.WriteLine($"Unread getters ({unreadGetters.Count}):");
            foreach (var (name, line) in unreadGetters)
                _out.WriteLine($"  {name}: {UserSettingsServiceRelative}:{line}");

            var offenders = unreadGetters
                .Where(kv => !debtNames.Contains(kv.Key))
                .Select(kv => $"{kv.Key}: {UserSettingsServiceRelative}:{kv.Value}")
                .ToList();

            foreach (var offender in offenders)
                _out.WriteLine(offender);

            Assert.True(
                offenders.Count == 0,
                "INV-1 SettingsReaderCensusTests (a) failed: public Get* method(s) on UserSettingsService have no reader in product code and are not listed in Debt:\n" +
                string.Join("\n", offenders));
        }

        [Fact]
        public void Every_Debt_List_Name_Is_Still_A_Getter_And_Still_Has_No_Reader()
        {
            var snap = CachedSnapshot.Value;

            Assert.NotEmpty(snap.Getters);
            Assert.True(snap.TotalCsFiles > 500,
                $"Expected scan roots to hold more than 500 .cs files, but found {snap.TotalCsFiles}.");

            var staleNotGetter = Debt
                .Where(d => !snap.Getters.ContainsKey(d.Name))
                .Select(d => $"{d.Name} (no longer a public Get* on {UserSettingsServiceRelative})")
                .ToList();

            var staleNowRead = Debt
                .Where(d => snap.ReadersByGetter.TryGetValue(d.Name, out var sites) && sites.Count > 0)
                .Select(d => $"{d.Name} (now read at {string.Join(", ", snap.ReadersByGetter[d.Name])})")
                .ToList();

            var blankReasons = Debt
                .Where(d => string.IsNullOrWhiteSpace(d.Reason))
                .Select(d => d.Name)
                .ToList();

            Assert.True(
                staleNotGetter.Count == 0 && staleNowRead.Count == 0 && blankReasons.Count == 0,
                "INV-1 SettingsReaderCensusTests (b) failed.\n" +
                (staleNotGetter.Count > 0
                    ? "Stale Debt row(s) not declared as public Get* on UserSettingsService (remove from Debt): " + string.Join(", ", staleNotGetter) + "\n"
                    : "") +
                (staleNowRead.Count > 0
                    ? "Stale Debt row(s) that now have product reader(s) (remove from Debt): " + string.Join("; ", staleNowRead) + "\n"
                    : "") +
                (blankReasons.Count > 0
                    ? "Debt row(s) with blank reason: " + string.Join(", ", blankReasons)
                    : ""));
        }

        [Fact]
        public void Debt_List_Has_No_Duplicates()
        {
            var duplicates = Debt
                .GroupBy(d => d.Name, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => $"{g.Key} (x{g.Count()})")
                .ToList();

            Assert.True(
                duplicates.Count == 0,
                "INV-1 SettingsReaderCensusTests (c) failed: duplicate Debt row(s): " + string.Join(", ", duplicates));
        }
    }
}
