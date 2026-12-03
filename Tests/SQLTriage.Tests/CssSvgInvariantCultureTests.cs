/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// BEHAVIOUR of the one CSS and SVG number formatter, <see cref="CssSvgNum.F"/> (K2, lane antigravity-waves-1-7-land,
/// ruling R3: a number a machine reads is written with the invariant culture). The census that proves the pages CALL
/// it is <see cref="CssSvgInvariantCultureTests"/>; this class proves what it writes, and that the four Live* shape
/// builders have no formatter of their own any more.
/// </summary>
public sealed class CssSvgNumTests
{
    private static void Under(string cultureName, Action body)
    {
        var culture = CultureInfo.CurrentCulture;
        var ui = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
            body();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = ui;
        }
    }

    /// <summary>The brief's shape rows: six cultures (a decimal comma, a narrow no-break space as the group separator,
    /// U+2212 as the minus sign) by seven values. Red at 1e948d59 on -0.001 ("-0"), NaN and +Infinity.</summary>
    [Theory]
    [InlineData("de-DE")]
    [InlineData("af-ZA")]
    [InlineData("en-NZ")]
    [InlineData("fr-FR")]
    [InlineData("sv-SE")]
    [InlineData("nb-NO")]
    public void F_writes_the_same_ascii_text_in_every_culture(string cultureName) => Under(cultureName, () =>
    {
        CssSvgNum.F(3.5).Should().Be("3.5");
        CssSvgNum.F(-0.25).Should().Be("-0.25");
        CssSvgNum.F(1234.5).Should().Be("1234.5");
        CssSvgNum.F(-5).Should().Be("-5");
        CssSvgNum.F(-0.001).Should().Be("0");
        CssSvgNum.F(double.NaN).Should().Be("0");
        CssSvgNum.F(double.PositiveInfinity).Should().Be("0");
        CssSvgNum.F(double.NegativeInfinity).Should().Be("0");
        foreach (var c in CssSvgNum.F(-1234.5) + CssSvgNum.F(-0.25, "F1") + CssSvgNum.F(1234567.891, "0.#"))
            (c == '-' || c == '.' || (c >= '0' && c <= '9')).Should().BeTrue($"'{c}' (U+{(int)c:X4}) is not an ASCII digit, dot or minus");
    });

    [Fact]
    public void F_rounds_to_the_decimals_of_its_format_and_never_writes_a_negative_zero()
    {
        CssSvgNum.F(42.75).Should().Be("42.75");
        CssSvgNum.F(12.34, "F1").Should().Be("12.3");
        CssSvgNum.F(33.3333, "F2").Should().Be("33.33");
        CssSvgNum.F(-0.004).Should().Be("0");
        CssSvgNum.F(-0.004, "F2").Should().Be("0.00");
        CssSvgNum.F(-0.04, "F1").Should().Be("0.0");
        CssSvgNum.F(-0.4, "0").Should().Be("0");
        CssSvgNum.F(-0.0).Should().Be("0");
        CssSvgNum.F(-0.006).Should().Be("-0.01");
        // To even, as Math.Round(v, 2) did in the four Live* copies this replaced: their bytes are unchanged.
        CssSvgNum.F(0.125).Should().Be("0.12");
        CssSvgNum.F(0.375).Should().Be("0.38");
        CssSvgNum.F(2.5, "0").Should().Be("2");
    }

    /// <summary>
    /// THE FOLD (K2, S3-16). LiveBubbleLayout, LiveCardText, LiveLaneGeometry and LiveSessionHistory each held a
    /// private <c>F(double)</c>; every coordinate they write now leaves through <see cref="CssSvgNum.F"/>. STRUCTURE
    /// (reflection over the compiled types): none of them declares a method named F. Red at 1e948d59: all four did.
    /// </summary>
    [Fact]
    public void The_live_shape_builders_have_no_formatter_of_their_own()
    {
        var withOwn = new[] { typeof(LiveBubbleLayout), typeof(LiveCardText), typeof(LiveLaneGeometry), typeof(LiveSessionHistory) }
            .Where(t => t.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Any(m => m.Name == "F"))
            .Select(t => t.Name).ToList();
        withOwn.Should().BeEmpty("a private F(double) is a second copy of CssSvgNum.F: fold it into the shared one");
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("af-ZA")]
    public void Sparkline_and_BlockingTreeViewer_emit_dot_decimals_under_decimal_comma_cultures(string cultureName) => Under(cultureName, () =>
    {
        BlockingTreeViewer.FormatMs(1500).Should().Be("1.5s");

        var segments = Sparkline.BuildSegments(new List<double?> { 10.25, 25.5, null, 40.75, 55.1 }, 80, 18);
        segments.Should().NotBeEmpty();
        foreach (var seg in segments.Where(s => !s.IsSinglePoint))
        {
            var pairs = seg.Points.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            pairs.Length.Should().BeGreaterThanOrEqualTo(2);
            foreach (var pair in pairs)
            {
                var coords = pair.Split(',');
                coords.Length.Should().Be(2, $"SVG polyline pair '{pair}' must have one comma separator under {cultureName}");
                double.TryParse(coords[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _).Should().BeTrue();
                double.TryParse(coords[1], NumberStyles.Float, CultureInfo.InvariantCulture, out _).Should().BeTrue();
            }
        }
    });
}

/// <summary>
/// INVARIANT (K2, lane antigravity-waves-1-7-land; ruling R3): every number in a <c>style</c> attribute or an SVG
/// numeric attribute goes through <see cref="CssSvgNum.F"/> (or is written with the invariant culture), so a
/// decimal-comma culture can never emit <c>width:42,5%</c>.
///
/// <para><b>HOW THE SET IS FOUND: FROM SYNTAX TREES, with no pinned count and no file list.</b>
/// <see cref="StyleSvgNumberCensus"/> parses the C# the Razor generator wrote for every page (through
/// <see cref="PageCsvCellCensusTests.ProductSources"/>; no <c>.razor</c> text is read) and every product <c>.cs</c>
/// file. A SITE is a generated <c>AddAttribute(n, "name", value)</c> call whose value has a part that is not a string
/// literal. For <c>style</c> and the closed SVG list (<see cref="StyleSvgNumberCensus.SvgNumeric"/>) every such part
/// must be TEXT (a string or bool by its declared type), a <c>CssSvgNum.F</c> call, or a call that passes the
/// invariant culture; a part that is an integer, a real number, a date, a culture-formatted <c>ToString</c>, or that
/// the census cannot type, is reported. For <c>value</c>, <c>min</c>, <c>max</c>, <c>step</c> and <c>data-*</c>
/// (the number and range inputs, and numbers a script reads) only a part that is positively a real number, a date
/// or a culture-formatted call is reported; a bound input goes through Blazor's own BindConverter, which parses back
/// what it formats, and is accepted.</para>
///
/// <para><b>RULE (c), THE BUILDERS.</b> A product method that returns a string and is called from a style or SVG
/// value is a builder of that string: every interpolation hole, every operand of a string concatenation and every
/// <c>string.Format</c> in it that is a real number, a date or culture-formatted is reported
/// (<see cref="StyleSvgNumberCensus.Builders"/>). A builder whose string reaches the attribute through a PROPERTY
/// (no call the census can follow) is pinned by name in <see cref="PinnedBuilders"/>; the census asserts each pinned
/// member is still declared.</para>
///
/// <para><b>WHAT IT CANNOT SEE, stated plainly.</b> It reads SYNTAX, it does not bind symbols. A type is taken from
/// the declaration the name resolves to BY NAME (a local, a parameter, a member of the same class; for <c>a.B</c>,
/// every product property, field or record parameter named B, and only when they all agree). So a string property
/// is trusted (what filled it is rule (c) or a pinned builder), a member of a framework type is "cannot type" and
/// is reported in a style or SVG attribute (the safe direction), and a number that reaches an attribute through a
/// <c>@attributes</c> dictionary is not seen at all.</para>
///
/// <para><b>RED UNTIL STAGE A2.</b> The page sites are fixed by stage A2 (finding W2-04 and its twins), so the two
/// census facts below are RED at the A1 tip on exactly those sites; each exemption added later is keyed
/// (file, member, attribute, part text), never an ordinal.</para>
/// </summary>
public sealed class CssSvgInvariantCultureTests
{
    private readonly ITestOutputHelper _out;

    public CssSvgInvariantCultureTests(ITestOutputHelper output) => _out = output;

