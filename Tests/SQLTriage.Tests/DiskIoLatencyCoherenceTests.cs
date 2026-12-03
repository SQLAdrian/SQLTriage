/* In the name of God, the Merciful, the Compassionate */
using System.Collections.Generic;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using DiskIoPage = SQLTriage.Pages.DiskIo;

namespace SQLTriage.Tests;

public class DiskIoLatencyCoherenceTests
{
    private static LiveTileRules DefaultLatencyRules() => new(
        Loaded: true,
        LearnedLimits: false,
        LatencyRead: new LiveTileAlert("disk_io_latency_read", "Disk Read Latency", true, 20, 50, "greater_than"),
        LatencyWrite: new LiveTileAlert("disk_io_latency_write", "Disk Write Latency", true, 20, 50, "greater_than"),
        SpaceLow: null,
        AgSyncBehind: null,
        AgRedoQueue: null);

    [Fact]
    public void ApplyVfsDeltas_UsesLiveTileMathAndSkipsCounterResets()
    {
        var files = new List<DiskIoService.FileRow>
        {
            new() { DatabaseId = 5, FileId = 1, DatabaseName = "AppDb", LogicalName = "AppDb_Data" },
            new() { DatabaseId = 6, FileId = 1, DatabaseName = "ResetDb", LogicalName = "ResetDb_Data" },
        };
        var s1 = new List<LiveFileCounters>
        {
            new(5, 1, 100, 50, 1024, 2048, 400, 200, null),
            new(6, 1, 500, 100, 4096, 4096, 1000, 500, null),
        };
        var s2 = new List<LiveFileCounters>
        {
            new(5, 1, 120, 60, 3072, 4096, 800, 800, null),
            new(6, 1, 10, 5, 128, 64, 10, 5, null),
        };

        DiskIoService.ApplyVfsDeltas(files, s1, s2, 5.0);

        Assert.Equal(20, files[0].DeltaReads);
        Assert.Equal(10, files[0].DeltaWrites);
        Assert.Equal(2048, files[0].DeltaReadBytes);
        Assert.Equal(2048, files[0].DeltaWriteBytes);
        Assert.Equal(20.0, files[0].AvgReadStallMs, 3);
        Assert.Equal(60.0, files[0].AvgWriteStallMs, 3);
        Assert.Equal(5.0, files[0].SampleWindowSeconds);

        // Counter reset file must not produce negative deltas
        Assert.Equal(0, files[1].DeltaReads);
        Assert.Equal(0, files[1].DeltaWrites);
        Assert.Equal(0.0, files[1].SampleWindowSeconds);
    }

    [Fact]
    public void HeatVarForFile_AlignsWithLiveTileLayoutThresholdsAndDisabledState()
    {
        var rules = DefaultLatencyRules();

        Assert.Equal("--hot-cold", DiskIoPage.HeatVarForFile(null, null, rules));
        Assert.Equal("--hot-mid", DiskIoPage.HeatVarForFile(12.0, 12.0, rules));
        Assert.Equal("--hot-warm", DiskIoPage.HeatVarForFile(25.0, 5.0, rules));
        Assert.Equal("--hot-warm", DiskIoPage.HeatVarForFile(5.0, 25.0, rules));
        Assert.Equal("--hot-hot", DiskIoPage.HeatVarForFile(55.0, 5.0, rules));
        Assert.Equal("--hot-hot", DiskIoPage.HeatVarForFile(5.0, 55.0, rules));

        var disabled = rules with
        {
            LatencyRead = rules.LatencyRead! with { Enabled = false },
            LatencyWrite = rules.LatencyWrite! with { Enabled = false },
        };
        // K7c, W3-02 (lane antigravity-waves-1-7-land): a measure whose alert is off is NOT JUDGED, so it takes the neutral
        // colour, never a judged one. Until then this read "--hot-mid".
        Assert.Equal("--hot-cold", DiskIoPage.HeatVarForFile(100.0, 100.0, disabled));
    }
}
