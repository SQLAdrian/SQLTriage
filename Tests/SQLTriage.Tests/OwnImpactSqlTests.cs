/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Linq;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane service-heavy-collectors-cadence-and-history-size, Part G (meta BRIEF-2026-11-23-own-impact-part-g.md, critic rulings C1-18
/// and C2-06). TRIPWIRES ON TEXT, not the guarantee: they read the characters of <see cref="OwnImpactSql"/>'s consts. The
/// guarantee for the program-name rule is the app's own re-filter (OwnImpactMathTests.Only_SQLTriage_program_names_are_counted);
/// the no-object rule is held by these and by review.
/// </summary>
public sealed class OwnImpactSqlTests
{
    private static readonly (string Name, string Text)[] Consts =
    {
        (nameof(OwnImpactSql.Sample), OwnImpactSql.Sample),
        (nameof(OwnImpactSql.SampleSets), OwnImpactSql.SampleSets),
        (nameof(OwnImpactSql.StatementStats), OwnImpactSql.StatementStats),
    };

    /// <summary>C1-18 test (1): the T-SQL rule is exactly the twin of IsSqlTriageApp (equal to SQLTriage, or starting
    /// SQLTriage-), in both result sets that filter sessions. A TRIPWIRE on text.</summary>
    [Fact]
    public void The_program_name_rule_is_the_twin_of_IsSqlTriageApp()
    {
        Assert.Equal("s.program_name = N'SQLTriage' OR s.program_name LIKE N'SQLTriage-%'", OwnImpactSql.ProgramNameRule);
        Assert.Equal(2, Regex.Matches(OwnImpactSql.SampleSets, Regex.Escape(OwnImpactSql.ProgramNameRule)).Count);
        Assert.DoesNotContain("LIKE N'SQLTriage%'", OwnImpactSql.SampleSets, StringComparison.Ordinal);
        Assert.Equal("SQLTriage", LiveSampleMath.OwnApplicationName);
        Assert.True(LiveSampleMath.IsSqlTriageApp(OwnImpactSql.ApplicationName), "the sampler's own name must be a SQLTriage name (I3)");
        Assert.Equal("SQLTriage-OwnImpact", OwnImpactSql.ApplicationName);
    }

    /// <summary>C2-06: neither const creates, alters or drops anything, selects INTO anything, or runs any EXEC other than
    /// sys.sp_executesql. A TRIPWIRE on text (whole words, any case).</summary>
    [Fact]
    public void No_const_creates_alters_drops_or_selects_into_anything()
    {
        foreach (var (name, text) in Consts)
        {
            foreach (var word in new[] { "CREATE", "ALTER", "DROP", "INTO", "INSERT", "UPDATE", "DELETE", "MERGE", "TRUNCATE" })
                Assert.False(Regex.IsMatch(text, $@"\b{word}\b", RegexOptions.IgnoreCase), $"{name} contains {word}");
            foreach (Match m in Regex.Matches(text, @"\bEXEC(UTE)?\b\s+(\S+)", RegexOptions.IgnoreCase))
                Assert.Equal("sys.sp_executesql", m.Groups[2].Value.TrimEnd(';'));
            Assert.DoesNotContain("#", text, StringComparison.Ordinal);   // no temp table
        }
        Assert.Contains("EXEC sys.sp_executesql @sets", OwnImpactSql.Sample, StringComparison.Ordinal);
    }

    /// <summary>C1-03: result set 1 reads no DMV, and the sets that do run only behind the edition, version and permission
    /// test.</summary>
    [Fact]
    public void Result_set_1_reads_no_DMV_and_guards_the_rest()
    {
        var beforeIf = OwnImpactSql.Sample.Substring(0, OwnImpactSql.Sample.IndexOf("IF @ee", StringComparison.Ordinal));
        Assert.DoesNotContain("sys.dm_", beforeIf, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IF @ee <> 5 AND @major >= 13 AND @can = 1 EXEC sys.sp_executesql @sets;", OwnImpactSql.Sample, StringComparison.Ordinal);
        Assert.Contains("process_kernel_time_ms + i.process_user_time_ms", OwnImpactSql.SampleSets, StringComparison.Ordinal);
        Assert.Contains("i.sqlserver_start_time, i.cpu_count FROM sys.dm_os_sys_info i;", OwnImpactSql.SampleSets, StringComparison.Ordinal);   // SB-11, set 2
    }

    /// <summary>S3b (GR-5, amends SB-2): on SQL Server 2022 and later (major 16) can_read needs BOTH VIEW SERVER PERFORMANCE
    /// STATE and VIEW SERVER SECURITY STATE; before 2022 it needs VIEW SERVER STATE. Without them the batch's IF skips sets 2-4,
    /// so the login gets the hourly standing reason, never a per-minute SQL error. A TRIPWIRE on text; the gate runs the batch
    /// on OLD2017 (GR-8).</summary>
    [Fact]
    public void S3b_on_2022_and_later_can_read_needs_performance_and_security_state()
    {
        var can = OwnImpactSql.Sample.Substring(OwnImpactSql.Sample.IndexOf("DECLARE @can", StringComparison.Ordinal));
        can = can.Substring(0, can.IndexOf(";\n", StringComparison.Ordinal));
        Assert.Equal("DECLARE @can int = CASE WHEN @major >= 16 THEN CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER PERFORMANCE STATE') = 1 "
            + "AND HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER SECURITY STATE') = 1 THEN 1 ELSE 0 END "
            + "WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE') = 1 THEN 1 ELSE 0 END", can);
        Assert.Equal(OwnImpactMath.ReasonNeedsPermission, OwnImpactMath.StandingReason(3, 16, canRead: false));
    }

    /// <summary>C2-06: the statement-stats read writes only parameter NAMES into its text, N from 1 to 256.</summary>
    [Fact]
    public void Statement_stats_writes_only_parameter_names_for_1_to_256_handles()
    {
        Assert.Equal(256, OwnImpactSql.MaxHandles);
        Assert.Contains("JOIN (VALUES (@h0)) v(h)", OwnImpactSql.StatementStatsFor(1), StringComparison.Ordinal);
        var all = OwnImpactSql.StatementStatsFor(256);
        Assert.Equal(256, Regex.Matches(all, @"\(@h\d+\)").Count);
        Assert.Contains("(@h255)", all, StringComparison.Ordinal);
        Assert.DoesNotContain("0x", all, StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => OwnImpactSql.StatementStatsFor(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => OwnImpactSql.StatementStatsFor(257));
    }

    /// <summary>SB-9 census (SB9-f): the statement-stats text set has EXACTLY 9 members (buckets 1, 2, 4 ... 256), enumerated
    /// by calling the builder for every handle count 1 to 256, not by a regex over the text.</summary>
    [Fact]
    public void SB9_statement_stats_has_exactly_9_texts_for_1_to_256_handles()
    {
        var texts = Enumerable.Range(1, OwnImpactSql.MaxHandles).Select(OwnImpactSql.StatementStatsFor).Distinct(StringComparer.Ordinal).ToList();
        Assert.Equal(9, texts.Count);
        var buckets = Enumerable.Range(1, OwnImpactSql.MaxHandles).Select(OwnImpactSql.HandleBucket).Distinct().OrderBy(b => b);
        Assert.Equal(new[] { 1, 2, 4, 8, 16, 32, 64, 128, 256 }, buckets);
    }

    /// <summary>SB9-b..SB9-f: the parameter values are the handles, then NULL fillers to the next power of two; a NULL filler
    /// matches no row because the join is an equality (<c>qs.sql_handle = v.h</c>, never true for NULL).</summary>
    [Theory]
    [InlineData(1, 1)]      // SB9-b: no filler
    [InlineData(3, 4)]      // SB9-c: one NULL filler
    [InlineData(5, 8)]
    [InlineData(129, 256)]
    [InlineData(256, 256)]  // SB9-d: no filler
    public void SB9_handles_are_padded_with_null_fillers_to_the_next_power_of_two(int count, int bucket)
    {
        var handles = Enumerable.Range(0, count).Select(i => new byte[] { 2, 0, (byte)(i >> 8), (byte)i }).ToList();
        var padded = OwnImpactSql.PaddedHandles(handles);
        Assert.Equal(bucket, padded.Count);
        Assert.Equal(handles, padded.Take(count));
        Assert.All(padded.Skip(count), h => Assert.Null(h));
        var text = OwnImpactSql.StatementStatsFor(count);
        Assert.Equal(bucket, Regex.Matches(text, @"\(@h\d+\)").Count);
        Assert.Contains("ON qs.sql_handle = v.h", text, StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => OwnImpactSql.PaddedHandles(Array.Empty<byte[]>()));   // SB9-a: no read for 0
    }
}
