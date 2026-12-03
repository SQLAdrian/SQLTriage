/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SQLTriage.Cli;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Editions;

/// <summary>E15: the headless audit names every server it did not assess, once, in the edition's words.</summary>
public sealed class CliExcludedServersTests
{
    /// <summary>A not-run reason for the helper (A7 deleted the cap sentences; the helper prints any reason verbatim).</summary>
    internal const string Reason = "Not run: a test reason";

    private static readonly IReadOnlyDictionary<string, CheckExecutionSummary> NoSummaries =
        new Dictionary<string, CheckExecutionSummary>();

    [Fact]
    public void Not_run_server_is_excluded()
    {
        var summaries = new Dictionary<string, CheckExecutionSummary>(StringComparer.OrdinalIgnoreCase)
        {
            ["A"] = new() { InstanceName = "A" },
            ["B"] = new() { InstanceName = "B", NotRunReason = Reason },
        };
        var lines = CliAuditHost.ExcludedServers(new[] { "A", "B" },
            new SeatFilter(new[] { "A" }, Array.Empty<string>()), summaries);

        var only = Assert.Single(lines);
        Assert.Equal("B", only.Server);
        Assert.Equal($"ERROR: NOT RUN ({Reason}): B", only.Line);
    }

    [Fact]
    public void Exclusion_reads_the_licence_line()
    {
        // A7 (lane bundle-community-public-download): the free edition excludes nothing, so the community wording is
        // deleted; only a paid licence's seat filter excludes.
        var filter = new SeatFilter(Array.Empty<string>(), new[] { "B" });
        Assert.Equal("ERROR: EXCLUDED (not covered by licence): B", Assert.Single(CliAuditHost.ExcludedServers(new[] { "B" }, filter, NoSummaries)).Line);
    }

    /// <summary>
    /// Fix round 2, G1-01 (INV-U5a-12's CLI clause): a server the seat filter excludes AND the run gate refused prints
    /// the refusal, not the older EXCLUDED line, so the reason and the remedy reach the operator. Each server is named
    /// once.
    /// </summary>
    [Fact]
    public void Refusal_wins_over_an_earlier_exclusion()
    {
        var r = Reason;
        var summaries = new Dictionary<string, CheckExecutionSummary>(StringComparer.OrdinalIgnoreCase)
        {
            ["A"] = new() { InstanceName = "A", NotRunReason = r },
            ["B"] = new() { InstanceName = "B" },
        };
        var lines = CliAuditHost.ExcludedServers(new[] { "A", "B" },
            new SeatFilter(Array.Empty<string>(), new[] { "A", "B" }), summaries);

        Assert.Equal(2, lines.Count);
        Assert.Equal(("A", $"ERROR: NOT RUN ({r}): A"), lines.Single(l => l.Server == "A"));
        Assert.Equal(("B", "ERROR: EXCLUDED (not covered by licence): B"), lines.Single(l => l.Server == "B"));
    }
}

/// <summary>The audit-evidence twin: a refused Microsoft Assessment is never attested.</summary>
public sealed class CliAuditEvidenceNotRunTests
{
    [Fact]
    public void Refused_server_is_not_attested()
    {
        var summaries = new Dictionary<string, AssessmentSummary>(StringComparer.OrdinalIgnoreCase)
        {
            ["A"] = new() { TotalChecks = 3 },
            ["B"] = new() { NotRunReason = CliExcludedServersTests.Reason },
        };
        var err = new StringWriter();
        var (attested, incomplete) = CliAuditHost.ApplyVaNotRun(new[] { "A", "B" }, summaries, err);

        Assert.Equal(new[] { "A" }, attested);
        Assert.True(incomplete);
        Assert.Contains($"ERROR: NOT RUN ({CliExcludedServersTests.Reason}): B", err.ToString());

        var (all, none) = CliAuditHost.ApplyVaNotRun(new[] { "A" }, summaries, new StringWriter());
        Assert.Equal(new[] { "A" }, all);
        Assert.False(none);
    }
}
