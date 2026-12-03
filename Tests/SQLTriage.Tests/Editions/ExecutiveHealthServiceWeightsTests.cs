/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests.Editions;

/// <summary>
/// E9 (finding 3): the health badge reads the bundle weights through IGovernanceWeightsProvider at call
/// time; with no provider, or a dimension the provider lacks, it scores with today's weights (A-15),
/// never a flat 0.20.
/// </summary>
public sealed class ExecutiveHealthServiceWeightsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u5a-weights-" + Guid.NewGuid().ToString("N"));

    public ExecutiveHealthServiceWeightsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* test cleanup */ }
    }

    private sealed class FixedWeights : IGovernanceWeightsProvider
    {
        public GovernanceWeights Current { get; set; } = new();
        public event EventHandler? WeightsChanged { add { } remove { } }
    }

    private ExecutiveHealthService Service(IGovernanceWeightsProvider? provider) =>
        new(new HealthCheckService(new StubDbConnectionFactory()),
            new GovernanceHistoryService(NullLogger<GovernanceHistoryService>.Instance, dbDir: _dir),
            new BlockingHistoryService(NullLogger<BlockingHistoryService>.Instance, dbPath: Path.Combine(_dir, "blocking.db")),
            new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: Path.Combine(_dir, "perf.db")),
            new VulnerabilityAssessmentStateService(),
            NullLogger<ExecutiveHealthService>.Instance,
            weightsProvider: provider);

    [Fact]
    public void Uses_the_bundle_weights()
    {
        var provider = new FixedWeights
        {
            Current = new GovernanceWeights
            {
                Categories = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["Security"] = 0.5 },
            },
        };
        var svc = Service(provider);
        Assert.Equal(0.5, svc.GetWeight("Security"));
        Assert.Equal(0.10, svc.GetWeight("Blocking"));   // a dimension the provider lacks keeps today's weight

        // Read at call time: a bundle change applies without a restart.
        provider.Current = new GovernanceWeights
        {
            Categories = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["Security"] = 0.3 },
        };
        Assert.Equal(0.3, svc.GetWeight("Security"));
    }

    [Fact]
    public void Missing_provider_keeps_todays_numbers()
    {
        var svc = Service(null);
        Assert.Equal(0.25, svc.GetWeight("Security"));
        Assert.Equal(0.15, svc.GetWeight("Performance"));
        Assert.Equal(0.20, svc.GetWeight("Reliability"));
        Assert.Equal(0.20, svc.GetWeight("Compliance"));
        Assert.Equal(0.10, svc.GetWeight("Cost"));
        Assert.Equal(0.10, svc.GetWeight("Blocking"));
    }
}
