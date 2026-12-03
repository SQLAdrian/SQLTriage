/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Text.RegularExpressions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane boot-splash-real-progress, S-INV-4: the start screen in <c>wwwroot/index.html</c> (the <c>.terminal-boot</c>
/// block, shown from BlazorWebView creation until Blazor's first render) says only what is true. It paints before the
/// .NET runtime exists, so it cannot ask the app anything: no line may claim a step completed, and the version it shows
/// is hard-coded, so its major.minor is pinned here to <c>Config/version.json</c>.
///
/// <para>A TRIPWIRE, not a guarantee (CLAUDE.md generation rule 2(b)): both tests match CHARACTERS in the two files,
/// not a parsed document. A version written another way, or a claim worded without "[OK]", passes them.</para>
/// </summary>
public sealed class StartScreenHonestyTests
{
    private static string Root() => RawPassedScan.RepoRoot().FullName;

    private static string StartScreen()
    {
        var html = File.ReadAllText(Path.Combine(Root(), "wwwroot", "index.html"));
        var m = Regex.Match(html, "<div class=\"terminal-boot\">(.*?)</div>\\s*</div>", RegexOptions.Singleline);
        Assert.True(m.Success, "wwwroot/index.html has no <div class=\"terminal-boot\"> start screen inside #app: re-anchor this guard.");
        return m.Groups[1].Value;
    }

    [Fact]
    public void TheStartScreenVersionMatchesVersionJsonMajorMinor()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(), "Config", "version.json")));
        var version = doc.RootElement.GetProperty("version").GetString() ?? "";
        var parts = version.Split('.');
        Assert.True(parts.Length >= 2, $"Config/version.json version '{version}' has no major.minor.");
        var want = parts[0] + "." + parts[1];

        var shown = Regex.Matches(StartScreen(), @"\bv(\d+\.\d+)").Select(x => x.Groups[1].Value).ToList();
        Assert.True(shown.Count > 0, "The start screen shows no version (v<major>.<minor>): re-anchor this guard.");
        Assert.All(shown, v => Assert.True(v == want,
            $"The start screen shows v{v}; Config/version.json is {version}. Set the start screen in wwwroot/index.html to v{want}."));
    }

    [Fact]
    public void TheStartScreenClaimsNoStepItHasNotDone()
    {
        var screen = StartScreen();
        foreach (var claim in new[] { "[OK]", "term-ok", "Ready" })
            Assert.False(screen.Contains(claim, StringComparison.OrdinalIgnoreCase),
                $"The start screen contains '{claim}'. It paints before the app has done anything, so it may not claim a step completed.");
    }
}
