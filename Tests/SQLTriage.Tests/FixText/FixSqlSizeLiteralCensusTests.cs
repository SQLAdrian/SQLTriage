/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.Collections.Generic;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services.FixText;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.FixText;

/// <summary>
/// INV-1 and INV-2 (lane growth-sql-fractional-mb, B5-4): every SIZE = and fixed FILEGROWTH = literal in a T-SQL
/// statement or rollback emitted by <see cref="ObjectFixComposer"/> is an integer followed by MB or KB (or % for a
/// percent growth), produced by the single writer SqlSizeLiteral (which replaces GrowthSql and TempdbSql). The regex
/// extraction below reads statement and rollback TEXT as a tripwire for a new statement shape; the guarantee is the
/// one writer.
/// </summary>
public sealed class FixSqlSizeLiteralCensusTests
{
    private readonly ITestOutputHelper _out;
    public FixSqlSizeLiteralCensusTests(ITestOutputHelper output) => _out = output;

    private static readonly Regex Clause = new(@"\b(?<k>SIZE|FILEGROWTH) = (?<v>[^,);\r\n]+)", RegexOptions.CultureInvariant);
    private static readonly Regex ValidLiteral = new(@"^\d+(MB|KB|%)$", RegexOptions.CultureInvariant);

    private static IReadOnlyList<(string Key, string Value)> Extract(ObjectFix fix)
    {
        var list = new List<(string Key, string Value)>();
        foreach (var text in new[] { fix.Statement, fix.Rollback })
        {
            if (string.IsNullOrEmpty(text)) continue;
            foreach (Match m in Clause.Matches(text))
                list.Add((m.Groups["k"].Value, m.Groups["v"].Value));
        }
        return list;
    }

    private static ObjectFix ComposeOk(FixSubject subject, ServerTraits? traits = null)
    {
        var o = ObjectFixComposer.Compose(subject, traits ?? ObjectFixComposerTests.Enterprise2022RgOff);
        Assert.True(o.Fix is not null, "expected a fix, got: " + o.Unavailable);
        return o.Fix!;
    }

    [Fact]
    public void Fractional_inputs_emit_only_integer_mb_or_kb_size_and_filegrowth_literals()
    {
        var cases = new (string Name, FixSubject Subject)[]
        {
            ("LogGrowth fractional", new LogGrowthSubject("AppDb", "AppDb_log", "FULL", "LOG_BACKUP", 1500, 800.5m, 12.5m, false, null)),
            ("FileAutogrowth fractional 800", ObjectFixComposerTests.AutogrowthSample(size: 800m, percent: false, pct: null, mb: 12.5m)),
            ("FileAutogrowth fractional 800.5", ObjectFixComposerTests.AutogrowthSample(size: 800.5m, percent: false, pct: null, mb: 12.5m)),
            ("TempdbFiles fractional target and rollback", ObjectFixComposerTests.TempdbSample(8, true, false,
                ObjectFixComposerTests.TFile(1, size: 520.5m, growthMb: 12.5m),
                ObjectFixComposerTests.TFile(2, size: 520.5m, growthMb: 12.5m),
                ObjectFixComposerTests.TFile(3, size: 520.5m, growthMb: 12.5m),
                ObjectFixComposerTests.TFile(4, size: 520.5m, growthMb: 64m))),
            ("TempdbFiles fractional captured growth", ObjectFixComposerTests.TempdbSample(8, true, false,
                ObjectFixComposerTests.TFile(1, size: 520.5m, growthMb: 64m),
                ObjectFixComposerTests.TFile(2, size: 520.5m, growthMb: 64m),
                ObjectFixComposerTests.TFile(3, size: 520.5m, growthMb: 64m),
                ObjectFixComposerTests.TFile(4, size: 256.5m, startup: 256.5m, growthMb: 12.5m))),
        };

        foreach (var (name, subject) in cases)
        {
            var fix = ComposeOk(subject);
            _out.WriteLine($"{name} rollback:\n{fix.Rollback}");
            var extracted = Extract(fix);
            Assert.NotEmpty(extracted);
            foreach (var (key, value) in extracted)
            {
                _out.WriteLine($"{name}: {key} = {value}");
                Assert.Matches(ValidLiteral, value);
            }
        }
    }

