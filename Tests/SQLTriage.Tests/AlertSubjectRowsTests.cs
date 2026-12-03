/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using SQLTriage.Data;
using SQLTriage.Data.Findings;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.FixText;
using Xunit;
using Xunit.Abstractions;
using Edge = SQLTriage.Data.Services.AlertSubjectResolver.BlockingEdge;

namespace SQLTriage.Tests;

/// <summary>
/// A fired alert's subject is ROWS, and its sentence is composed from them (lane framework-m1-stage-a1-alert-rows,
/// invariants I1-I3 on <see cref="AlertSubject"/>). The constructor refuses a subject that is not rows; the item text
/// follows one rule; "+N more" counts from Total; and for every input the resolver text tests use, the composed
/// sentence is the one the resolvers printed before rows, byte for byte, with every row's label in it and every row
/// kind a contract kind. The expected strings here are COPIED from AlertSubjectResolverTextTests and
/// DeadlockReportParserTests, which still run unchanged through the *Sentence wrappers.
/// </summary>
public sealed class AlertSubjectRowsTests
{
    private readonly ITestOutputHelper _out;
    public AlertSubjectRowsTests(ITestOutputHelper output) => _out = output;

    private static FindingObject Db(string name, string measure = "", string? unit = null) => new(name, "", "", "database", measure, unit, "r");

    // ───────── I1: the one constructor ─────────

    [Fact]
    public void ZeroObjects_throws()
    {
        Assert.Throws<ArgumentException>(() => new AlertSubject(Array.Empty<FindingObject>(), 0, "h", null, null));
        Assert.Throws<ArgumentException>(() => new AlertSubject(null!, 0, "h", null, null));
    }

    [Fact]
    public void TotalBelowTheRowCount_throws()
        => Assert.Throws<ArgumentException>(() => new AlertSubject(new[] { Db("a"), Db("b") }, 1, "h", null, null));

    [Fact]
    public void NullHead_throws()
        => Assert.Throws<ArgumentNullException>(() => new AlertSubject(new[] { Db("a") }, 1, null!, null, null));

    [Fact]
    public void MoreRowsThanTheContractsMaxOffenders_throws()
    {
        var six = Enumerable.Range(1, OffenderContract.MaxOffenders + 1).Select(i => Db("d" + i)).ToList();
        Assert.Throws<ArgumentException>(() => new AlertSubject(six, six.Count, "h", null, null));
        Assert.Equal(OffenderContract.MaxOffenders, new AlertSubject(six.Take(OffenderContract.MaxOffenders).ToList(), 6, "h", null, null).Objects.Count);
    }

    [Fact]
    public void ThereIsExactlyOneConstructor_andNoSetter()
    {
        var ctors = typeof(AlertSubject).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.Single(ctors);
        Assert.All(typeof(AlertSubject).GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
            p => Assert.Null(p.SetMethod));
        Assert.False(typeof(AlertSubject).IsValueType);
        Assert.True(typeof(AlertSubject).IsSealed);
    }

    [Fact]
    public void TheRowsAreACopy_soTheCallersListCannotChangeTheSubject()
    {
        var list = new List<FindingObject> { Db("a") };
        var s = new AlertSubject(list, 1, "On ", null, null);
        list[0] = Db("b");
        Assert.Equal("a", s.Objects[0].Label);
        Assert.Equal("On a", s.Sentence);
    }

    // ───────── I2: the item text and the count ─────────

    [Fact]
    public void ItemText_labelAndMeasure_percentHasNoSpace_otherUnitsOne_noUnitNone()
    {
        Assert.Equal("db1 92.3%", AlertSubject.ItemText(Db("db1", "92.3", "percent"), AlertSubjectListing.LabelAndMeasure));
        Assert.Equal("db2 340 h", AlertSubject.ItemText(Db("db2", "340", "h"), AlertSubjectListing.LabelAndMeasure));
        Assert.Equal("db3 never", AlertSubject.ItemText(Db("db3", "never"), AlertSubjectListing.LabelAndMeasure));
        Assert.Equal("sqlt_load_logs 1560 VLFs", AlertSubject.ItemText(Db("sqlt_load_logs", "1560", "VLFs"), AlertSubjectListing.LabelAndMeasure));
        Assert.Equal("db1", AlertSubject.ItemText(Db("db1", "92.3", "percent"), AlertSubjectListing.Label));
        Assert.Equal("db1.dbo.T", AlertSubject.ItemText(new FindingObject("db1", "dbo", "T", "table", "", null, "r"), AlertSubjectListing.Label));
    }

