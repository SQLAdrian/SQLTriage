/* In the name of God, the Merciful, the Compassionate */
using System;
using System.IO;
using System.Linq;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public class AppSideCpuRingShredTests
{
    private const string SampleRecord1 =
        "<Record id=\"1\"><SchedulerMonitorEvent><SystemHealth><SystemIdle>70</SystemIdle><ProcessUtilization>20</ProcessUtilization></SystemHealth></SchedulerMonitorEvent></Record>";

    private const string SampleRecord2 =
        "<Record id=\"2\"><SchedulerMonitorEvent><SystemHealth><SystemIdle>50</SystemIdle><ProcessUtilization>40</ProcessUtilization></SystemHealth></SchedulerMonitorEvent></Record>";

    [Theory]
    [InlineData("Data/HealthCheckService.cs")]
    [InlineData("Data/Services/ConsolidationAnalysisService.cs")]
    [InlineData("Data/Services/PowerEstimateService.cs")]
    public void RingBufferCpuReaders_DoNotShredXmlOnSqlServer(string relPath)
    {
        var source = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, relPath));

        Assert.DoesNotContain("CONVERT(xml", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ProcessUtilization)[1]", source, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CpuRingRecord.TryParse", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ConsolidationAndPowerHelpers_ParseRingRecordsAppSide()
    {
        Assert.Equal(30, ConsolidationAnalysisService.AverageCpuPercent(new[] { SampleRecord1, "not-xml", SampleRecord2 }));
        Assert.Equal(0, ConsolidationAnalysisService.AverageCpuPercent(Array.Empty<string?>()));

        var metrics = PowerEstimateService.ComputeCpuMetrics(new[] { SampleRecord1, null, SampleRecord2 });
        Assert.Equal(40.0, metrics.HostBusyPct);
        Assert.Equal(30.0, metrics.SqlCpuPct);
        Assert.True(metrics.CpuHistoryOk);

        var empty = PowerEstimateService.ComputeCpuMetrics(new[] { "invalid" });
        Assert.Equal(0.0, empty.HostBusyPct);
        Assert.Equal(0.0, empty.SqlCpuPct);
        Assert.False(empty.CpuHistoryOk);
    }

    /// <summary>
    /// W3-12 (lane antigravity-waves-1-7-land, class K3): the server-side form assigned the average to a
    /// <c>decimal(9,2)</c>, which rounds a half AWAY from zero; <c>Math.Round(x, 2)</c> rounds it to even. An average of
    /// exactly 0.125 (one busy percent over eight records; 0.125 is exact in binary) is 0.13 by the old rule and 0.12 by
    /// banker's rounding. The app-side form keeps the old figure.
    /// </summary>
    [Fact]
    public void PowerEstimate_rounds_a_half_away_from_zero_as_the_server_side_decimal_did()
    {
        static string Record(int idle, int process) =>
            "<Record id=\"1\"><SchedulerMonitorEvent><SystemHealth><SystemIdle>" + idle + "</SystemIdle><ProcessUtilization>" + process
            + "</ProcessUtilization></SystemHealth></SchedulerMonitorEvent></Record>";

        var records = Enumerable.Repeat(Record(100, 0), 7).Append(Record(99, 1)).ToList();
        var metrics = PowerEstimateService.ComputeCpuMetrics(records);

        Assert.True(metrics.CpuHistoryOk);
        Assert.Equal(0.13, metrics.SqlCpuPct);
        Assert.Equal(0.13, metrics.HostBusyPct);
    }
}
