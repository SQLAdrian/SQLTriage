/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Behaviour tests for <see cref="BenchmarkCsv"/> (INV-2, lane benchmark-csv-drops-backslash).
/// Verifies RFC 4180 CSV generation, quote escaping, server names with backslashes/commas/backticks.
/// </summary>
public sealed class BenchmarkCsvTests
{
    [Fact]
    public void Exact_documented_output_matches_spec()
    {
        var servers = new[] { @"MSI\OLD2017", @"MSI\NEW2022" };
        var row = new BenchmarkCsv.BenchmarkCsvRow(
            MetricLabel: "Batch \"requests\"/sec",
            Unit: "count",
            Values: new Dictionary<string, double>
            {
                { @"MSI\OLD2017", 1.5 },
                { @"MSI\NEW2022", 2.0 }
            });

        var csv = BenchmarkCsv.Build(servers, new[] { row });

        var expected = "Metric,\"MSI\\OLD2017\",\"MSI\\NEW2022\"\r\n" +
                       "\"Batch \"\"requests\"\"/sec (count)\",1.50,2.00\r\n";

        Assert.Equal(expected, csv);
    }

    [Fact]
    public void Server_name_with_comma_stays_one_field()
    {
        var servers = new[] { "a,b" };
        var row = new BenchmarkCsv.BenchmarkCsvRow(
            MetricLabel: "CPU",
            Unit: "%",
            Values: new Dictionary<string, double> { { "a,b", 42.0 } });

        var csv = BenchmarkCsv.Build(servers, new[] { row });

        Assert.StartsWith("Metric,\"a,b\"\r\n", csv);
        Assert.Contains("\"CPU (%)\",42.00\r\n", csv);
    }

    [Fact]
    public void Server_name_with_backtick_and_interpolation_comes_back_byte_for_byte()
    {
        const string special = "`server${x}`";
        var servers = new[] { special };

        var csv = BenchmarkCsv.Build(servers, Array.Empty<BenchmarkCsv.BenchmarkCsvRow>());

        Assert.Equal($"Metric,\"{special}\"\r\n", csv);
    }

    [Fact]
    public void Missing_server_in_row_defaults_to_zero()
    {
        var servers = new[] { "srvA", "srvB" };
        var row = new BenchmarkCsv.BenchmarkCsvRow(
            MetricLabel: "RAM",
            Unit: "MB",
            Values: new Dictionary<string, double> { { "srvA", 1024.5 } });

        var csv = BenchmarkCsv.Build(servers, new[] { row });

        Assert.Contains("\"RAM (MB)\",1024.50,0.00\r\n", csv);
    }
}