    [Fact]
    public void Whole_mb_inputs_emit_the_existing_whole_mb_literals()
    {
        var logFix = ComposeOk(new LogGrowthSubject("AppDb", "AppDb_log", "FULL", "LOG_BACKUP", 1100, 1098m, 512m, false, null), ObjectFixComposerTests.Standard2019);
        Assert.EndsWith("SIZE = 1536MB, FILEGROWTH = 512MB);", logFix.Statement);
        Assert.Contains("ALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_log', FILEGROWTH = 512MB);", logFix.Rollback);

        var fileFix = ComposeOk(ObjectFixComposerTests.AutogrowthSample(size: 5000m, percent: false, pct: null, mb: 1m), ObjectFixComposerTests.Standard2019);
        Assert.Equal("ALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_data', FILEGROWTH = 512MB);", fileFix.Statement);
        Assert.Contains("ALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_data', FILEGROWTH = 1MB);", fileFix.Rollback);

        var tempdbFix = ComposeOk(ObjectFixComposerTests.TempdbSample());
        Assert.Contains("SIZE = 520MB, FILEGROWTH = 512MB);", tempdbFix.Statement);

        foreach (var (name, fix) in new[] { ("LogGrowth whole", logFix), ("FileAutogrowth whole", fileFix), ("TempdbFiles whole", tempdbFix) })
        {
            var extracted = Extract(fix);
            Assert.NotEmpty(extracted);
            foreach (var (key, value) in extracted)
            {
                _out.WriteLine($"{name}: {key} = {value}");
                Assert.Matches(ValidLiteral, value);
            }
        }
    }

    [Fact]
    public void Rollback_growth_conversions_match_the_single_writer_rule()
    {
        var log125 = ComposeOk(new LogGrowthSubject("AppDb", "AppDb_log", "FULL", "LOG_BACKUP", 1500, 800m, 12.5m, false, null));
        Assert.Contains("-- The audit read a fixed growth of 12.5 MB.\nALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_log', FILEGROWTH = 12800KB);", log125.Rollback);

        var log05 = ComposeOk(new LogGrowthSubject("AppDb", "AppDb_log", "SIMPLE", "NOTHING", 1500, 800m, 0.5m, false, null));
        Assert.Contains("-- The audit read a fixed growth of 512 KB.\nALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_log', FILEGROWTH = 512KB);", log05.Rollback);

        var log1001 = ComposeOk(new LogGrowthSubject("AppDb", "AppDb_log", "FULL", "LOG_BACKUP", 1500, 800m, 1.001m, false, null));
        Assert.Contains("ALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_log', FILEGROWTH = 1025KB);", log1001.Rollback);

        var log512 = ComposeOk(new LogGrowthSubject("AppDb", "AppDb_log", "FULL", "LOG_BACKUP", 1500, 800m, 512m, false, null));
        Assert.Contains("-- The audit read a fixed growth of 512 MB.\nALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_log', FILEGROWTH = 512MB);", log512.Rollback);

        var log0 = ComposeOk(new LogGrowthSubject("AppDb", "AppDb_log", "FULL", "LOG_BACKUP", 1500, 800m, 0m, false, null));
        Assert.Contains("ALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_log', FILEGROWTH = 0MB);", log0.Rollback);

        var file125 = ComposeOk(ObjectFixComposerTests.AutogrowthSample(size: 800m, percent: false, pct: null, mb: 12.5m));
        Assert.Contains("-- The audit read a fixed growth of 12.5 MB.\nALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_data', FILEGROWTH = 12800KB);", file125.Rollback);

        var file05 = ComposeOk(ObjectFixComposerTests.AutogrowthSample(size: 800m, percent: false, pct: null, mb: 0.5m));
        Assert.Contains("-- The audit read a fixed growth of 512 KB.\nALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_data', FILEGROWTH = 512KB);", file05.Rollback);

        var file1001 = ComposeOk(ObjectFixComposerTests.AutogrowthSample(size: 800m, percent: false, pct: null, mb: 1.001m));
        Assert.Contains("ALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_data', FILEGROWTH = 1025KB);", file1001.Rollback);
    }
}
