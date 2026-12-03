/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// T20 (lane service-first-U3, INV-N1; Q12 a, Q4-5 a). Every gated background service, RESOLVED FROM THE PRODUCT'S
/// OWN REGISTRATIONS (<c>AddSharedServices</c>, so the constructor DI selects is the one that must carry the switch,
/// r6 B-20), with the community build forced: with <c>communityAlertChecks</c> absent its gate is shut and its start
/// line says it is off; switched on in the same process, the gate opens on the next call, with no restart.
/// </summary>
public sealed class CommunityCollectorsOffTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u3-collectors-" + Guid.NewGuid().ToString("N"));
    private readonly string _defsPath;
    private readonly RecordingProvider _logs = new();
    private readonly ServiceProvider _provider;

    /// <summary>The gated services other than the engine and the seeder (their gate is tested elsewhere), with
    /// how each is started.</summary>
    private static readonly (Type Type, string Start)[] Collectors =
    {
        (typeof(HealthMetricsCollectorService), "Start"),
        (typeof(ResourceHistoryCollectorService), "Start"),
        (typeof(OwnImpactCollectorService), "Start"),
        (typeof(BlockingForensicsService), "Start"),
        (typeof(ConnectionHealthService), "Start"),
        (typeof(WaitStatsService), "StartBackgroundLoop"),
        (typeof(MetricHistoryCollectorService), ""),
        (typeof(CodeHotspotsCacheService), ""),
        (typeof(ScheduledTaskEngine), ""),
        (typeof(SQLTriage.Data.Services.Capacity.ConsolidationCollector), ""),
        (typeof(MissingIndexSnapshotCollector), ""),
    };

    public CommunityCollectorsOffTests()
    {
        Directory.CreateDirectory(_dir);
        _defsPath = Path.Combine(_dir, "alert-definitions.json");
        U3DefinitionsFiles.Write(_defsPath, new AlertGlobalDefaults());

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(_logs));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSharedServices(configuration);
        // Keep the real user profile and the real config folder out of this graph (DiLifetimeCensusTests' rule).
        services.AddSingleton(new UserSettingsService(Path.Combine(_dir, "user-settings.json")));
        services.AddSingleton(new InstallProvenanceService(_dir));
        services.AddSingleton(new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null, Path.Combine(_dir, "connections.json")));
        services.AddSingleton(new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, _defsPath));
        _provider = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        try { _provider.Dispose(); } catch { /* best effort */ }
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private object Resolve(Type t)
    {
        var o = _provider.GetRequiredService(t);
        var seam = t.GetProperty("CommunityBuildForTests", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.True(seam != null, $"{t.Name} has no CommunityBuildForTests seam");
        seam!.SetValue(o, (bool?)true);
        return o;
    }

    private static bool MayRunNow(object o)
        => (bool)o.GetType().GetProperty("MayRunNow", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(o)!;

    private void Switch(bool on)
    {
        var stamp = File.GetLastWriteTimeUtc(_defsPath);
        U3DefinitionsFiles.Write(_defsPath, new AlertGlobalDefaults { CommunityAlertChecks = on });
        U3DefinitionsFiles.BumpStamp(_defsPath, stamp);
    }

    [Fact]
    public void EveryGatedService_isShutUntilSwitchedOn_thenOpensOnTheNextCall_withNoRestart()
    {
        var resolved = Collectors.Select(c => (c.Type, Instance: Resolve(c.Type), c.Start)).ToList();
        foreach (var (type, o, _) in resolved)
            Assert.False(MayRunNow(o), $"{type.Name}: the gate is open with the switch undecided in a community build");

        Switch(true);
        foreach (var (type, o, _) in resolved)
            Assert.True(MayRunNow(o), $"{type.Name}: the gate did not open on the next call after the switch was written");

        Switch(false);
        foreach (var (type, o, _) in resolved)
            Assert.False(MayRunNow(o), $"{type.Name}: the gate did not shut again on the next call");
    }

    [Fact]
    public void TheFourCollectors_sayTheyAreOff_whenStartedWithTheSwitchUndecided()
    {
        foreach (var (type, start) in Collectors.Where(c => c.Start.Length > 0))
        {
            var o = Resolve(type);
            type.GetMethod(start, BindingFlags.Instance | BindingFlags.Public)!.Invoke(o, null);
        }
        var lines = _logs.Lines();
        foreach (var name in new[] { "Health metrics collector", "CPU history collector", "Blocking forensics collector", "Connection health monitor", "WaitStats background loop" })
            Assert.Contains(lines, l => l.StartsWith(name + " is off in this edition until 'Watch my servers and pop up alerts' is switched on", StringComparison.Ordinal));
    }

    private sealed class RecordingProvider : ILoggerProvider
    {
        private readonly List<string> _lines = new();
        public List<string> Lines() { lock (_lines) return _lines.ToList(); }
        public ILogger CreateLogger(string categoryName) => new L(this);
        public void Dispose() { }

        private sealed class L : ILogger
        {
            private readonly RecordingProvider _p;
            public L(RecordingProvider p) => _p = p;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (_p._lines) _p._lines.Add(formatter(state, exception));
            }
        }
    }
}
