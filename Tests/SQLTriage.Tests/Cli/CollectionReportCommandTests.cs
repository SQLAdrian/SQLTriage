/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using SQLTriage.Cli;
using Xunit;

namespace SQLTriage.Tests.Cli;

/// <summary>
/// Lane collector-cadence-and-report, rows R1-R3 and R9 (CC7): <c>SQLTriage.exe --collection-report --out &lt;file&gt;</c>.
/// R1 writes ONE file and nothing else (the install folder and the output folder are listed before and after, names, sizes
/// and write times); R2 a missing --out or a folder that does not exist exits 2 and writes nothing; R3 another mode switch
/// beside it exits 2; R9 an existing --out file is overwritten.
/// </summary>
public sealed class CollectionReportCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crc-" + Guid.NewGuid().ToString("N"));
    private string Install => Path.Combine(_root, "install");
    private string OutDir => Path.Combine(_root, "out");

    public CollectionReportCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(Install, "config"));
        Directory.CreateDirectory(OutDir);
        File.WriteAllText(Path.Combine(Install, "config", "appsettings.json"), "{\"Blocking\": {\"DeadlockReadMinutes\": 30}}");
        File.WriteAllBytes(Path.Combine(Install, "governance-history.db"), new byte[2048]);
    }

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ } }

    private (int Exit, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var exit = CollectionReportCommand.Run(args, Install, DateTime.UtcNow, o, e);
        return (exit, o.ToString(), e.ToString());
    }

    [Fact]
    public void R1_writes_one_file_and_touches_nothing_else()
    {
        var installBefore = CollectionReportTests.Listing(Install);
        var outBefore = CollectionReportTests.Listing(OutDir);
        var target = Path.Combine(OutDir, "r.json");

        var (exit, o, e) = Run("--collection-report", "--out", target);

        Assert.True(exit == 0, e);
        Assert.Contains("collection-report OK", o);
        Assert.Equal(installBefore, CollectionReportTests.Listing(Install));
        Assert.Equal(outBefore.Count + 1, CollectionReportTests.Listing(OutDir).Count);
        var report = JsonNode.Parse(File.ReadAllText(target))!.AsObject();
        var deadlock = report["collectors"]!.AsArray().Select(n => n!.AsObject()).Single(c => (string?)c["name"] == "Deadlock read (system_health)");
        Assert.True((bool)deadlock["overridden"]!);
        Assert.Equal(1800, (int)deadlock["configuredSeconds"]!);
        Assert.Equal((byte)'{', File.ReadAllBytes(target)[0]);   // UTF-8 without a BOM
    }

    [Theory]
    [InlineData("--collection-report")]
    [InlineData("--collection-report", "--out")]
    [InlineData("--collection-report", "--out", "--service")]
    public void R2_without_out_exits_2_with_the_usage_line(params string[] args)
    {
        var before = CollectionReportTests.Listing(_root);
        var (exit, _, e) = Run(args);
        Assert.Equal(2, exit);
        Assert.Contains(CollectionReportCommand.UsageLine, e);
        Assert.Equal(before, CollectionReportTests.Listing(_root));
    }

    [Fact]
    public void R2_an_out_folder_that_does_not_exist_exits_2_and_writes_nothing()
    {
        var before = CollectionReportTests.Listing(_root);
        var (exit, _, e) = Run("--collection-report", "--out", Path.Combine(_root, "no-such-folder", "r.json"));
        Assert.Equal(2, exit);
        Assert.Contains("does not exist", e);
        Assert.Equal(before, CollectionReportTests.Listing(_root));
    }

    [Theory]
    [InlineData("--service")]
    [InlineData("--server")]
    [InlineData("--audit")]
    [InlineData("--import")]
    [InlineData("--verify-free-bundle")]
    public void R3_another_mode_switch_beside_it_exits_2(string other)
    {
        var target = Path.Combine(OutDir, "r.json");
        var (exit, _, e) = Run("--collection-report", "--out", target, other);
        Assert.Equal(2, exit);
        Assert.Contains(CollectionReportCommand.UsageLine, e);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void R9_an_existing_out_file_is_overwritten()
    {
        var target = Path.Combine(OutDir, "r.json");
        File.WriteAllText(target, "old content that is not json");
        var (exit, _, _) = Run("--collection-report", "--out", target);
        Assert.Equal(0, exit);
        Assert.Equal("sqltriage-collection-report/1", (string?)JsonNode.Parse(File.ReadAllText(target))!["schema"]);
        Assert.Contains("overwritten", CollectionReportCommand.UsageLine);
        Assert.Contains("--collection-report", SQLTriage.Program.Usage);
    }
}