    [Fact]
    public void PlusNMore_countsFromTotal_notFromTheRowsCarried()
    {
        var s = new AlertSubject(new[] { Db("a", "1", "percent"), Db("b", "2", "percent") }, 7, "Worst: ", null, null, AlertSubjectListing.LabelAndMeasure);
        Assert.Equal("Worst: a 1%, b 2%; +5 more", s.Sentence);

        // Past 280 characters with Total > rows: two 150-character labels do not fit together, so one is shown and the
        // other eight are counted (critic C9).
        var x = new string('x', 150);
        var y = new string('y', 150);
        var wide = new AlertSubject(new[] { Db(x), Db(y) }, 9, "Most: ", "!", null);
        _out.WriteLine(wide.Sentence);
        Assert.Equal("Most: " + x + "; +8 more!", wide.Sentence);

        // Total == rows: the three-argument composer's output, unchanged.
        var five = new[] { "a 9 VLFs", "b 8 VLFs", "c 7 VLFs", "d 6 VLFs", "e 5 VLFs" };
        Assert.Equal("Most VLFs: a 9 VLFs, b 8 VLFs, c 7 VLFs; +2 more", AlertSubjectResolver.WorstList("Most VLFs: ", five, null));
        Assert.Equal(AlertSubjectResolver.WorstList("Most VLFs: ", five, null), AlertSubjectResolver.WorstList("Most VLFs: ", five, null, five.Length));
    }

    [Fact]
    public void AnOverlongSingleRow_isCapped_andEndsWithAnEllipsis()
    {
        var s = new AlertSubject(new[] { new FindingObject("", "", new string('z', 600), "table", "", null, "r") }, 3, "H: ", null, null);
        Assert.True(s.Sentence.Length <= AlertSubjectResolver.MaxSentenceChars);
        Assert.EndsWith("...", s.Sentence);
    }

    [Fact]
    public void WithAdvice_keepsTheRowsAndTheSentence()
    {
        var s = new AlertSubject(new[] { Db("a") }, 2, "On ", ".", null);
        var w = s.WithAdvice("Do it.");
        Assert.Equal("Do it.", w.Advice);
        Assert.Equal(s.Sentence, w.Sentence);
        Assert.Equal(s.Total, w.Total);
        Assert.Same(s.Objects[0], w.Objects[0]);
    }

    // ───────── I3: byte identity with the sentences the resolvers printed before rows ─────────

