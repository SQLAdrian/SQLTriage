/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT (K19, finding W3-10; Adrian 2026-12-01 08:26, meta
/// reader to reach us names the SAME address, <c>adrian@sqldba.org</c>. Every <c>mailto:</c> link in every shipped
/// text file carries it, and SECURITY.md, SUPPORT.md and CODE_OF_CONDUCT.md name it.
///
/// <para><b>TRIPWIRE, not a guarantee.</b> <see cref="Every_mailto_in_a_shipped_file_is_the_one_address"/> scans the
/// CHARACTERS of the files under the repo root (the folders and extensions listed below; Tests, build output and
/// dot-folders are skipped). An address that is assembled at run time, or shown as plain text with no
/// <c>mailto:</c>, is outside it. A bare <c>mailto:</c> with no address after it (the scheme allow-list comment in
/// Data/Services/SafeMarkdown.cs) names nobody and is not a link.</para>
/// </summary>
public class PublicDocsSecurityContactTests
{
    internal const string TheAddress = "adrian@sqldba.org";

    private static readonly Regex Mailto = new(@"mailto:([A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+[A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".razor", ".cs", ".cshtml", ".html", ".htm", ".md", ".js", ".css", ".json", ".xaml", ".xml", ".txt", ".yml", ".yaml",
        ".ps1", ".sql", ".iss", ".csproj", ".config", ".resx",
    };

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Tests", "bin", "obj", "node_modules", "output", "publish", "artifacts", "TestResults",
    };

    private readonly ITestOutputHelper _out;

    public PublicDocsSecurityContactTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void SecurityAndSupportDocs_ListMaintainerSecurityEmail()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var security = File.ReadAllText(Path.Combine(root, "SECURITY.md"));
        var support = File.ReadAllText(Path.Combine(root, "SUPPORT.md"));

        Assert.Contains(TheAddress, security, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Contact the maintainers directly through GitHub", security, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(TheAddress, support, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>W3-10: the code of conduct told a reader to contact "the project maintainers" and gave no address.
    /// Red at 1e948d59.</summary>
    [Fact]
    public void The_code_of_conduct_names_the_address_to_report_to()
    {
        var conduct = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "CODE_OF_CONDUCT.md"));
        Assert.Contains("mailto:" + TheAddress, conduct, StringComparison.OrdinalIgnoreCase);
    }

    internal static IEnumerable<string> ShippedTextFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(folder))
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith(".", StringComparison.Ordinal) || SkippedFolders.Contains(name)) continue;
                pending.Push(sub);
            }
            foreach (var file in Directory.EnumerateFiles(folder))
                if (TextExtensions.Contains(Path.GetExtension(file)) && new FileInfo(file).Length < 8 * 1024 * 1024)
                    yield return file;
        }
    }

    internal static IEnumerable<(int Line, string Address)> MailtoLinks(string text)
    {
        var line = 1;
        var at = 0;
        foreach (Match m in Mailto.Matches(text))
        {
            for (; at < m.Index; at++) if (text[at] == '\n') line++;
            yield return (line, m.Groups[1].Value);
        }
    }

    /// <summary>TRIPWIRE (see the class comment). Red at 1e948d59 on the four upsell links to adrian@sqltriage.com:
    /// Pages/AdvancedReporting.razor (two) and Pages/Portal/ExportPack.razor (two).</summary>
    [Fact]
    public void Every_mailto_in_a_shipped_file_is_the_one_address()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var links = new List<(string File, int Line, string Address)>();
        var files = 0;
        foreach (var file in ShippedTextFiles(root))
        {
            files++;
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach (var (line, address) in MailtoLinks(File.ReadAllText(file)))
                links.Add((relative, line, address));
        }

        foreach (var link in links.OrderBy(l => l.File, StringComparer.Ordinal).ThenBy(l => l.Line))
            _out.WriteLine($"{link.File}:{link.Line} mailto:{link.Address}");
        _out.WriteLine($"{files} shipped text files read, {links.Count} mailto link(s)");

        // Liveness: the walk reaches the pages, the docs and the desktop shell.
        Assert.True(files > 200, $"liveness: only {files} shipped text files were found under {root}");
        Assert.Contains(links, l => l.File == "SECURITY.md");
        Assert.Contains(links, l => l.File == "Pages/Guide.razor");
        Assert.Contains(links, l => l.File == "MainWindow.xaml.cs");

        var wrong = links.Where(l => !string.Equals(l.Address, TheAddress, StringComparison.OrdinalIgnoreCase))
            .OrderBy(l => l.File, StringComparer.Ordinal).ThenBy(l => l.Line)
            .Select(l => $"{l.File}:{l.Line} mailto:{l.Address}").ToList();
        Assert.True(wrong.Count == 0,
            "every mailto in a shipped file is " + TheAddress + " (K19, W3-10); these are not:\n" + string.Join("\n", wrong));
    }

    [Fact]
    public void Control_the_scanner_reads_an_address_and_skips_a_bare_scheme()
    {
        var found = MailtoLinks("a\n<a href=\"mailto:Someone@Example.com?subject=x\">\n// the mailto: prefix is safe\n[x](mailto:adrian@sqldba.org).").ToList();
        Assert.Equal(new[] { (2, "Someone@Example.com"), (4, "adrian@sqldba.org") }, found.ToArray());
    }
}
