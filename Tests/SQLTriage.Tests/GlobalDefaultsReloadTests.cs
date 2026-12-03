/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// temp file stand in for the desktop and the Windows service. The service follows the desktop's "Watch my servers
/// and pop up alerts" switch on its next tick with no restart, re-reading <c>globalDefaults</c> ALONE, and a failed
/// re-read changes nothing and quarantines nothing.
/// </summary>
public sealed class GlobalDefaultsReloadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u3-reload-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public GlobalDefaultsReloadTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "alert-definitions.json");
        U3DefinitionsFiles.Write(_path, new AlertGlobalDefaults(), Alert("a1"), Alert("a2"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static AlertDefinition Alert(string id) => new() { Id = id, Name = id, Thresholds = new AlertThresholds { Warning = 1 } };

    [Fact]
    public void TheOtherHostsSwitch_opensTheGateOnTheNextCall_withNoRestart()
    {
        var desktop = U3DefinitionsFiles.Service(_path);
        var service = U3DefinitionsFiles.Service(_path);
        Assert.False(AlertEngineGate.CommunitySwitchAllows(true, service));

        var stamp = File.GetLastWriteTimeUtc(_path);
        var next = desktop.GetGlobalDefaults();
        next.CommunityAlertChecks = true;
        Assert.Equal(StoreWriteOutcome.Saved, desktop.UpdateGlobalDefaults(next));
        U3DefinitionsFiles.BumpStamp(_path, stamp);

        // B-13: no engine runs here; the collector-shaped call refreshes on its own.
        Assert.True(AlertEngineGate.CommunitySwitchAllows(true, service));
        Assert.True(service.GetGlobalDefaults().CommunityAlertChecks);
    }

    /// <summary>GATE-U3-5 (fix round 1): the E17a re-read in EvaluateAllAsync, at engine level, the engine running as a
    /// full build. Two definitions services over one file: the engine is built on B, A (the other host) switches "Quiet
    /// cause alerts" on, and the engine's next EvaluateAllAsync withholds a cause Warning with no restart. On a full build
    /// AlertEngineGate.MayRun does not re-read the file, so only that line carries A's write to B. Red specimen: gate
    /// mutation G12 (the re-read line deleted).</summary>
    [Fact]
    public async Task TheEngine_followsTheOtherHostsQuietSetting_onItsNextCycle()
    {
        var cause = U3EngineHarness.Standard("cpu_sql_usage");
        using var h = new U3EngineHarness(new AlertGlobalDefaults { QuietCauseAlerts = false, CooldownMinutes = 6 },   // lane alert-cadence-tiers (2026-10-15): 5 was the SHIPPED global cooldown, and the settings migrator now moves a file holding it to 360 (I7); 6 is kept
            U3EngineHarness.WebhookOnly(), alerts: new[] { cause });
        h.Connections.AddConnection(new ServerConnection
        {
            Id = Guid.NewGuid().ToString(), ServerNames = @"U3-RELOAD\SQL1", UseWindowsAuthentication = true,
            ConnectionTimeout = 2, IsEnabled = true,
        });
        h.Engine.StandardQueryOverrideForTests = (_, _) => Task.FromResult<object?>(15.0);   // Warning 10 < 15 < Critical 20
        Assert.False(h.Engine.CommunityBuildForTests);
        Assert.NotEqual(true, h.Definitions.GetGlobalDefaults().QuietCauseAlerts);

        var path = Path.Combine(h.Dir, "alert-definitions.json");
        var other = U3DefinitionsFiles.Service(path);
        var stamp = File.GetLastWriteTimeUtc(path);
        var next = other.GetGlobalDefaults();
        next.QuietCauseAlerts = true;
        Assert.Equal(StoreWriteOutcome.Saved, other.UpdateGlobalDefaults(next));
        U3DefinitionsFiles.BumpStamp(path, stamp);

        await h.Engine.EvaluateAllAsync();
        await h.Engine.LastFiringDispatch;

        var state = Assert.Single(h.Engine.ActiveAlerts);
        Assert.True(state.NotifyWithheld, "the engine did not follow the other host's Quiet cause alerts on its next cycle");
        Assert.Equal(0, h.WebhookPosts);
    }

    [Fact]
    public void AReRead_replacesGlobalDefaultsOnly_neverTheAlertsList()
    {
        var service = U3DefinitionsFiles.Service(_path);
        Assert.Equal(new[] { "a1", "a2" }, service.GetAllAlerts().Select(a => a.Id));

        var stamp = File.GetLastWriteTimeUtc(_path);
        U3DefinitionsFiles.Write(_path, new AlertGlobalDefaults { CommunityAlertChecks = true, CooldownMinutes = 9 }, Alert("other"));
        U3DefinitionsFiles.BumpStamp(_path, stamp);

        service.RefreshGlobalDefaultsIfChanged();

        Assert.True(service.GetGlobalDefaults().CommunityAlertChecks);
        Assert.Equal(9, service.GetGlobalDefaults().CooldownMinutes);
        Assert.Equal(new[] { "a1", "a2" }, service.GetAllAlerts().Select(a => a.Id));
    }

    [Fact]
    public void WithTheStampUnchanged_noReadHappens()
    {
        var service = U3DefinitionsFiles.Service(_path);
        var stamp = File.GetLastWriteTimeUtc(_path);

        // New content, same stamp: a refresh that read the file would pick the switch up.
        U3DefinitionsFiles.Write(_path, new AlertGlobalDefaults { CommunityAlertChecks = true }, Alert("a1"), Alert("a2"));
        File.SetLastWriteTimeUtc(_path, stamp);

        service.RefreshGlobalDefaultsIfChanged();
        Assert.Null(service.GetGlobalDefaults().CommunityAlertChecks);
    }

    [Fact]
    public void ALockedFile_changesNothing_quarantinesNothing_andIsRetriedOnTheNextTick()
    {
        var log = new U3CapturingLogger<AlertDefinitionService>();
        var service = U3DefinitionsFiles.Service(_path, log);
        var damagedBefore = service.IsStoreDamaged;

        var stamp = File.GetLastWriteTimeUtc(_path);
        U3DefinitionsFiles.Write(_path, new AlertGlobalDefaults { CommunityAlertChecks = true }, Alert("x"));
        U3DefinitionsFiles.BumpStamp(_path, stamp);

        using (new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            service.RefreshGlobalDefaultsIfChanged();
            service.RefreshGlobalDefaultsIfChanged();
        }

        Assert.Null(service.GetGlobalDefaults().CommunityAlertChecks);
        Assert.Equal(new[] { "a1", "a2" }, service.GetAllAlerts().Select(a => a.Id));
        Assert.Equal(damagedBefore, service.IsStoreDamaged);
        Assert.Empty(Directory.GetFiles(_dir, "*.rejected-*"));
        Assert.Single(log.At(LogLevel.Warning), l => l.Contains("Could not re-read", StringComparison.Ordinal));

        // The stamp was not advanced, so the next tick retries and succeeds.
        service.RefreshGlobalDefaultsIfChanged();
        Assert.True(service.GetGlobalDefaults().CommunityAlertChecks);
    }

    [Fact]
    public void AGarbageFile_changesNothing_andQuarantinesNothing()
    {
        var service = U3DefinitionsFiles.Service(_path);
        var damagedBefore = service.IsStoreDamaged;

        var stamp = File.GetLastWriteTimeUtc(_path);
        File.WriteAllText(_path, "{ this is not json");
        U3DefinitionsFiles.BumpStamp(_path, stamp);

        service.RefreshGlobalDefaultsIfChanged();

        Assert.Null(service.GetGlobalDefaults().CommunityAlertChecks);
        Assert.Equal(new[] { "a1", "a2" }, service.GetAllAlerts().Select(a => a.Id));
        Assert.Equal(damagedBefore, service.IsStoreDamaged);
        Assert.Empty(Directory.GetFiles(_dir, "*.rejected-*"));
    }
}