    private static string Fixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        Assert.True(File.Exists(path), "HARNESS: fixture not copied to the test output: " + path);
        return File.ReadAllText(path);
    }

    /// <summary>The sentence equals the old string; every row's label is in it; head + shown items + "; +N more" +
    /// tail rebuilds it; every row kind is a contract kind.</summary>
    private void AssertRowsRebuild(AlertSubject? s, string expected)
    {
        Assert.NotNull(s);
        _out.WriteLine(s!.Sentence);
        Assert.Equal(expected, s.Sentence);
        var items = s.Objects.Select(o => AlertSubject.ItemText(o, s.Listing)).ToList();
        var shown = Enumerable.Range(1, Math.Min(AlertSubjectResolver.WorstShown, items.Count)).Reverse()
            .FirstOrDefault(n => expected == s.Head + string.Join(", ", items.Take(n))
                                 + (s.Total - n > 0 ? "; +" + (s.Total - n) + " more" : "") + (s.Tail ?? ""));
        Assert.True(shown > 0, $"head + items + tail does not rebuild \"{expected}\"");
        foreach (var o in s.Objects.Take(shown)) Assert.Contains(o.Label, s.Sentence);
        Assert.All(s.Objects, o => Assert.Contains(o.Kind, OffenderContract.Kinds));
    }

    [Fact]
    public void Blocking_bothResolverTextInputs_rebuildByteForByte()
    {
        var edges = new List<Edge> { new(90, 86, 90_400, "KEY: 7:72057594043760640 (8194443284a0)") };
        for (var sp = 91; sp <= 96; sp++) edges.Add(new Edge(sp, 90, 30_000 + sp, "KEY: 7:72057594043760640 (8194443284a0)"));
        var s = AlertSubjectResolver.BlockingSubject(AlertSubjectResolver.WorstHead(edges)!, "sqlt_load_shop", "sqlt_load_shop.dbo.HotRow");
        AssertRowsRebuild(s, "Head blocker SPID 86 (sqlt_load_shop) blocks 7 sessions (1 directly), longest 90 s, on sqlt_load_shop.dbo.HotRow");
        Assert.Equal(("86", "session", "7", "sessions"), (s.Objects[0].Object, s.Objects[0].Kind, s.Objects[0].Measure, s.Objects[0].Unit));

        var edges2 = new List<Edge> { new(60, 50, 5_000, "PAGE: 7:1:123"), new(61, 50, 4_000, "PAGE: 7:1:123"), new(70, 55, 9_000, "RID: 7:1:200:0") };
        AssertRowsRebuild(AlertSubjectResolver.BlockingSubject(AlertSubjectResolver.WorstHead(edges2)!, null, null),
            "Head blocker SPID 50 blocks 2 sessions, longest 5 s, on PAGE: 7:1:123; 1 other head blocker");
    }

    [Fact]
    public void Vlf_everyResolverTextInput_rebuildsByteForByte()
    {
        var rows = new List<(string, long)> { ("small", 12), ("sqlt_load_logs", 1560), ("SeedIdx2017", 69), ("mid", 700) };
        AssertRowsRebuild(AlertSubjectResolver.VlfSubject(rows, 500), "Most VLFs: sqlt_load_logs 1560 VLFs, mid 700 VLFs");
        AssertRowsRebuild(AlertSubjectResolver.VlfSubject(rows, 5000), "Most VLFs: sqlt_load_logs 1560 VLFs");
        AssertRowsRebuild(AlertSubjectResolver.VlfSubject(rows, null), "Most VLFs: sqlt_load_logs 1560 VLFs, mid 700 VLFs, SeedIdx2017 69 VLFs; +1 more");
        Assert.Null(AlertSubjectResolver.VlfSubject(new List<(string, long)>(), 500));
    }

    [Fact]
    public void Vlf_moreDatabasesThanMaxOffenders_sameSentenceAsTheOldComposer_andTotalCountsThemAll()
    {
        var rows = Enumerable.Range(1, 9).Select(i => ($"db{i}", 1000L - i)).ToList();
        var old = AlertSubjectResolver.WorstList("Most VLFs: ", rows.Select(r => $"{r.Item1} {r.Item2} VLFs").ToList(), null);
        var s = AlertSubjectResolver.VlfSubject(rows, 500)!;
        AssertRowsRebuild(s, old);
        Assert.Equal(OffenderContract.MaxOffenders, s.Objects.Count);
        Assert.Equal(9, s.Total);
    }

    [Fact]
    public void Deadlock_everyParserTestInput_rebuildsByteForByte()
    {
        var r22 = DeadlockReportParser.Parse(Fixture("deadlock-report-new2022-2026-10-14.xml"));
        var r17 = DeadlockReportParser.Parse(Fixture("deadlock-report-old2017-scrubbed-2026-10-14.xml"));
        AssertRowsRebuild(AlertSubjectResolver.DeadlockSubject(r22, null),
            "Last recorded deadlock on sqlt_fnto_scratch.dbo.DeadlockPair: SPID 78 (victim) vs SPID 133");
        AssertRowsRebuild(AlertSubjectResolver.DeadlockSubject(r17, null),
            "Last recorded deadlock on sqlt_load_shop.dbo.DeadlockPair: SPID 91 (victim) vs SPID 88");
        var withTime = AlertSubjectResolver.DeadlockSubject(r17, null, new DateTime(2026, 10, 13, 15, 53, 46, DateTimeKind.Utc));
        AssertRowsRebuild(withTime, "Last recorded deadlock (15:53:46 UTC) on sqlt_load_shop.dbo.DeadlockPair: SPID 91 (victim) vs SPID 88");
        Assert.Equal(("sqlt_load_shop", "dbo", "DeadlockPair", "table"), (withTime!.Objects[0].Database, withTime.Objects[0].Schema, withTime.Objects[0].Object, withTime.Objects[0].Kind));

        var noObj17 = DeadlockReportParser.Parse(Fixture("deadlock-report-old2017-scrubbed-2026-10-14.xml")
            .Replace("objectname=\"sqlt_load_shop.dbo.DeadlockPair\"", "", StringComparison.Ordinal));
        var inDb = AlertSubjectResolver.DeadlockSubject(noObj17, "sqlt_load_shop");
        AssertRowsRebuild(inDb, "Last recorded deadlock in database sqlt_load_shop: SPID 91 (victim) vs SPID 88");
        Assert.Equal("database", inDb!.Objects[0].Kind);

        var neither = AlertSubjectResolver.DeadlockSubject(noObj17, null);
        AssertRowsRebuild(neither, "Last recorded deadlock: SPID 91 (victim) vs SPID 88");
        Assert.Equal(("91", "session", "victim"), (neither!.Objects[0].Object, neither.Objects[0].Kind, neither.Objects[0].Reason));
        Assert.Equal("Last recorded deadlock: SPID ", neither.Head);
        Assert.Equal(" (victim) vs SPID 88", neither.Tail);

        var noObj22 = DeadlockReportParser.Parse(Fixture("deadlock-report-new2022-2026-10-14.xml")
            .Replace("objectname=\"sqlt_fnto_scratch.dbo.DeadlockPair\"", "", StringComparison.Ordinal));
        AssertRowsRebuild(AlertSubjectResolver.DeadlockSubject(noObj22, "other_db"),
            "Last recorded deadlock in database sqlt_fnto_scratch: SPID 78 (victim) vs SPID 133");

        foreach (var garbage in new[] { "", "not xml", "<event/>" })
            Assert.Null(AlertSubjectResolver.DeadlockSubject(DeadlockReportParser.Parse(garbage), "db"));
    }

    private static DeadlockReportProcess Proc(string spid, bool victim) =>
        new(spid, "", "", "", "", "", "", "", victim, "", "", "", "", null);

    private static DeadlockReportResource Res(string? name) => new("", "", "", "", "", "", name, "");

    [Fact]
    public void Deadlock_shapesTheParserTestsDoNotReach_matchTheOldComposer()
    {
        // No victim, three sessions, no object or database: "SPIDs a, b, c", the first SPID is the row.
        var none = new DeadlockReport(new List<DeadlockReportProcess> { Proc("5", false), Proc("6", false), Proc("7", false) }, new(), null);
        var s = AlertSubjectResolver.DeadlockSubject(none, null);
        AssertRowsRebuild(s, "Last recorded deadlock: SPIDs 5, 6, 7");
        Assert.Equal(("5", "in the deadlock"), (s!.Objects[0].Object, s.Objects[0].Reason));

        // Two victims, two others.
        var two = new DeadlockReport(new List<DeadlockReportProcess> { Proc("1", true), Proc("2", true), Proc("3", false), Proc("4", false) }, new(), null);
        AssertRowsRebuild(AlertSubjectResolver.DeadlockSubject(two, "db"), "Last recorded deadlock in database db: SPIDs 1, 2 (victim) vs SPIDs 3, 4");

        // Seven distinct objects, one not three-part: five rows, Total 7, the old composer's sentence; a non-three-part
        // name is the whole Object so its label is the printed text.
        var names = new[] { "a.dbo.T1", "a.dbo.T2", "a.dbo.T3", "a.dbo.T4", "a.dbo.T5", "a.dbo.T6", "weird.name" };
        var seven = new DeadlockReport(new List<DeadlockReportProcess> { Proc("9", true) }, names.Select(Res).ToList(), null);
        var many = AlertSubjectResolver.DeadlockSubject(seven, null)!;
        AssertRowsRebuild(many, AlertSubjectResolver.WorstList("Last recorded deadlock on ", names, ": SPID 9 (victim)"));
        Assert.Equal(OffenderContract.MaxOffenders, many.Objects.Count);
        Assert.Equal(7, many.Total);
        var weird = AlertSubjectResolver.DeadlockSubject(new DeadlockReport(new List<DeadlockReportProcess> { Proc("9", true) },
            new List<DeadlockReportResource> { Res("weird.name"), Res("a..b") }, null), null)!;
        Assert.Equal(("", "", "weird.name"), (weird.Objects[0].Database, weird.Objects[0].Schema, weird.Objects[0].Object));
        Assert.Equal(("", "", "a..b"), (weird.Objects[1].Database, weird.Objects[1].Schema, weird.Objects[1].Object));
    }

    [Fact]
    public void Deadlock_aBlankSpid_isNeverPrintedNorARow_andNoNonBlankSpidMeansNoSubject()
    {
        // ACCEPTED CHANGE (critic C12): before rows, a victim whose spid attribute was empty printed
        // "Last recorded deadlock: SPID  (victim) vs SPID 88". A blank SPID cannot be a row, so it is no longer printed.
        var blankVictim = new DeadlockReport(new List<DeadlockReportProcess> { Proc("", true), Proc("88", false) }, new(), null);
        AssertRowsRebuild(AlertSubjectResolver.DeadlockSubject(blankVictim, null), "Last recorded deadlock: SPIDs 88");
        // Before rows: "Last recorded deadlock: SPIDs , ". Now: no subject, so the alert fires exactly as it did with none.
        var allBlank = new DeadlockReport(new List<DeadlockReportProcess> { Proc("", true), Proc(" ", false) }, new(), null);
        Assert.Null(AlertSubjectResolver.DeadlockSubject(allBlank, null));
        Assert.Null(AlertSubjectResolver.DeadlockSentence(allBlank, null));
    }
}
