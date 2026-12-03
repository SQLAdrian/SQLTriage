/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE RULE: the "why" of every product census marker (every type derived from
/// <see cref="CensusSiteMarkAttribute"/>: today <see cref="SpConfigureSiteAttribute"/>,
/// <see cref="ReadsAssessmentStatusAttribute"/> and <see cref="ReadsBuildStatusAttribute"/>) ships in the client DLL as an attribute blob wherever its site compiles,
/// so it is plain prose for a DBA: no file path or route, no lane, brief, critic, round or build-window word, no
/// brief or critic item code (R6, W9, I1, B3-C13 and the like), no date. Provenance belongs in a <c>//</c> comment
/// above the mark.
///
/// <para>The markers and their whys are enumerated from STRUCTURE (the product assembly's types by base type, then
/// <see cref="CensusMarkers"/> over custom attribute data). ⚠ The token check itself is a CHARACTER TRIPWIRE, not the
/// guarantee (CLAUDE.md generation rule 2(b)): a regex over prose catches the shapes listed here and nothing else, and
/// a reviewer is still the guard. Client names are commercial and never enter this repo, so they are not checked here.
/// The gated-route needles in the community DLL (attribute blobs included) are checked by
/// <see cref="CommunityAssemblyGatedNeedleCensusTests"/>, mirroring scripts/verify-community-build.ps1.</para>
/// </summary>
public sealed class CensusMarkerWhyTextTests
{
    private readonly ITestOutputHelper _out;

    public CensusMarkerWhyTextTests(ITestOutputHelper output) => _out = output;

    private static readonly (string What, Regex Pattern)[] Forbidden =
    {
        ("a drive path", new Regex(@"[A-Za-z]:[\\/]", RegexOptions.CultureInvariant)),
        ("a file name", new Regex(@"\b[\w.-]+\.(?:cs|razor|cshtml|json|md|ps1|psm1|sh|py|sql|txt|csproj|props|targets|xml|ya?ml)\b", RegexOptions.CultureInvariant)),
        ("a rooted path or route", new Regex(@"(?:^|[\s(])/[A-Za-z][\w-]*", RegexOptions.CultureInvariant)),
        ("a folder path", new Regex(@"\w+[\\/]\w+[\\/]", RegexOptions.CultureInvariant)),
        ("an item code", new Regex(@"\b[A-Z]{1,2}\d+[a-z]?(?:-[A-Z]{1,2}\d+)*\b", RegexOptions.CultureInvariant)),
        ("a process word", new Regex(@"\b(?:lane|brief|critic|fix round|build window|gate [A-Z]?\d+)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)),
        ("a date", new Regex(@"\b(?:19|20)\d\d-\d\d\b", RegexOptions.CultureInvariant)),
    };

    [Fact]
    public void Every_product_marker_why_is_plain_prose_Tripwire()
    {
        var product = typeof(CensusSiteMarkAttribute).Assembly;
        var markers = CensusMarkers.DerivedTypeNames(product, typeof(CensusSiteMarkAttribute).FullName!);
        foreach (var m in markers) _out.WriteLine("MARKER TYPE " + m);
        Assert.Contains(typeof(SpConfigureSiteAttribute).FullName!, markers);
        Assert.Contains(typeof(ReadsAssessmentStatusAttribute).FullName!, markers);
        Assert.Contains(typeof(ReadsBuildStatusAttribute).FullName!, markers);   // lane patch-currency: BuildStatusReadCensusTests

        var whys = new List<(string Site, string Why)>();
        foreach (var marker in markers)
            foreach (var (site, data) in CensusMarkers.Find(product, marker))
                foreach (var why in CensusMarkers.StringArgs(data))
                    whys.Add((CensusMarkers.Describe(site), why));
        Assert.NotEmpty(whys);   // liveness: the walk read marks, so a clean result means something

        var offenders = new List<string>();
        foreach (var (site, why) in whys)
        {
            if (string.IsNullOrWhiteSpace(why)) offenders.Add($"{site}: empty why");
            foreach (var (what, pattern) in Forbidden)
            {
                var hit = pattern.Match(why);
                if (hit.Success) offenders.Add($"{site}: {what} '{hit.Value.Trim()}' in \"{why}\"");
            }
        }

        Assert.True(offenders.Count == 0,
            "a census marker's why ships in the client DLL and must be plain prose; move the provenance to a // comment "
            + "above the mark:\n  " + string.Join("\n  ", offenders));
    }

    [Theory]
    [InlineData("corpus-only admit filter 1 of 3 on AssessmentResult (R6)")]
    [InlineData("moved unchanged into the guard (critic B3-C13)")]
    [InlineData("written by lane sp-configure-partial-name-class")]
    [InlineData("the /config-diff clean sentence")]
    [InlineData("see Data/Services/CleanClaimGuard.cs")]
    [InlineData("measured 2026-10-08")]
    public void The_tripwire_flags_each_forbidden_shape(string why) =>
        Assert.Contains(Forbidden, f => f.Pattern.IsMatch(why));

    [Theory]
    [InlineData("blocks \\bsp_configure\\b whatever the name")]
    [InlineData("CouldResolveTo max server memory (MB)")]
    [InlineData("the built-ins; part 2 pins every seeded ConfigName canonical")]
    [InlineData("serialiser: writes the stored token to the VA CSV")]
    public void The_tripwire_passes_plain_prose(string why) =>
        Assert.DoesNotContain(Forbidden, f => f.Pattern.IsMatch(why));
}