    /// <summary>Reviewed exceptions, keyed <c>file::member::attribute::part text</c> (<see cref="StyleSvgNumberCensus.Finding.Key"/>)
    /// with the reason. A1-G04 (stage A2 wave 1): the rows below are the "cannot type" sites that are a string-typed record
    /// member or a colour string; every other site the census reports is a stage A2 site.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Exempt = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Components/Layout/NavMenu.razor::BuildRenderTree::style::dot"] =
            "colour string: one of the CSS var(--...) names the switch on the server status picks",
        ["Components/Shared/LiveBubbles.razor::BuildRenderTree::x1::g.X1"] =
            "string-typed record member: LiveBubbleLine.X1 is declared string (Components/Shared/LiveBubbleLayout.cs)",
        ["Components/Shared/LiveBubbles.razor::BuildRenderTree::x2::g.X2"] =
            "string-typed record member: LiveBubbleLine.X2 is declared string (Components/Shared/LiveBubbleLayout.cs)",
        ["Components/Shared/LiveBubbles.razor::BuildRenderTree::y1::g.Y1"] =
            "string-typed record member: LiveBubbleLine.Y1 is declared string (Components/Shared/LiveBubbleLayout.cs)",
        ["Components/Shared/LiveBubbles.razor::BuildRenderTree::y2::g.Y2"] =
            "string-typed record member: LiveBubbleLine.Y2 is declared string (Components/Shared/LiveBubbleLayout.cs)",
        ["Components/Shared/LiveBubbles.razor::BuildRenderTree::x::t.X"] =
            "string-typed record member: LiveBubbleText.X is declared string (Components/Shared/LiveBubbleLayout.cs)",
        ["Components/Shared/LiveBubbles.razor::BuildRenderTree::y::t.Y"] =
            "string-typed record member: LiveBubbleText.Y is declared string (Components/Shared/LiveBubbleLayout.cs)",
        ["Components/Shared/LiveBubbles.razor::BuildRenderTree::x1::l.X1"] =
            "string-typed record member: LiveBubbleLine.X1 is declared string (Components/Shared/LiveBubbleLayout.cs)",
        ["Components/Shared/LiveBubbles.razor::BuildRenderTree::x2::l.X2"] =
            "string-typed record member: LiveBubbleLine.X2 is declared string (Components/Shared/LiveBubbleLayout.cs)",
        ["Components/Shared/LiveBubbles.razor::BuildRenderTree::y1::l.Y1"] =
            "string-typed record member: LiveBubbleLine.Y1 is declared string (Components/Shared/LiveBubbleLayout.cs)",
        ["Components/Shared/LiveBubbles.razor::BuildRenderTree::y2::l.Y2"] =
            "string-typed record member: LiveBubbleLine.Y2 is declared string (Components/Shared/LiveBubbleLayout.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::x1::g.X1"] =
            "string-typed record member: LiveLaneLine.X1 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::x2::g.X2"] =
            "string-typed record member: LiveLaneLine.X2 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::y1::g.Y1"] =
            "string-typed record member: LiveLaneLine.Y1 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::y2::g.Y2"] =
            "string-typed record member: LiveLaneLine.Y2 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::height::b.Height"] =
            "string-typed record member: LiveLaneBox.Height is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::width::b.Width"] =
            "string-typed record member: LiveLaneBox.Width is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::x::b.X"] =
            "string-typed record member: LiveLaneBox.X is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::y::b.Y"] =
            "string-typed record member: LiveLaneBox.Y is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::points::a.Points"] =
            "string-typed record member: LiveLanePolygon.Points is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::points::l.Points"] =
            "string-typed record member: LiveLanePolyline.Points is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::x1::core.X1"] =
            "string-typed record member: LiveLaneLine.X1 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::x2::core.X2"] =
            "string-typed record member: LiveLaneLine.X2 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::y1::core.Y1"] =
            "string-typed record member: LiveLaneLine.Y1 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::y2::core.Y2"] =
            "string-typed record member: LiveLaneLine.Y2 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::x1::wc.X1"] =
            "string-typed record member: LiveLaneLine.X1 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::x2::wc.X2"] =
            "string-typed record member: LiveLaneLine.X2 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::y1::wc.Y1"] =
            "string-typed record member: LiveLaneLine.Y1 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::y2::wc.Y2"] =
            "string-typed record member: LiveLaneLine.Y2 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::x1::cc.X1"] =
            "string-typed record member: LiveLaneLine.X1 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::x2::cc.X2"] =
            "string-typed record member: LiveLaneLine.X2 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::y1::cc.Y1"] =
            "string-typed record member: LiveLaneLine.Y1 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::y2::cc.Y2"] =
            "string-typed record member: LiveLaneLine.Y2 is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::width::m.Width"] =
            "string-typed record member: LiveLaneMark.Width is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::x::m.X"] =
            "string-typed record member: LiveLaneMark.X is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::x1::t.X"] =
            "string-typed record member: LiveLaneTick.X is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveLanes.razor::BuildRenderTree::x2::t.X"] =
            "string-typed record member: LiveLaneTick.X is declared string (Components/Shared/LiveLaneGeometry.cs)",
        ["Components/Shared/LiveSessionCard.razor::BuildRenderTree::width::c.Width"] =
            "string-typed record member: LiveHistoryCell.Width is declared string (Components/Shared/LiveSessionHistory.cs and LiveCardText.cs)",
        ["Components/Shared/LiveSessionCard.razor::BuildRenderTree::x::c.X"] =
            "string-typed record member: LiveHistoryCell.X is declared string (Components/Shared/LiveSessionHistory.cs and LiveCardText.cs)",
        ["Components/Shared/LiveSessionCard.razor::BuildRenderTree::points::line"] =
            "string-typed: an element of LiveSessionHistoryShape.CpuLines (IReadOnlyList<string>), a points string its layout built",
        ["Components/Shared/LiveSessionCard.razor::BuildRenderTree::x1::m.X"] =
            "string-typed record member: LiveTrendMark.X is declared string (Components/Shared/LiveSessionHistory.cs and LiveCardText.cs)",
        ["Components/Shared/LiveSessionCard.razor::BuildRenderTree::x2::m.X"] =
            "string-typed record member: LiveTrendMark.X is declared string (Components/Shared/LiveSessionHistory.cs and LiveCardText.cs)",
        ["Components/Shared/LiveSessionCard.razor::BuildRenderTree::height::b.Height"] =
            "string-typed record member: LiveTrendBar.Height is declared string (Components/Shared/LiveSessionHistory.cs and LiveCardText.cs)",
        ["Components/Shared/LiveSessionCard.razor::BuildRenderTree::width::b.Width"] =
            "string-typed record member: LiveTrendBar.Width is declared string (Components/Shared/LiveSessionHistory.cs and LiveCardText.cs)",
        ["Components/Shared/LiveSessionCard.razor::BuildRenderTree::x::b.X"] =
            "string-typed record member: LiveTrendBar.X is declared string (Components/Shared/LiveSessionHistory.cs and LiveCardText.cs)",
        ["Components/Shared/LiveSessionCard.razor::BuildRenderTree::y::b.Y"] =
            "string-typed record member: LiveTrendBar.Y is declared string (Components/Shared/LiveSessionHistory.cs and LiveCardText.cs)",
        ["Components/Shared/LiveTiles.razor::BuildRenderTree::points::l.Points"] =
            "string-typed record member: LiveTileLine.Points is declared string (Components/Shared/LiveTileLayout.cs)",
        ["Components/Shared/LiveTiles.razor::BuildRenderTree::points::p.Points"] =
            "string-typed record member: LiveTileLine.Points is declared string (Components/Shared/LiveTileLayout.cs)",
        ["Components/Shared/Sparkline.razor::BuildRenderTree::points::seg.Points"] =
            "string-typed record member: Sparkline.Segment.Points is declared string (Components/Shared/Sparkline.razor)",
        ["Pages/AlertsNoc.razor::BuildRenderTree::style::cardBorder"] =
            "colour string: one of the CSS var(--...) names the switch on the NOC status picks",
        ["Pages/AlertsNoc.razor::BuildRenderTree::style::server.Status == NocStatus.Critical ? \"box-shadow: 0 0 6px \" + cardBorder + \";\" : \"\""] =
            "colour string: a box-shadow of fixed lengths joined to the cardBorder CSS variable name; it holds no computed number",
        ["Pages/CioDashboard.razor::BuildRenderTree::style::sevColor"] =
            "colour string: one of the CSS var(--...) names the switch on the risk severity picks",
        ["Pages/Portal/PortalStatus.razor::BuildRenderTree::style::badgeVar"] =
            "colour string: the BadgeVar string PortalStatus.ComposeLaneBadge returns",
        ["Pages/Portal/PortalStatus.razor::BuildRenderTree::style::enrolVar"] =
            "colour string: one of the CSS var(--...) names the switch on the enrolment state picks",
        ["Pages/Portal/PublishToPortal.razor::BuildRenderTree::style::statusColour"] =
            "colour string: the Colour string DescribePairStatus returns, a CSS var(--...) name",
        ["Pages/ServerComparison.razor::BuildRenderTree::style::sevColor"] =
            "colour string: one of the CSS var(--...) names the switch on the health severity picks",
        ["Pages/VulnerabilityAssessment.razor::BuildRenderTree::style::color"] =
            "colour string: an entry of _treemapColors, a List<string> of hex colour literals",
    };

    /// <summary>
    /// BUILDERS NO RULE FINDS, PINNED BY NAME (brief ruling B-03): their string reaches the attribute through a
    /// property of a view model, so no call leads to them. Path and member.
    /// </summary>
    internal static readonly IReadOnlyList<(string Path, string Member)> PinnedBuilders = new[]
    {
        ("Pages/DiskIo.razor", "BuildLanes"),               // FileVm.Style and LaneVm.BarStyle (the treemap widths)
        ("Components/Shared/Sparkline.razor", "BuildSegments"),
    };

    /// <summary>
    /// A1-G08: a pinned builder that fills a whole view model also words DISPLAY text (a tooltip, a size label), and
    /// display text follows the UI culture (ruling R3). For such a builder: the members its STYLE strings are
    /// assigned to. Only the values assigned to them are judged, and only the methods those values call are
    /// followed. A pinned builder with no row here is judged whole.
    /// </summary>
    internal static readonly IReadOnlyDictionary<(string Path, string Member), string[]> PinnedStyleTargets =
        new Dictionary<(string Path, string Member), string[]>
        {
            [("Pages/DiskIo.razor", "BuildLanes")] = new[] { "Style", "BarStyle" },   // FileVm.Style, LaneVm.BarStyle; Title, SubLine and the labels are display text
        };

    private StyleSvgNumberCensus Read() =>
        StyleSvgNumberCensus.Over(PageCsvCellCensusTests.ProductSources(_out, out _));

    private void AssertNoneBut(IReadOnlyList<StyleSvgNumberCensus.Finding> found, string what)
    {
        var red = found.Where(f => !Exempt.ContainsKey(f.Key)).ToList();
        foreach (var f in found)
            _out.WriteLine((Exempt.ContainsKey(f.Key) ? "EXEMPT " : "RED    ") + f + "   key=" + f.Key);
        _out.WriteLine($"{what}: {found.Count} found, {red.Count} red, in {red.Select(f => f.File).Distinct().Count()} files");
        Assert.True(red.Count == 0,
            $"{what} (K2): {red.Count} site(s) write a number that is not CssSvgNum.F and not invariant.\n"
            + string.Join("\n", red.Select(f => f.ToString())));
    }

    [Fact]
    public void Every_number_in_a_style_or_svg_attribute_goes_through_CssSvgNum_F()
    {
        var census = Read();
        var measure = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var found = census.Attributes(measure);

        // THE MEASURE the brief asks for (B-03): every attribute name the generated code gives a non-literal value.
        foreach (var kv in measure.OrderByDescending(kv => kv.Value))
            _out.WriteLine($"ATTRIBUTE {kv.Key}\t{kv.Value} dynamic value(s)\t"
                + (kv.Key == "style" || StyleSvgNumberCensus.SvgNumeric.Contains(kv.Key) ? "checked: every part"
                    : StyleSvgNumberCensus.IsNumericInput(kv.Key) ? "checked: real numbers and dates" : "not checked"));

        AssertNoneBut(found, "style and SVG attribute census");
    }

    [Fact]
    public void Every_builder_of_a_style_or_svg_string_formats_its_numbers_through_CssSvgNum_F()
    {
        var census = Read();
        census.Attributes(new SortedDictionary<string, int>(StringComparer.Ordinal));   // fills the set rule (c) reached
        AssertNoneBut(census.Builders(PinnedBuilders, PinnedStyleTargets), "style and SVG string builder census");
    }

    [Fact]
    public void No_exemption_is_stale_and_every_pinned_builder_is_still_declared()
    {
        var census = Read();
        var found = census.Attributes(new SortedDictionary<string, int>(StringComparer.Ordinal))
            .Concat(census.Builders(PinnedBuilders, PinnedStyleTargets)).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);

        // Round A3-6 (ruling A36C-8): a row not found is excused ONLY on the community leg and only when THE ONE RULE
        // (CommunityCompiledOut) proves the community build removes its page. It is still stale on full and
        // full+private, and on community when the page is kept, deleted or renamed.
        var problems = Exempt.Keys.Where(k => !found.Contains(k))
            .Where(k => !(BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(k.Substring(0, k.IndexOf("::", StringComparison.Ordinal)), _out)))
            .Select(k => "STALE EXEMPTION " + k + ": the census no longer reports this site. Remove the row.").ToList();
        problems.AddRange(Exempt.Where(kv => kv.Value.Trim().Length < 10).Select(kv => "EXEMPTION " + kv.Key + ": say why"));
        foreach (var (path, member) in PinnedBuilders)
            if (!census.Declares(path, member) && !(BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(path, _out)))
                problems.Add($"PINNED BUILDER {path}::{member} is no longer declared (renamed, moved or removed). Pin the member that builds the string now.");
        foreach (var kv in PinnedStyleTargets)
        {
            if (!PinnedBuilders.Contains(kv.Key))
                problems.Add($"STYLE TARGETS {kv.Key.Path}::{kv.Key.Member}: the member is not in PinnedBuilders. Remove the row.");
            else if (census.Declares(kv.Key.Path, kv.Key.Member))
                foreach (var target in census.UnassignedTargets(kv.Key.Path, kv.Key.Member, kv.Value))
                    problems.Add($"STYLE TARGETS {kv.Key.Path}::{kv.Key.Member}: the builder assigns nothing to '{target}' any more. Name the member its style string goes to now.");
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void Liveness_the_census_reads_generated_attributes_and_sees_calls_to_the_shared_formatter()
    {
        var census = Read();
        var measure = new SortedDictionary<string, int>(StringComparer.Ordinal);
        census.Attributes(measure);

        Assert.True(measure.TryGetValue("style", out var styles) && styles >= 20,
            $"liveness: only {styles} dynamic style attributes were found in the generated code; the generator's AddAttribute shape may have changed");
        Assert.True(measure.Keys.Count(StyleSvgNumberCensus.SvgNumeric.Contains) >= 5,
            "liveness: fewer than five of the SVG numeric attribute names were found with a dynamic value: " + string.Join(", ", measure.Keys));
        Assert.True(census.SharedFormatterParts > 0, "liveness: no attribute part is a CssSvgNum.F call; the census does not recognise the shared formatter");
    }

    // ── THE CENSUS'S OWN CONTROLS ────────────────────────────────────────────────────────────────────

    private const string Fixture = @"
namespace Fx
{
    public class Row { public double Width { get; set; } public string Color { get; set; } }
    public class Page
    {
        private double _pct; private int _n; private string _css = """"; private Row _row = new Row();
        private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;
        private static string Bar(double pct) => $""width:{pct}%"";
        private static string Good(double pct) => ""width:"" + CssSvgNum.F(pct) + ""%"";
        private static string Formatted(double pct) => string.Format(""--w:{0:F1}%"", pct);
        protected void BuildRenderTree(Builder __builder)
        {
            __builder.AddAttribute(1, ""style"", ""width:"" + (_pct) + ""%"");
            __builder.AddAttribute(2, ""style"", ""width:"" + (CssSvgNum.F(_pct)) + ""%"");
            __builder.AddAttribute(3, ""style"", _css);
            __builder.AddAttribute(4, ""x"", _n);
            __builder.AddAttribute(5, ""width"", _row.Width);
            __builder.AddAttribute(6, ""style"", ""color:"" + (_row.Color));
            __builder.AddAttribute(7, ""style"", Bar(_pct));
            __builder.AddAttribute(8, ""style"", Good(_pct));
            __builder.AddAttribute(9, ""title"", ""n="" + (_n));
            __builder.AddAttribute(10, ""style"", ""left:"" + (_pct.ToString(""F1"")) + ""%"");
            __builder.AddAttribute(11, ""style"", ""left:"" + (_pct.ToString(""F1"", System.Globalization.CultureInfo.InvariantCulture)) + ""%"");
            __builder.AddAttribute(12, ""cx"", Mystery());
            __builder.AddAttribute(13, ""value"", _pct);
            __builder.AddAttribute(14, ""value"", _n);
            __builder.AddAttribute(15, ""onclick"", Handler);
            __builder.AddAttribute(16, ""style"", ""top:"" + (_pct.ToString(""0.#"", Inv)) + ""px"");
            __builder.AddAttribute(17, ""style"", Formatted(_pct));
            foreach (var item in Items)
            {
                var w = item.Width * 100.0;
                __builder.AddAttribute(18, ""style"", ""width:"" + (w) + ""%"");
            }
        }
    }
}";

    private const string ViewModelFixture = @"
namespace Fx
{
    public class Vm { public string Style { get; set; } public string Title { get; set; } }
    public class Lanes
    {
        private static string Words(double ms) => string.Format(""{0:F0} ms"", ms);
        private Vm Build(double pct, double ms) => new Vm
        {
            Style = string.Format(""--w:{0:F1}%"", pct),
            Title = string.Format(""{0:F1} ms, {1}"", ms, Words(ms)),
        };
    }
}";

    /// <summary>A1-G08 rows: a pinned builder judged whole reports its display text and the method that words it;
    /// with its style target named, only the style string is reported.</summary>
    [Fact]
    public void Control_a_pinned_builder_with_style_targets_is_judged_on_its_style_strings_only()
    {
        var pin = new[] { ("Fx/Lanes.cs", "Build") };
        StyleSvgNumberCensus Fresh() => StyleSvgNumberCensus.Over(new (string, string, IReadOnlyList<string>?)[] { ("Fx/Lanes.cs", ViewModelFixture, null) });

        Fresh().Builders(pin).Select(f => f.Member + "=" + f.Text).Should().BeEquivalentTo(new[]
        {
            "Build=string.Format(\"--w:{0:F1}%\", pct)",
            "Build=string.Format(\"{0:F1} ms, {1}\", ms, Words(ms))",
            "Words=string.Format(\"{0:F0} ms\", ms)",
        });

        var targets = new Dictionary<(string Path, string Member), string[]> { [("Fx/Lanes.cs", "Build")] = new[] { "Style" } };
        Fresh().Builders(pin, targets).Select(f => f.Member + "=" + f.Text).Should().BeEquivalentTo(new[]
        {
            "Build=string.Format(\"--w:{0:F1}%\", pct)",
        });

        Fresh().UnassignedTargets("Fx/Lanes.cs", "Build", new[] { "Style", "BarStyle" }).Should().BeEquivalentTo(new[] { "BarStyle" });
    }

    [Fact]
    public void Control_each_shape_is_reported_or_accepted_as_the_rule_says()
    {
        var census = StyleSvgNumberCensus.Over(new (string, string, IReadOnlyList<string>?)[] { ("Fx/Page.cs", Fixture, null) });
        var measure = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var found = census.Attributes(measure);

        found.Select(f => f.Site + "=" + f.Text).Should().BeEquivalentTo(new[]
        {
            "style=_pct",                       // 1: a real number
            "x=_n",                             // 4: an integer
            "width=_row.Width",                 // 5: a real number, by the declared type of Row.Width
            "style=_pct.ToString(\"F1\")",      // 10: formatted with the current culture
            "cx=Mystery()",                     // 12: cannot be typed
            "value=_pct",                       // 13: a real number in an input's value
            "style=w",                          // 18: a local whose initialiser is arithmetic
        });
        census.SharedFormatterParts.Should().Be(1);
        measure["style"].Should().Be(11);
        measure.Should().ContainKey("title").And.ContainKey("onclick");

        var builders = census.Builders(Array.Empty<(string, string)>());
        builders.Select(f => f.Member + "=" + f.Text).Should().BeEquivalentTo(new[]
        {
            "Bar=pct",                                         // an interpolation hole holding a double
            "Formatted=string.Format(\"--w:{0:F1}%\", pct)",  // a format item with no invariant culture
        });

        census.Declares("Fx/Page.cs", "Bar").Should().BeTrue();
        census.Declares("Fx/Page.cs", "NoSuchMember").Should().BeFalse();
    }
}

/// <summary>Syntax-tree census of numbers in style and SVG attributes. The rule and its stated limits are in the
/// comment of <see cref="CssSvgInvariantCultureTests"/>. It reads STRUCTURE: Roslyn syntax trees. The items of a
/// format string are read from the literal's characters.</summary>
internal sealed class StyleSvgNumberCensus
{
    internal enum Kind { Safe, Text, Unknown, Int, Real, Date, Culture }

    internal sealed record Finding(string File, int Line, string Member, string Site, string What, string Text)
    {
        /// <summary>The exemption key: file, member, site kind (the attribute name, or "builder"), part text. Never an ordinal.</summary>
        public string Key => File + "::" + Member + "::" + Site + "::" + Text;

        public override string ToString() => $"{File}:{Line} [{Member}, {Site}] {What}: `{Text}`";
    }

    /// <summary>THE CLOSED LIST of attributes whose value is numbers a browser parses (brief ruling B-03). Measured
    /// 2026-12-01 at 1e948d59 over the pages' markup: the dynamic ones in use are points, x, y, x1, x2, y1, y2, cx, cy,
    /// width, height, viewBox, r, d, stroke-width, font-size and transform; fill, stroke and filter also take
    /// dynamic values and are colours or references, not numbers. The census prints the real measure on every run.</summary>
    internal static readonly HashSet<string> SvgNumeric = new(StringComparer.Ordinal)
    {
        "x", "y", "x1", "y1", "x2", "y2", "cx", "cy", "r", "rx", "ry", "width", "height", "d", "points", "transform",
        "viewBox", "stroke-width", "stroke-dasharray", "stroke-dashoffset", "opacity", "fill-opacity", "stroke-opacity",
        "offset", "font-size",
    };

    internal static bool IsNumericInput(string attribute) =>
        attribute is "value" or "min" or "max" or "step" || attribute.StartsWith("data-", StringComparison.Ordinal);

    private sealed record Declared(string Path, string TypeName, string Name, string ReturnType, SyntaxNode Decl);

    private readonly List<(string Path, SyntaxNode Root)> _sources = new();
    private readonly Dictionary<string, HashSet<string>> _memberTypes = new(StringComparer.Ordinal);      // name -> declared types
    private readonly Dictionary<string, HashSet<string>> _ownMemberTypes = new(StringComparer.Ordinal);   // Type.name -> declared types
    private readonly Dictionary<string, List<Declared>> _methods = new(StringComparer.Ordinal);
    private readonly HashSet<string> _invariantAliases = new(StringComparer.Ordinal);
    private readonly List<Declared> _reached = new();
    private bool _collectBuilders;

    /// <summary>How many attribute parts were a CssSvgNum.F call (liveness).</summary>
    public int SharedFormatterParts { get; private set; }

    internal static StyleSvgNumberCensus Over(IEnumerable<(string Path, string Text, IReadOnlyList<string>? Symbols)> sources)
    {
        var c = new StyleSvgNumberCensus();
        foreach (var (path, text, symbols) in sources)
            foreach (var root in PageCsvCellCensusTests.SyntaxRoots(path, text, symbols))
            {
                c._sources.Add((path, root));
                c.Index(path, root);
            }
        return c;
    }

    public bool HasSource(string path) => _sources.Any(s => s.Path == path);

    public bool Declares(string path, string member) =>
        _methods.TryGetValue(member, out var list) && list.Any(d => d.Path == path);

    private static List<T> Bucket<T>(Dictionary<string, List<T>> d, string k) =>
        d.TryGetValue(k, out var l) ? l : d[k] = new List<T>();

    private void AddMember(string typeName, string name, string type)
    {
        if (!_memberTypes.TryGetValue(name, out var all)) _memberTypes[name] = all = new HashSet<string>(StringComparer.Ordinal);
        all.Add(type);
        var ownKey = typeName + "." + name;
        if (!_ownMemberTypes.TryGetValue(ownKey, out var own)) _ownMemberTypes[ownKey] = own = new HashSet<string>(StringComparer.Ordinal);
        own.Add(type);
    }

    private void Index(string path, SyntaxNode root)
    {
        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            var typeName = type.Identifier.ValueText;
            if (type is RecordDeclarationSyntax { ParameterList: { } primary })
                foreach (var p in primary.Parameters)
                    if (p.Type != null) AddMember(typeName, p.Identifier.ValueText, p.Type.ToString());

            foreach (var member in type.Members)
            {
                switch (member)
                {
                    case PropertyDeclarationSyntax property:
                        AddMember(typeName, property.Identifier.ValueText, property.Type.ToString());
                        break;
                    case FieldDeclarationSyntax field:
                        foreach (var v in field.Declaration.Variables)
                        {
                            AddMember(typeName, v.Identifier.ValueText, field.Declaration.Type.ToString());
                            if (v.Initializer != null && v.Initializer.Value.ToString().EndsWith("InvariantCulture", StringComparison.Ordinal))
                                _invariantAliases.Add(v.Identifier.ValueText);
                        }
                        break;
                    case MethodDeclarationSyntax method:
                        Bucket(_methods, method.Identifier.ValueText).Add(
                            new Declared(path, typeName, method.Identifier.ValueText, method.ReturnType.ToString(), method));
                        break;
                }
            }
        }
    }

    // ── types, from syntax ──

    internal static Kind KindOfType(string typeText)
    {
        var t = typeText.Replace(" ", "").Replace("global::", "").TrimEnd('?');
        if (t.StartsWith("System.", StringComparison.Ordinal)) t = t.Substring("System.".Length);
        if (t.StartsWith("Nullable<", StringComparison.Ordinal) && t.EndsWith(">", StringComparison.Ordinal))
            t = t.Substring("Nullable<".Length, t.Length - "Nullable<".Length - 1);
        switch (t)
        {
            case "string": case "String": case "MarkupString": case "char": case "Char": case "bool": case "Boolean":
                return Kind.Text;
            case "int": case "long": case "short": case "byte": case "sbyte": case "uint": case "ulong": case "ushort":
            case "Int32": case "Int64": case "Int16": case "Byte": case "SByte": case "UInt32": case "UInt64": case "UInt16":
                return Kind.Int;
            case "double": case "float": case "decimal": case "Double": case "Single": case "Decimal":
                return Kind.Real;
            case "DateTime": case "DateTimeOffset": case "TimeSpan": case "DateOnly": case "TimeOnly":
                return Kind.Date;
            default:
                return Kind.Unknown;
        }
    }

    private static Kind KindOfTypes(IEnumerable<string>? types)
    {
        if (types == null) return Kind.Unknown;
        var kinds = types.Select(KindOfType).Distinct().ToList();
        return kinds.Count == 1 ? kinds[0] : Kind.Unknown;
    }

    private static int Rank(Kind k) => k switch
    {
        Kind.Safe => 0, Kind.Text => 0, Kind.Unknown => 1, Kind.Int => 2, Kind.Real => 3, Kind.Date => 4, _ => 5,
    };

    private static Kind Worse(Kind a, Kind b) => Rank(b) > Rank(a) ? b : a;

    private static bool IsBad(Kind k) => k is Kind.Real or Kind.Date or Kind.Culture;

    private static string What(Kind k) => k switch
    {
        Kind.Int => "an integer written with the current culture (a negative one takes the culture's minus sign)",
        Kind.Real => "a real number written with the current culture (a decimal comma under de-DE)",
        Kind.Date => "a date or time written with the current culture",
        Kind.Culture => "a value formatted with the current culture (ToString or a format item with no invariant culture)",
        _ => "a value the census cannot type from syntax: route a number through CssSvgNum.F, or exempt a string with the reason",
    };

    private bool IsInvariant(ExpressionSyntax e)
    {
        var text = e.ToString();
        return text.Contains("InvariantCulture", StringComparison.Ordinal)
            || text.Contains("InvariantInfo", StringComparison.Ordinal)
            || (e is IdentifierNameSyntax id && _invariantAliases.Contains(id.Identifier.ValueText));
    }

    private static readonly Regex FormatItemWithClause = new(@"\{\d+(,[^}:]*)?:[^}]+\}", RegexOptions.Compiled);

    internal Kind Classify(ExpressionSyntax? e, SyntaxNode scope, string typeName, int depth = 0)
    {
        if (e == null || depth > 12) return Kind.Unknown;
        switch (e)
        {
            case ParenthesizedExpressionSyntax p:
                return Classify(p.Expression, scope, typeName, depth + 1);
            case PostfixUnaryExpressionSyntax bang when bang.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                return Classify(bang.Operand, scope, typeName, depth + 1);
            case AwaitExpressionSyntax awaited:
                return Classify(awaited.Expression, scope, typeName, depth + 1);
            case CastExpressionSyntax cast:
            {
                var k = KindOfType(cast.Type.ToString());
                return k == Kind.Unknown ? Classify(cast.Expression, scope, typeName, depth + 1) : k;
            }
            case LiteralExpressionSyntax literal:
                if (!literal.IsKind(SyntaxKind.NumericLiteralExpression)) return Kind.Safe;
                return (literal.Token.Value is double or float or decimal) ? Kind.Real : Kind.Int;
            case InterpolatedStringExpressionSyntax s:
            {
                var worst = Kind.Safe;
                foreach (var hole in s.Contents.OfType<InterpolationSyntax>())
                {
                    var k = Classify(hole.Expression, scope, typeName, depth + 1);
                    if (hole.FormatClause != null && k == Kind.Unknown) k = Kind.Culture;   // a format clause formats a number or a date
                    worst = Worse(worst, k);
                }
                return worst;
            }
            case BinaryExpressionSyntax b:
            {
                var l = Classify(b.Left, scope, typeName, depth + 1);
                var r = Classify(b.Right, scope, typeName, depth + 1);
                if (b.IsKind(SyntaxKind.AddExpression) || b.IsKind(SyntaxKind.CoalesceExpression)) return Worse(l, r);
                if (b.IsKind(SyntaxKind.SubtractExpression) || b.IsKind(SyntaxKind.MultiplyExpression)
                    || b.IsKind(SyntaxKind.DivideExpression) || b.IsKind(SyntaxKind.ModuloExpression))
                    return l == Kind.Int && r == Kind.Int ? Kind.Int : Kind.Real;   // arithmetic: a number, whatever its operands are
                return Kind.Unknown;
            }
            case ConditionalExpressionSyntax t:
                return Worse(Classify(t.WhenTrue, scope, typeName, depth + 1), Classify(t.WhenFalse, scope, typeName, depth + 1));
            case InvocationExpressionSyntax inv:
                return ClassifyCall(inv, scope, typeName, depth, null);
            case IdentifierNameSyntax id:
                return ClassifyName(id, typeName, depth);
            case MemberAccessExpressionSyntax ma:
            {
                var text = ma.ToString().Replace(" ", "");
                if (text is "string.Empty" or "String.Empty") return Kind.Safe;
                return ClassifyMember(ma.Name.Identifier.ValueText, ma.Expression, scope, typeName, depth);
            }
            case ConditionalAccessExpressionSyntax ca:
                switch (ca.WhenNotNull)
                {
                    case MemberBindingExpressionSyntax binding:
                        return ClassifyMember(binding.Name.Identifier.ValueText, ca.Expression, scope, typeName, depth);
                    case InvocationExpressionSyntax bound:
                        return ClassifyCall(bound, scope, typeName, depth, ca.Expression);
                    default:
                        return Kind.Unknown;
                }
            default:
                return Kind.Unknown;
        }
    }

    private Kind ClassifyMember(string name, ExpressionSyntax owner, SyntaxNode scope, string typeName, int depth)
    {
        if (name is "Length" or "Count") return Kind.Int;
        if (name is "TotalSeconds" or "TotalMilliseconds" or "TotalMinutes" or "TotalHours" or "TotalDays") return Kind.Real;
        if (name is "Value" or "Result")
        {
            var inner = Classify(owner, scope, typeName, depth + 1);
            if (inner != Kind.Unknown) return inner;
        }
        if (owner is ThisExpressionSyntax)
            return KindOfTypes(_ownMemberTypes.GetValueOrDefault(typeName + "." + name));
        return KindOfTypes(_memberTypes.GetValueOrDefault(name));
    }

    private Kind ClassifyCall(InvocationExpressionSyntax inv, SyntaxNode scope, string typeName, int depth, ExpressionSyntax? boundReceiver)
    {
        string name;
        ExpressionSyntax? receiver;
        switch (inv.Expression)
        {
            case MemberAccessExpressionSyntax ma: name = ma.Name.Identifier.ValueText; receiver = ma.Expression; break;
            case MemberBindingExpressionSyntax mb: name = mb.Name.Identifier.ValueText; receiver = boundReceiver; break;
            case SimpleNameSyntax bare: name = bare.Identifier.ValueText; receiver = null; break;
            default: return Kind.Unknown;
        }

        var args = inv.ArgumentList.Arguments;
        var receiverText = receiver?.ToString().Replace(" ", "") ?? "";

        if (name == "F" && receiverText.EndsWith("CssSvgNum", StringComparison.Ordinal)) return Kind.Safe;
        if (args.Any(a => IsInvariant(a.Expression))) return Kind.Safe;
        if (name == "Invariant" && receiverText.EndsWith("FormattableString", StringComparison.Ordinal)) return Kind.Safe;
        if (receiverText.EndsWith("BindConverter", StringComparison.Ordinal)) return Kind.Safe;   // Blazor parses back what it formats

        if (name == "ToString")
        {
            var of = Classify(receiver, scope, typeName, depth + 1);
            if (of is Kind.Text or Kind.Safe) return Kind.Safe;
            return args.Count > 0 ? Kind.Culture : of;
        }

        if (receiverText is "Math" or "System.Math" or "MathF")
        {
            var kinds = args.Select(a => Classify(a.Expression, scope, typeName, depth + 1)).ToList();
            var wholeNumber = (name == "Min" || name == "Max" || name == "Abs" || name == "Clamp") && kinds.Count > 0 && kinds.All(k => k == Kind.Int);
            return wholeNumber ? Kind.Int : Kind.Real;
        }

        if ((receiverText == "string" || receiverText == "String") && (name == "Format" || name == "Concat" || name == "Join"))
        {
            var worst = Kind.Safe;
            for (var i = name == "Concat" ? 0 : 1; i < args.Count; i++)
                worst = Worse(worst, Classify(args[i].Expression, scope, typeName, depth + 1));
            if (name == "Format" && worst is Kind.Safe or Kind.Text or Kind.Unknown && args.Count > 0
                && args[0].Expression is LiteralExpressionSyntax format && FormatItemWithClause.IsMatch(format.Token.ValueText ?? ""))
                worst = Kind.Culture;
            return worst;
        }

        var candidates = Candidates(name, receiver, scope, typeName);
        if (candidates.Count == 0) return Kind.Unknown;
        var kind = KindOfTypes(candidates.Select(c => c.ReturnType));
        if (kind == Kind.Text && _collectBuilders)
            foreach (var c in candidates)
                if (!_reached.Any(r => r.Decl == c.Decl)) _reached.Add(c);   // rule (c): its string flows into the attribute
        return kind;
    }

    /// <summary>The product methods a call may reach, BY NAME: a local function or a method of the same class for a
    /// bare call, the named class for <c>Type.M()</c>, else every product method of that name.</summary>
    private List<Declared> Candidates(string name, ExpressionSyntax? receiver, SyntaxNode scope, string typeName)
    {
        var found = new List<Declared>();
        if (receiver == null || receiver is ThisExpressionSyntax)
        {
            var member = scope.AncestorsAndSelf().FirstOrDefault(a => a is BaseMethodDeclarationSyntax || a is BasePropertyDeclarationSyntax);
            if (member != null)
                foreach (var local in member.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Where(l => l.Identifier.ValueText == name))
                    found.Add(new Declared("", typeName, name, local.ReturnType.ToString(), local));
            if (found.Count == 0 && _methods.TryGetValue(name, out var own))
                found.AddRange(own.Where(m => m.TypeName == typeName));
            return found;
        }

        if (!_methods.TryGetValue(name, out var all)) return found;
        var left = receiver switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
            _ => null,
        };
        var named = left == null ? new List<Declared>() : all.Where(m => m.TypeName == left).ToList();
        return named.Count > 0 ? named : all;
    }

    private Kind ClassifyName(IdentifierNameSyntax id, string typeName, int depth)
    {
        var name = id.Identifier.ValueText;
        foreach (var a in id.Ancestors())
        {
            switch (a)
            {
                case BlockSyntax block:
                    foreach (var statement in block.Statements.OfType<LocalDeclarationStatementSyntax>())
                        foreach (var v in statement.Declaration.Variables)
                            if (v.Identifier.ValueText == name && !v.Span.Contains(id.Span))
                                return OfDeclared(statement.Declaration.Type, v.Initializer?.Value, v, typeName, depth);
                    break;
                case ForEachStatementSyntax each when each.Identifier.ValueText == name:
                    return each.Type.IsVar ? Kind.Unknown : KindOfType(each.Type.ToString());
                case ForStatementSyntax loop when loop.Declaration != null:
                    foreach (var v in loop.Declaration.Variables)
                        if (v.Identifier.ValueText == name && !v.Span.Contains(id.Span))
                            return OfDeclared(loop.Declaration.Type, v.Initializer?.Value, v, typeName, depth);
                    break;
                case SimpleLambdaExpressionSyntax lambda when lambda.Parameter.Identifier.ValueText == name:
                    return lambda.Parameter.Type == null ? Kind.Unknown : KindOfType(lambda.Parameter.Type.ToString());
                case ParenthesizedLambdaExpressionSyntax lambda:
                    foreach (var p in lambda.ParameterList.Parameters)
                        if (p.Identifier.ValueText == name) return p.Type == null ? Kind.Unknown : KindOfType(p.Type.ToString());
                    break;
                case BaseMethodDeclarationSyntax method:
                    foreach (var p in method.ParameterList.Parameters)
                        if (p.Identifier.ValueText == name) return p.Type == null ? Kind.Unknown : KindOfType(p.Type.ToString());
                    break;
                case LocalFunctionStatementSyntax local:
                    foreach (var p in local.ParameterList.Parameters)
                        if (p.Identifier.ValueText == name) return p.Type == null ? Kind.Unknown : KindOfType(p.Type.ToString());
                    break;
            }
            if (a is TypeDeclarationSyntax) break;
        }
        return KindOfTypes(_ownMemberTypes.GetValueOrDefault(typeName + "." + name));
    }

    private Kind OfDeclared(TypeSyntax type, ExpressionSyntax? initialiser, SyntaxNode scope, string typeName, int depth) =>
        type.IsVar ? Classify(initialiser, scope, typeName, depth + 1) : KindOfType(type.ToString());

    // ── sites ──

    private static string TypeNameOf(SyntaxNode node) =>
        node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? "";

    private static string MemberOf(SyntaxNode node)
    {
        foreach (var a in node.Ancestors())
            switch (a)
            {
                case MethodDeclarationSyntax m: return m.Identifier.ValueText;
                case ConstructorDeclarationSyntax c: return c.Identifier.ValueText;
                case PropertyDeclarationSyntax p: return p.Identifier.ValueText;
                case FieldDeclarationSyntax f: return string.Join(",", f.Declaration.Variables.Select(v => v.Identifier.ValueText));
            }
        return "?";
    }

    private static ExpressionSyntax Unwrap(ExpressionSyntax e)
    {
        while (e is ParenthesizedExpressionSyntax p) e = p.Expression;
        return e;
    }

    private static bool IsStringLiteral(ExpressionSyntax e) =>
        e is InterpolatedStringExpressionSyntax || (e is LiteralExpressionSyntax l && l.IsKind(SyntaxKind.StringLiteralExpression));

    /// <summary>True when a <c>+</c> chain joins text: one of its operands is a string literal or an interpolated string.</summary>
    private static bool JoinsText(BinaryExpressionSyntax plus)
    {
        var left = Unwrap(plus.Left);
        var right = Unwrap(plus.Right);
        if (IsStringLiteral(left) || IsStringLiteral(right)) return true;
        return (left is BinaryExpressionSyntax l && l.IsKind(SyntaxKind.AddExpression) && JoinsText(l))
            || (right is BinaryExpressionSyntax r && r.IsKind(SyntaxKind.AddExpression) && JoinsText(r));
    }

    private static void Flatten(ExpressionSyntax e, List<ExpressionSyntax> parts)
    {
        e = Unwrap(e);
        if (e is BinaryExpressionSyntax plus && plus.IsKind(SyntaxKind.AddExpression) && JoinsText(plus))
        {
            Flatten(plus.Left, parts);
            Flatten(plus.Right, parts);
        }
        else parts.Add(e);
    }

    private static void Add(Dictionary<string, Finding> into, string path, SyntaxNode node, string member, string site, string what)
    {
        var line = node.SyntaxTree.GetMappedLineSpan(node.Span).StartLinePosition.Line + 1;
        var text = string.Join(" ", node.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length > 140) text = text.Substring(0, 140) + "...";
        into[path + ":" + line + ":" + site + ":" + text] = new Finding(path, line, member, site, what, text);
    }

    private static List<Finding> Ordered(Dictionary<string, Finding> found) =>
        found.Values.OrderBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.Line).ThenBy(f => f.Text, StringComparer.Ordinal).ToList();

    /// <summary>Every generated <c>AddAttribute(n, "name", value)</c> whose value has a non-literal part, judged by
    /// the rule in the class comment. <paramref name="measure"/> receives, per attribute name, how many such values there are.</summary>
    public List<Finding> Attributes(IDictionary<string, int> measure)
    {
        var found = new Dictionary<string, Finding>(StringComparer.Ordinal);
        var counted = new HashSet<string>(StringComparer.Ordinal);
        var formatterSites = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, root) in _sources)
            foreach (var inv in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (inv.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "AddAttribute" }) continue;
                var args = inv.ArgumentList.Arguments;
                if (args.Count != 3 || args[1].Expression is not LiteralExpressionSyntax nameLiteral
                    || !nameLiteral.IsKind(SyntaxKind.StringLiteralExpression)) continue;

                var attribute = nameLiteral.Token.ValueText ?? "";
                var parts = new List<ExpressionSyntax>();
                Flatten(args[2].Expression, parts);
                var dynamicParts = parts.Where(p => !IsStringLiteral(p) || p is InterpolatedStringExpressionSyntax).ToList();
                if (dynamicParts.Count == 0) continue;

                var siteId = path + ":" + inv.SpanStart;
                if (counted.Add(siteId))
                    measure[attribute] = measure.TryGetValue(attribute, out var n) ? n + 1 : 1;

                var strict = attribute == "style" || SvgNumeric.Contains(attribute);
                if (!strict && !IsNumericInput(attribute)) continue;

                var typeName = TypeNameOf(inv);
                var member = MemberOf(inv);
                _collectBuilders = strict;
                foreach (var part in dynamicParts)
                {
                    if (strict && part is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "F" } f }
                        && f.Expression.ToString().EndsWith("CssSvgNum", StringComparison.Ordinal))
                        formatterSites.Add(siteId + ":" + part.SpanStart);

                    var kind = Classify(part, part, typeName);
                    var report = strict ? kind is Kind.Int or Kind.Real or Kind.Date or Kind.Culture or Kind.Unknown : IsBad(kind);
                    if (report) Add(found, path, part, member, attribute, What(kind));
                }
                _collectBuilders = false;
            }
        SharedFormatterParts = formatterSites.Count;
        return Ordered(found);
    }

    private bool InsideAnInvariantCall(SyntaxNode node, SyntaxNode stop)
    {
        foreach (var a in node.Ancestors())
        {
            if (a == stop) break;
            if (a is InvocationExpressionSyntax inv
                && (inv.ArgumentList.Arguments.Any(arg => !arg.Span.Contains(node.Span) && IsInvariant(arg.Expression))
                    || (inv.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Invariant" })))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Rule (c): every product method whose string a style or SVG value was built from (collected by
    /// <see cref="Attributes"/>, which must run first), every method those call for a string, and every pinned builder.
    /// In each: an interpolation hole, an operand of a text-joining <c>+</c>, or a <c>string.Format</c>, that is a
    /// real number, a date or culture-formatted. An integer is not reported here (a builder also words counts).
    /// </summary>
    public List<Finding> Builders(IEnumerable<(string Path, string Member)> pinned,
        IReadOnlyDictionary<(string Path, string Member), string[]>? styleTargets = null)
    {
        var found = new Dictionary<string, Finding>(StringComparer.Ordinal);
        var queue = new Queue<Declared>(_reached);
        foreach (var (path, member) in pinned)
            if (_methods.TryGetValue(member, out var list))
                foreach (var d in list.Where(d => d.Path == path))
                {
                    if (styleTargets != null && styleTargets.TryGetValue((path, member), out var names)) _styleTargetsOf[d.Decl] = names;
                    queue.Enqueue(d);
                }

        var seen = new HashSet<SyntaxNode>();
        _collectBuilders = true;
        while (queue.Count > 0)
        {
            var builder = queue.Dequeue();
            if (!seen.Add(builder.Decl)) continue;
            var before = _reached.Count;
            Scan(builder, found);
            for (var i = before; i < _reached.Count; i++) queue.Enqueue(_reached[i]);
        }
        _collectBuilders = false;
        return Ordered(found);
    }

    /// <summary>A pinned builder's style targets (A1-G08), by its declaration: when present, <see cref="Scan"/> reads
    /// only the values assigned to those members.</summary>
    private readonly Dictionary<SyntaxNode, string[]> _styleTargetsOf = new();

    private static string AssignedName(ExpressionSyntax left) => left switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,              // an object initialiser: Style = ...
        MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,  // vm.Style = ...
        _ => "",
    };

    private static IEnumerable<ExpressionSyntax> ValuesAssignedTo(SyntaxNode decl, string[] names) =>
        decl.DescendantNodes().OfType<AssignmentExpressionSyntax>()
            .Where(a => names.Contains(AssignedName(a.Left), StringComparer.Ordinal)).Select(a => a.Right);

    /// <summary>The names of <paramref name="names"/> that the declared member assigns nothing to (a stale style target).</summary>
    public List<string> UnassignedTargets(string path, string member, string[] names)
    {
        var decls = _methods.TryGetValue(member, out var list) ? list.Where(d => d.Path == path).Select(d => d.Decl).ToList() : new List<SyntaxNode>();
        return names.Where(n => !decls.Any(d => ValuesAssignedTo(d, new[] { n }).Any())).ToList();
    }

    private void Scan(Declared builder, Dictionary<string, Finding> found)
    {
        var path = builder.Path.Length > 0 ? builder.Path : _sources.FirstOrDefault(s => s.Root == builder.Decl.SyntaxTree.GetRoot()).Path ?? "?";

        // What is read: the whole member, or (a pinned builder with style targets) only the values assigned to them.
        var read = (_styleTargetsOf.TryGetValue(builder.Decl, out var targets)
                ? ValuesAssignedTo(builder.Decl, targets).Cast<SyntaxNode>()
                : new[] { builder.Decl })
            .SelectMany(scope => scope.DescendantNodesAndSelf()).ToList();

        foreach (var hole in read.OfType<InterpolationSyntax>())
        {
            if (InsideAnInvariantCall(hole, builder.Decl)) continue;
            var kind = Classify(hole.Expression, hole, builder.TypeName);
            if (hole.FormatClause != null && kind == Kind.Unknown) kind = Kind.Culture;
            if (IsBad(kind)) Add(found, path, hole.Expression, builder.Name, "builder", What(kind));
        }

        foreach (var plus in read.OfType<BinaryExpressionSyntax>().Where(b => b.IsKind(SyntaxKind.AddExpression)))
        {
            SyntaxNode top = plus;
            while (top.Parent is ParenthesizedExpressionSyntax) top = top.Parent;
            if (top.Parent is BinaryExpressionSyntax outer && outer.IsKind(SyntaxKind.AddExpression)) continue;   // judge a chain once, from its top
            if (!JoinsText(plus) || InsideAnInvariantCall(plus, builder.Decl)) continue;

            var parts = new List<ExpressionSyntax>();
            Flatten(plus, parts);
            foreach (var part in parts.Where(p => !IsStringLiteral(p)))
            {
                var kind = Classify(part, part, builder.TypeName);
                if (IsBad(kind)) Add(found, path, part, builder.Name, "builder", What(kind));
            }
        }

        foreach (var inv in read.OfType<InvocationExpressionSyntax>())
        {
            if (inv.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Format" } format) continue;
            if (format.Expression.ToString() is not ("string" or "String")) continue;
            var kind = ClassifyCall(inv, inv, builder.TypeName, 0, null);
            if (IsBad(kind)) Add(found, path, inv, builder.Name, "builder", What(kind));
        }
    }
}

/// <summary>
/// INVARIANT (K2, small gate K1-G07; ruling R3): a date a MACHINE reads (a file-name stamp, an ISO stamp, a CSV cell)
/// is written with the invariant culture. <c>ToString("yyyyMMdd_HHmmss")</c> with no culture follows the UI culture's
/// CALENDAR and separators: PROVED on .NET 10.0.15 by the small gate, <c>yyyy-MM-ddTHH:mm:ssZ</c> gives
/// <c>01.02.03</c> for the time under fi-FI, the year 2569 under th-TH and 1448-06-21 under ar-SA.
///
/// <para><b>HOW THE SET IS FOUND: FROM SYNTAX TREES</b> (product <c>.cs</c> and the Razor-generated C#, through
/// <see cref="PageCsvCellCensusTests.ProductSources"/>). Arm 1, everywhere: a <c>ToString("...")</c> call with ONE
/// argument, a string literal that is MACHINE-SHAPED (<see cref="IsMachineShaped"/>: it has <c>yyyy</c> and is
/// compact, <c>yyyyMM</c> or <c>HHmm</c>, or joins date and time with <c>T</c>, <c>_</c> or <c>-</c>), and an
/// interpolation hole with such a format clause outside an invariant call. Arm 2, inside every Excel-opened CSV
/// writer the K1 census lists (<see cref="PageCsvCellCensusTests.Writers"/>): any date format at all, because the
/// cell is read by Excel, not by a person in this culture. The fix is the invariant culture as a second argument,
/// or <c>FileNameStamp.Utc</c> for a UTC file stamp.</para>
///
/// <para><b>WHAT IT CANNOT SEE:</b> a format held in a constant or a variable, <c>ToString()</c> with no format,
/// and a display format (<c>yyyy-MM-dd HH:mm</c>) outside a CSV writer, which follows the UI culture by ruling R3.
/// Whether a literal is a DATE format is read from its characters; the call around it is read from the tree.</para>
///
/// <para><b>RED UNTIL STAGE A2:</b> the sites are product lines stage A2 owns (Pages/Settings.razor.cs
/// ExportAccessReviewReport and the file stamps), so the census is red at the A1 tip on exactly those.</para>
/// </summary>
public sealed class MachineReadDateFormatCensusTests
{
    private readonly ITestOutputHelper _out;

    public MachineReadDateFormatCensusTests(ITestOutputHelper output) => _out = output;

    internal sealed record Site(string File, int Line, string Member, string Arm, string Text)
    {
        /// <summary>The exemption key: file, member, arm, expression text. Never an ordinal.</summary>
        public string Key => File + "::" + Member + "::" + Arm + "::" + Text;

        public override string ToString() => $"{File}:{Line} [{Member}, {Arm}] `{Text}`";
    }

    /// <summary>Reviewed exceptions by <see cref="Site.Key"/>, with the reason. Empty at stage A1.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Exempt = new Dictionary<string, string>(StringComparer.Ordinal)
    {
    };

    internal static bool IsMachineShaped(string format) =>
        format.Contains("yyyy", StringComparison.Ordinal)
        && (format.Contains("yyyyMM", StringComparison.Ordinal) || format.Contains("HHmm", StringComparison.Ordinal)
            || format.Contains("ddTHH", StringComparison.Ordinal) || format.Contains("dd'T'HH", StringComparison.Ordinal)
            || format.Contains("dd_HH", StringComparison.Ordinal) || format.Contains("dd-HH", StringComparison.Ordinal));

    internal static bool IsADateFormat(string format) =>
        format.Contains("yy", StringComparison.Ordinal) || format.Contains("HH", StringComparison.Ordinal)
        || format.Contains("MMM", StringComparison.Ordinal) || format.Contains("MM-dd", StringComparison.Ordinal)
        || format.Contains("dd/MM", StringComparison.Ordinal) || format.Contains("MM/dd", StringComparison.Ordinal);

    private static string MemberOf(SyntaxNode node)
    {
        foreach (var a in node.Ancestors())
            switch (a)
            {
                case MethodDeclarationSyntax m: return m.Identifier.ValueText;
                case ConstructorDeclarationSyntax c: return c.Identifier.ValueText;
                case PropertyDeclarationSyntax p: return p.Identifier.ValueText;
                case FieldDeclarationSyntax f: return string.Join(",", f.Declaration.Variables.Select(v => v.Identifier.ValueText));
            }
        return "?";
    }

    private static bool InsideAnInvariantCall(SyntaxNode node)
    {
        foreach (var a in node.Ancestors())
        {
            if (a is MemberDeclarationSyntax) break;
            if (a is InvocationExpressionSyntax inv
                && (inv.ArgumentList.Arguments.Any(arg => !arg.Span.Contains(node.Span) && arg.ToString().Contains("InvariantCulture", StringComparison.Ordinal))
                    || inv.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Invariant" }))
                return true;
        }
        return false;
    }

    /// <summary>Every date format in <paramref name="scope"/> that <paramref name="isInScope"/> accepts and that is
    /// written with no culture: a one-argument <c>ToString(literal)</c>, or an interpolation format clause.</summary>
    internal static IEnumerable<Site> Scan(string path, SyntaxNode scope, string arm, Func<string, bool> isInScope)
    {
        foreach (var node in scope.DescendantNodes())
        {
            SyntaxNode? site = null;
            switch (node)
            {
                case InvocationExpressionSyntax inv when inv.ArgumentList.Arguments.Count == 1
                    && inv.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax literal
                    && literal.IsKind(SyntaxKind.StringLiteralExpression)
                    && isInScope(literal.Token.ValueText ?? ""):
                {
                    var name = inv.Expression switch
                    {
                        MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                        MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                        _ => "",
                    };
                    if (name == "ToString") site = inv.Parent is ConditionalAccessExpressionSyntax whole && whole.WhenNotNull == inv ? (SyntaxNode)whole : inv;
                    break;
                }
                case InterpolationSyntax hole when hole.FormatClause != null
                    && isInScope(hole.FormatClause.FormatStringToken.ValueText ?? "")
                    && !InsideAnInvariantCall(hole):
                    site = hole;
                    break;
            }
            if (site == null) continue;

            var line = site.SyntaxTree.GetMappedLineSpan(site.Span).StartLinePosition.Line + 1;
            var text = string.Join(" ", site.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (text.Length > 140) text = text.Substring(0, 140) + "...";
            yield return new Site(path, line, MemberOf(site), arm, text);
        }
    }

    private List<Site> Read()
    {
        var sources = PageCsvCellCensusTests.ProductSources(_out, out _);
        var found = new Dictionary<string, Site>(StringComparer.Ordinal);

        foreach (var (path, text, symbols) in sources)
            foreach (var root in PageCsvCellCensusTests.SyntaxRoots(path, text, symbols))
                foreach (var site in Scan(path, root, "machine-stamp", IsMachineShaped))
                    found[site.File + ":" + site.Line + ":" + site.Text] = site;

        var csv = PageCsvCellCensusTests.CsvWriterCensus.Over(sources);
        foreach (var row in PageCsvCellCensusTests.Writers.Where(kv => kv.Value.Consumer == PageCsvCellCensusTests.Consumer.Excel))
        {
            if (!csv.Writers.TryGetValue(row.Key, out var writer)) continue;
            var path = row.Key.Substring(0, row.Key.IndexOf("::", StringComparison.Ordinal));
            foreach (var decl in writer.Decls)
                foreach (var site in Scan(path, decl, "csv-cell", IsADateFormat))
                    found.TryAdd(site.File + ":" + site.Line + ":" + site.Text, site);
        }

        return found.Values.OrderBy(s => s.File, StringComparer.Ordinal).ThenBy(s => s.Line).ToList();
    }

    [Fact]
    public void Every_machine_read_date_is_written_with_the_invariant_culture()
    {
        var found = Read();
        var red = found.Where(s => !Exempt.ContainsKey(s.Key)).ToList();
        foreach (var s in found) _out.WriteLine((Exempt.ContainsKey(s.Key) ? "EXEMPT " : "RED    ") + s);
        _out.WriteLine($"machine-read date census: {found.Count} found, {red.Count} red, in {red.Select(s => s.File).Distinct().Count()} files");

        // Round A3-6 (ruling A36C-8): the same excuse as CssSvgInvariantCultureTests, through THE ONE RULE, community leg only.
        var stale = Exempt.Keys
            .Where(k => found.All(s => s.Key != k)
                && !(BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.ExcuseRazorPath(k.Substring(0, k.IndexOf("::", StringComparison.Ordinal)), _out)))
            .Select(k => "STALE EXEMPTION " + k).ToList();
        Assert.True(red.Count == 0 && stale.Count == 0,
            $"machine-read date census (K2, K1-G07): {red.Count} date(s) a machine reads follow the UI culture. Pass "
            + "CultureInfo.InvariantCulture, or use FileNameStamp.Utc for a UTC file stamp.\n"
            + string.Join("\n", red.Select(s => s.ToString()).Concat(stale)));
    }

    [Fact]
    public void Control_the_scanner_reports_a_bare_format_and_accepts_an_invariant_one()
    {
        const string source = @"
namespace Fx
{
    public class Page
    {
        public string Stamp(System.DateTime now)
        {
            var a = now.ToString(""yyyyMMdd_HHmmss"");
            var b = now.ToString(""yyyyMMdd_HHmmss"", System.Globalization.CultureInfo.InvariantCulture);
            var c = $""audit_{now:yyyyMMdd}.csv"";
            var d = string.Create(System.Globalization.CultureInfo.InvariantCulture, $""audit_{now:yyyyMMdd}.csv"");
            var e = now.ToString(""yyyy-MM-dd HH:mm"");
            var f = now.ToString(""yyyy-MM-ddTHH:mm:ssZ"");
            System.DateTime? g = now; var h = g?.ToString(""yyyy-MM-dd-HHmm"");
            return a + b + c + d + e + f + h;
        }
    }
}";
        var root = PageCsvCellCensusTests.SyntaxRoots("Fx/Page.cs", source, null).First();
        Scan("Fx/Page.cs", root, "machine-stamp", IsMachineShaped).Select(s => s.Text).Should().BeEquivalentTo(new[]
        {
            "now.ToString(\"yyyyMMdd_HHmmss\")", "{now:yyyyMMdd}", "now.ToString(\"yyyy-MM-ddTHH:mm:ssZ\")", "g?.ToString(\"yyyy-MM-dd-HHmm\")",
        });
        // Inside a CSV writer the display format counts too.
        Scan("Fx/Page.cs", root, "csv-cell", IsADateFormat).Select(s => s.Text).Should().Contain("now.ToString(\"yyyy-MM-dd HH:mm\")");
    }
}
