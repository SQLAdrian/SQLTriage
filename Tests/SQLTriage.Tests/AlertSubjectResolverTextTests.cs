/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Generic;
using SQLTriage.Data.Services;
using Xunit;
using Edge = SQLTriage.Data.Services.AlertSubjectResolver.BlockingEdge;

namespace SQLTriage.Tests;

/// <summary>
/// The pure halves of the alert subject resolvers (lane findings-name-the-object, 2026-10-14): the head-blocker choice
/// and its sentence (which must use BlockingChainCount, INV-1), the wait-resource parse, the VLF list and the deadlock SQL
/// choice. The SQL halves are exercised live by AlertSubjectLiveTests and parsed by AlertSubjectResolverSqlTests.
/// </summary>
public sealed class AlertSubjectResolverTextTests
{
    [Fact]
    public void P04Shape_idleHeadInOpenTransaction_isNamedWithItsDatabaseChainAndObject()
    {
        // 86 (idle, no request row) blocks 90; 90 blocks 91..96. So 86 blocks 7 sessions, 1 directly.
        var edges = new List<Edge> { new(90, 86, 90_400, "KEY: 7:72057594043760640 (8194443284a0)") };
        for (var s = 91; s <= 96; s++) edges.Add(new Edge(s, 90, 30_000 + s, "KEY: 7:72057594043760640 (8194443284a0)"));
        var head = AlertSubjectResolver.WorstHead(edges)!;
        Assert.Equal(86, head.Spid);
        Assert.Equal(7, head.Total);
        Assert.Equal(1, head.Direct);
        Assert.Equal(90_400, head.LongestWaitMs);
        Assert.Equal("KEY: 7:72057594043760640 (8194443284a0)", head.WaitResource);
        Assert.Equal(0, head.OtherHeads);
        Assert.Equal("Head blocker SPID 86 (sqlt_load_shop) blocks 7 sessions (1 directly), longest 90 s, on sqlt_load_shop.dbo.HotRow",
            AlertSubjectResolver.BlockingSentence(head, "sqlt_load_shop", "sqlt_load_shop.dbo.HotRow"));
    }

    [Fact]
    public void UnresolvableObject_printsTheRawWaitResource_andOtherHeadsAreCounted()
    {
        var edges = new List<Edge>
        {
            new(60, 50, 5_000, "PAGE: 7:1:123"), new(61, 50, 4_000, "PAGE: 7:1:123"),
            new(70, 55, 9_000, "RID: 7:1:200:0"),
        };
        var head = AlertSubjectResolver.WorstHead(edges)!;
        Assert.Equal(50, head.Spid);   // two sessions beneath beats one, whatever the wait
        Assert.Equal(1, head.OtherHeads);
        Assert.Equal("Head blocker SPID 50 blocks 2 sessions, longest 5 s, on PAGE: 7:1:123; 1 other head blocker",
            AlertSubjectResolver.BlockingSentence(head, null, null));
    }

    [Fact]
    public void APureCycle_hasNoHead_andNothingIsNamed()
        => Assert.Null(AlertSubjectResolver.WorstHead(new List<Edge> { new(1, 2, 10, null), new(2, 1, 10, null) }));

    [Theory]
    [InlineData("KEY: 7:72057594043760640 (8194443284a0)", 7, 72057594043760640L, null)]
    [InlineData("OBJECT: 15:66099276:0 ", 15, null, 66099276)]
    [InlineData("TAB: 5:245575913:0", 5, null, 245575913)]
    public void WaitResource_KeyAndObject_areParsed(string w, int db, long? hobt, int? obj)
    {
        var p = AlertSubjectResolver.ParseWaitResource(w);
        Assert.NotNull(p);
        Assert.Equal(db, p!.Value.DbId);
        Assert.Equal(hobt, p.Value.Hobt);
        Assert.Equal(obj, p.Value.ObjectId);
    }

    [Theory]
    [InlineData("PAGE: 7:1:123")]
    [InlineData("RID: 7:1:200:0")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("garbage")]
    public void WaitResource_withNoHobtOrObjectId_isNotParsed(string? w) => Assert.Null(AlertSubjectResolver.ParseWaitResource(w));

    [Fact]
    public void Vlf_listsTheDatabasesOverTheWarning_worstFirst_elseTheWorstOne()
    {
        var rows = new List<(string, long)> { ("small", 12), ("sqlt_load_logs", 1560), ("SeedIdx2017", 69), ("mid", 700) };
        Assert.Equal("Most VLFs: sqlt_load_logs 1560 VLFs, mid 700 VLFs", AlertSubjectResolver.VlfSentence(rows, 500));
        Assert.Equal("Most VLFs: sqlt_load_logs 1560 VLFs", AlertSubjectResolver.VlfSentence(rows, 5000));
        Assert.Equal("Most VLFs: sqlt_load_logs 1560 VLFs, mid 700 VLFs, SeedIdx2017 69 VLFs; +1 more", AlertSubjectResolver.VlfSentence(rows, null));
        Assert.Null(AlertSubjectResolver.VlfSentence(new List<(string, long)>(), 500));
    }

    [Theory]
    [InlineData("16.00.1000.6", true)]
    [InlineData("14.00.3456.2", true)]
    [InlineData("13.00.5026.0", false)]
    [InlineData(null, false)]
    public void DeadlockSql_usesTheTimestampColumnOnlyFrom2017(string? version, bool uses2017)
        => Assert.Equal(uses2017 ? AlertSubjectResolver.DeadlockSql2017 : AlertSubjectResolver.DeadlockSqlPre2017,
            AlertSubjectResolver.DeadlockSqlFor(version));
}
