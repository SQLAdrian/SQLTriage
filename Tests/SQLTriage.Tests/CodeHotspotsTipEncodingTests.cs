/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// I1 (lane bundle-code-hotspots-and-plan-viewer): the Code Hotspots treemap tooltip is markup by design
/// (<c>wwwroot/scripts/codeHotspots.js</c> showTip sets innerHTML), so the C# producer must HTML-encode every data
/// string in it: database name, object name and kind, statement snippet. These facts call the three builders on
/// <c>Pages/CodeHotspots.razor</c> (<c>DatabaseTip</c>, <c>ObjectTip</c>, <c>StatementTip</c>).
/// <para>
/// The builders are reached through ONE reflection helper (<see cref="Tip"/>), which fails the test when a builder is
/// missing, so this class compiles against a product that lacks them (the red-first step runs it on the base).
/// </para>
/// <para>
/// <see cref="Every_tip_in_BuildNodes_calls_one_of_the_three_builders"/> is a TRIPWIRE, not a guarantee: it reads the
/// characters of the page, because the C#-to-interop route is seen by neither half of <see cref="MarkupSinkCensusTests"/>.
/// </para>
/// </summary>
public sealed class CodeHotspotsTipEncodingTests
{
    private const string PageTypeName = "SQLTriage.Pages.CodeHotspots";
    private const string Hostile = "<img src=x onerror=alert(1)>";
    private const string HostileEncoded = "&lt;img src=x onerror=alert(1)&gt;";
    private const string Quotes = "a\"b'c&d";
    private const string QuotesEncoded = "a&quot;b&#39;c&amp;d";

    private static string Tip(string member, object row)
    {
        var page = typeof(CodeHotspotsService).Assembly.GetType(PageTypeName);
        if (page is null) Assert.Fail($"{PageTypeName} not found");
        var method = page!.GetMethod(member, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                                     null, new[] { row.GetType() }, null);
        if (method is null) Assert.Fail($"{member} not found");
        return (string)method!.Invoke(null, new[] { row })!;
    }

    // Numbers chosen so no culture adds a group or decimal separator: FormatMs(500) is "500 ms", FormatMs(250) "250 ms".
    private static CodeHotspotsService.DbRow Db(string name) =>
        new() { Name = name, Objects = 3, Execs = 12, TotalCpuMs = 500, AvgCpuMs = 250, Reads = 7, Writes = 2 };

    private static CodeHotspotsService.ObjRow Obj(string name, string kind) =>
        new() { Name = name, Kind = kind, Statements = 4, Execs = 12, TotalCpuMs = 500, AvgCpuMs = 250, Reads = 7, Writes = 2 };

    private static CodeHotspotsService.StatementRow Stmt(string snippet) =>
        new() { Name = "stmt 1", Snippet = snippet, Execs = 12, TotalCpuMs = 500, AvgCpuMs = 250, Reads = 7, Writes = 2 };

    [Fact]
    public void DatabaseTip_encodes_the_database_name()
    {
        var tip = Tip("DatabaseTip", Db(Hostile));
        Assert.Contains(HostileEncoded, tip, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", tip, StringComparison.Ordinal);

        Assert.Contains(QuotesEncoded, Tip("DatabaseTip", Db(Quotes)), StringComparison.Ordinal);
        Assert.Contains("<b>Caf&#233;</b>", Tip("DatabaseTip", Db("Café")), StringComparison.Ordinal);
    }

    [Fact]
    public void ObjectTip_encodes_the_object_name_and_kind()
    {
        var tip = Tip("ObjectTip", Obj(Hostile, Hostile));
        Assert.Equal(2, CountOf(tip, HostileEncoded));
        Assert.DoesNotContain("<img", tip, StringComparison.Ordinal);

        Assert.Equal(2, CountOf(Tip("ObjectTip", Obj(Quotes, Quotes)), QuotesEncoded));
    }

    [Fact]
    public void StatementTip_encodes_the_snippet()
    {
        var tip = Tip("StatementTip", Stmt(Hostile));
        Assert.Contains(HostileEncoded, tip, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", tip, StringComparison.Ordinal);

        Assert.Contains(QuotesEncoded, Tip("StatementTip", Stmt(Quotes)), StringComparison.Ordinal);
    }

    [Fact]
    public void Ascii_names_give_the_same_tooltip_as_before_character_for_character()
    {
        const string name = "ab_c.1 X";
        Assert.Equal("<b>ab_c.1 X</b><br/>Objects: 3<br/>Execs: 12<br/>CPU: 500 ms<br/>Reads: 7<br/>Writes: 2",
                     Tip("DatabaseTip", Db(name)));
        Assert.Equal("<b>ab_c.1 X</b><br/><i>StoredProc</i><br/>Statements: 4<br/>Execs: 12<br/>CPU: 500 ms<br/>Avg: 250 ms/exec",
                     Tip("ObjectTip", Obj(name, "StoredProc")));
        Assert.Equal("<pre style='margin:0;font-size:10px;max-width:280px;white-space:pre-wrap'>SELECT a_1.x FROM t</pre>"
                     + "<br/>CPU: 500 ms<br/>Avg: 250 ms/exec<br/>Reads: 7",
                     Tip("StatementTip", Stmt("SELECT a_1.x FROM t")));
    }

    /// <summary>
    /// TRIPWIRE (reads characters, not structure): every <c>tip =</c> in <c>BuildNodes</c> must be exactly a call to one
    /// of the three builders, so a fourth raw interpolated tooltip goes red here.
    /// </summary>
    [Fact]
    public void Every_tip_in_BuildNodes_calls_one_of_the_three_builders()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "CodeHotspots.razor");
        var src = File.ReadAllText(path);
        int at = src.IndexOf("object[] BuildNodes()", StringComparison.Ordinal);
        Assert.True(at >= 0, "BuildNodes() not found in Pages/CodeHotspots.razor");
        int open = src.IndexOf('{', at);
        int depth = 0, end = -1;
        for (int i = open; i < src.Length; i++)
        {
            if (src[i] == '{') depth++;
            else if (src[i] == '}' && --depth == 0) { end = i; break; }
        }
        Assert.True(open >= 0 && end > open, "BuildNodes() body not closed");
        var body = src.Substring(open, end - open + 1);

        var tips = Regex.Matches(body, @"(?m)^\s*tip\s*=\s*(?<rhs>.*?)\s*,?\s*$")
                        .Select(m => m.Groups["rhs"].Value).ToList();
        Assert.True(tips.Count >= 3, $"expected at least 3 `tip =` assignments in BuildNodes, found {tips.Count}");
        var raw = tips.Where(r => !Regex.IsMatch(r, @"^(DatabaseTip|ObjectTip|StatementTip)\(\w+\)$")).ToList();
        Assert.True(raw.Count == 0,
            "every `tip =` in BuildNodes must call DatabaseTip, ObjectTip or StatementTip (they HTML-encode the data); raw:\n  "
            + string.Join("\n  ", raw));
    }

    private static int CountOf(string haystack, string needle)
    {
        int n = 0;
        for (int i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
