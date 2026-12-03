/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// T14 (lane service-first-U3, INV-N1). <see cref="AlertEngineGate"/> is THE ONE PLACE deciding whether the alert
/// engine and every host-started service that reaches a server may run: a full build always may, a community build
/// only after the install-wide opt-in "Watch my servers and pop up alerts". Both overloads, every row.
/// </summary>
public sealed class AlertEngineGateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u3-gate-" + Guid.NewGuid().ToString("N"));

    public AlertEngineGateTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Theory]
    [InlineData(false, null, true)]    // full build: always
    [InlineData(false, false, true)]
    [InlineData(true, null, false)]    // community, undecided: off
    [InlineData(true, false, false)]   // community, switched off
    [InlineData(true, true, true)]     // community, switched on
    public void TheDefaultsOverload_opensForFullAlwaysAndForCommunityOnlyWhenSwitchedOn(bool community, bool? flag, bool expected)
    {
        Assert.Equal(expected, AlertEngineGate.CommunitySwitchAllows(community, new AlertGlobalDefaults { CommunityAlertChecks = flag }));
    }

    [Fact]
    public void TheServiceOverload_failsClosedOnANullServiceInCommunity_andOpenInFull()
    {
        Assert.False(AlertEngineGate.CommunitySwitchAllows(true, (AlertDefinitionService?)null));
        Assert.True(AlertEngineGate.CommunitySwitchAllows(false, (AlertDefinitionService?)null));
    }

    [Fact]
    public void TheServiceOverload_opensForACommunityBuildWhoseFileSetsTheSwitch()
    {
        var on = Path.Combine(_dir, "on.json");
        U3DefinitionsFiles.Write(on, new AlertGlobalDefaults { CommunityAlertChecks = true });
        var off = Path.Combine(_dir, "off.json");
        U3DefinitionsFiles.Write(off, new AlertGlobalDefaults());

        Assert.True(AlertEngineGate.CommunitySwitchAllows(true, U3DefinitionsFiles.Service(on)));
        Assert.False(AlertEngineGate.CommunitySwitchAllows(true, U3DefinitionsFiles.Service(off)));
        Assert.True(AlertEngineGate.CommunitySwitchAllows(false, U3DefinitionsFiles.Service(off)));
    }

    [Fact]
    public void TheSwitchOffLine_namesTheSwitchByItsLabel()
    {
        Assert.Contains(AlertEngineGate.SwitchLabel, AlertEngineGate.CommunitySwitchOffLine, StringComparison.Ordinal);
        Assert.Equal("Watch my servers and pop up alerts", AlertEngineGate.SwitchLabel);
    }
}
