/* In the name of God, the Merciful, the Compassionate */

// ── lane build-speed-wpf-tmp-assembly-and-sbom (2026-10-16): I3, no app XAML declares an unused clr-namespace ──
//
// Invariant: no XAML file in the app declares an xmlns prefix bound to a `clr-namespace:` URI that it never uses.
// Why it matters: a clr-namespace mapping that points at the app's own assembly makes WPF's markup compiler run
// GenerateTemporaryTargetAssembly, a second whole-app compile, on every C# change. MainWindow.xaml carried an
// unused `xmlns:local="clr-namespace:SQLTriage"` until this lane; lane build-project-split-measure (2026-10-16)
// measured the cost.
//
// Enumeration: the SDK's UseWPF globs **/*.xaml from the project folder (the csproj names no Page or
// ApplicationDefinition items), so this walks the FILE SYSTEM from RawPassedScan.RepoRoot(), skipping bin, obj,
// Tests, node_modules and dot-folders (the SDK's default item excludes skip bin/obj and dot-folders; Tests holds
// other projects). No git at test runtime. The set must contain App.xaml and MainWindow.xaml, so a broken
// enumerator goes red rather than passing over nothing.
//
// Use detection, two parts:
//  (1) STRUCTURE: each file is parsed with XDocument; a prefix is used when an element or attribute inside the
//      declaring element's subtree is in that namespace.
//  (2) TRIPWIRE, not a guarantee: `prefix:` appearing inside an attribute value or text node of that subtree
//      (markup extensions such as {x:Type local:Foo} are plain strings to an XML parser). This part scans
//      CHARACTERS, so it can be fooled (a prefix-like string in ordinary text counts as a use). It can only make
//      the census more lenient, never raise a false red.
// Known limit: two prefixes bound to the SAME clr-namespace URI count each other's structural uses.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace SQLTriage.Tests;

public sealed class XamlUnusedClrNamespaceCensusTests
{
    private static readonly HashSet<string> SkippedDirs =
        new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "Tests", "node_modules" };

    internal static List<string> AppXamlFiles(DirectoryInfo root)
    {
        var found = new List<string>();
        var stack = new Stack<DirectoryInfo>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var f in dir.EnumerateFiles("*.xaml"))
                found.Add(Path.GetRelativePath(root.FullName, f.FullName).Replace('\\', '/'));
            foreach (var sub in dir.EnumerateDirectories())
            {
                if (sub.Name.StartsWith(".", StringComparison.Ordinal) || SkippedDirs.Contains(sub.Name))
                    continue;
                if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                stack.Push(sub);
            }
        }
        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }

    /// <summary>Returns "prefix=uri" for every clr-namespace prefix declared in the XAML and never used.</summary>
    internal static List<string> UnusedClrPrefixes(string xaml)
    {
        var doc = XDocument.Parse(xaml);
        var unused = new List<string>();
        foreach (var decl in doc.Descendants().SelectMany(e => e.Attributes().Select(a => (Owner: e, Attr: a))))
        {
            if (!decl.Attr.IsNamespaceDeclaration || decl.Attr.Name.Namespace != XNamespace.Xmlns)
                continue;
            if (!decl.Attr.Value.StartsWith("clr-namespace:", StringComparison.Ordinal))
                continue;

            var prefix = decl.Attr.Name.LocalName;
            XNamespace ns = decl.Attr.Value;
            var scope = decl.Owner.DescendantsAndSelf().ToList();

            // (1) structural
            bool used = scope.Any(e => e.Name.Namespace == ns ||
                                       e.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name.Namespace == ns));

            // (2) character tripwire: `prefix:` inside attribute values and text (markup extensions)
            if (!used)
            {
                var token = new Regex(@"(?<![\w.:])" + Regex.Escape(prefix) + ":", RegexOptions.CultureInvariant);
                used = scope.Any(e =>
                    e.Attributes().Any(a => !a.IsNamespaceDeclaration && token.IsMatch(a.Value)) ||
                    e.Nodes().OfType<XText>().Any(t => token.IsMatch(t.Value)));
            }

            if (!used)
                unused.Add(prefix + "=" + decl.Attr.Value);
        }
        return unused;
    }

    [Fact]
    public void No_app_xaml_declares_an_unused_clr_namespace_prefix()
    {
        var root = RawPassedScan.RepoRoot();
        var files = AppXamlFiles(root);

        Assert.True(files.Count >= 2, "Expected at least 2 app XAML files, found " + files.Count + ": " + string.Join(", ", files));
        Assert.Contains("App.xaml", files);
        Assert.Contains("MainWindow.xaml", files);

        var offenders = new List<string>();
        foreach (var rel in files)
        {
            var text = File.ReadAllText(Path.Combine(root.FullName, rel));
            offenders.AddRange(UnusedClrPrefixes(text).Select(u => rel + ": xmlns:" + u));
        }

        Assert.True(offenders.Count == 0,
            "Unused clr-namespace xmlns declarations (each makes WPF compile a temporary copy of the whole app on " +
            "every C# change; delete the declaration):\n  " + string.Join("\n  ", offenders));
    }

    [Theory]
    [InlineData("<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:local='clr-namespace:SQLTriage'><Grid/></Window>", true)]
    [InlineData("<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:local='clr-namespace:SQLTriage'><local:Foo/></Window>", false)]
    [InlineData("<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:local='clr-namespace:SQLTriage' local:Foo.Bar='1'><Grid/></Window>", false)]
    [InlineData("<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' xmlns:local='clr-namespace:SQLTriage'><Grid Tag='{x:Type local:Foo}'/></Window>", false)]
    [InlineData("<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'><Grid x:Name='a'/></Window>", false)]
    public void Detector_flags_only_unused_clr_prefixes(string xaml, bool expectUnused)
    {
        Assert.Equal(expectUnused, UnusedClrPrefixes(xaml).Count > 0);
    }
}
