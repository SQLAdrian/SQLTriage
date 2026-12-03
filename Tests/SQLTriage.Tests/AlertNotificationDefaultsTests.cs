/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// T12 (lane service-first-U3; INV-E2, the 0327 ruling, E28a, E29). The pure half of the banner and the two writes it
/// and the Settings card make: which parts show, Accept and Keep, the community switch, and a damaged store refused.
/// </summary>
public sealed class AlertNotificationDefaultsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u3-banner-" + Guid.NewGuid().ToString("N"));

    public AlertNotificationDefaultsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // Lane bundle-alert-channels-and-sealed-secrets (A1): Compute takes the nowhere tally, not the channel list. "No channel"
    // is the tally of alerts reaching none because no channel is on; "a channel" is the tally of none.
    private static readonly NowhereTally OneChannel = NowhereTally.None;
    private static readonly NowhereTally NoChannel = new(1, true);

    [Theory]
    // undecided: the recommended part shows; decided (either way): it does not; remind later hides it this circuit
    [InlineData(null, null, false, true)]
    [InlineData(true, null, false, true)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(null, null, true, false)]
    public void TheRecommendedPart(bool? quiet, bool? email, bool remind, bool shows)
        => Assert.Equal(shows, AlertNotificationDefaults.Compute(
            new AlertGlobalDefaults { QuietCauseAlerts = quiet, EmailNotifyingAlerts = email }, OneChannel, remind, false).ShowRecommended);

    [Theory]
    [InlineData(true, 0, false, true)]    // alerts running, no channel: shows
    [InlineData(true, 1, false, false)]   // a channel: nothing
    [InlineData(false, 0, false, false)]  // alerts switched off: nothing to warn about
    [InlineData(true, 0, true, false)]    // dismissed for this circuit
    public void TheNoChannelPart(bool enabled, int channels, bool dismissed, bool shows)
        => Assert.Equal(shows, AlertNotificationDefaults.Compute(new AlertGlobalDefaults { Enabled = enabled },
            channels == 0 ? NoChannel : OneChannel, false, dismissed).ShowNowhereToGo);

    [Theory]
    [InlineData(true, null, true, false, true)]    // community, undecided, a server configured: the one-time notice
    [InlineData(true, false, true, false, false)]  // kept off: never again
    [InlineData(true, true, true, false, false)]   // switched on
    [InlineData(true, null, false, false, false)]  // a fresh install with no server: nothing changed behind anyone's back
    [InlineData(false, null, true, false, false)]  // a full build: never
    [InlineData(true, null, true, true, false)]    // remind later
    public void TheCommunityPart(bool community, bool? flag, bool existing, bool remind, bool shows)
        => Assert.Equal(shows, AlertNotificationDefaults.Compute(new AlertGlobalDefaults { CommunityAlertChecks = flag },
            OneChannel, remind, false, community, existing).ShowCommunityOptIn);

    private (AlertDefinitionService Defs, AuditLogService Audit) Rig()
    {
        var path = Path.Combine(_dir, "alert-definitions.json");
        U3DefinitionsFiles.Write(path, new AlertGlobalDefaults(), U3EngineHarness.Standard("cpu_sql_usage"));
        return (U3DefinitionsFiles.Service(path), new AuditLogService(Path.Combine(_dir, "audit"), startFlushTimer: false));
    }

    private static List<AuditLogEntry> Rows(AuditLogService audit, string configType)
    {
        audit.Flush();
        return audit.ReadEntries(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1), AuditEventType.ConfigurationChange).Entries
            .Where(e => e.Details.TryGetValue("ConfigType", out var t) && t == configType).ToList();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AcceptWritesBothTrue_KeepWritesBothFalse_withOneAuditRow(bool accept)
    {
        var (defs, audit) = Rig();
        var (outcome, refusal) = AlertNotificationDefaults.Decide(defs, audit, accept, @"DOMAIN\op");
        Assert.Equal(StoreWriteOutcome.Saved, outcome);
        Assert.Null(refusal);

        var reread = U3DefinitionsFiles.Service(Path.Combine(_dir, "alert-definitions.json")).GetGlobalDefaults();
        Assert.Equal(accept, reread.QuietCauseAlerts);
        Assert.Equal(accept, reread.EmailNotifyingAlerts);
        var row = Assert.Single(Rows(audit, "AlertNotificationDefaults"));
        Assert.Equal(accept ? "Accept" : "Decline", row.Details["Action"]);
    }

    [Fact]
    public void TheCommunitySwitch_setsQuietCauseAlertsInTheSameWrite_andAudits()
    {
        var (defs, audit) = Rig();
        Assert.Equal(StoreWriteOutcome.Saved, AlertNotificationDefaults.SetCommunityChecks(defs, audit, true, "op").Outcome);
        var reread = U3DefinitionsFiles.Service(Path.Combine(_dir, "alert-definitions.json")).GetGlobalDefaults();
        Assert.True(reread.CommunityAlertChecks);
        Assert.True(reread.QuietCauseAlerts);

        Assert.Equal(StoreWriteOutcome.Saved, AlertNotificationDefaults.SetCommunityChecks(defs, audit, false, "op").Outcome);
        Assert.False(U3DefinitionsFiles.Service(Path.Combine(_dir, "alert-definitions.json")).GetGlobalDefaults().CommunityAlertChecks);
        Assert.Equal(2, Rows(audit, "AlertChecksCommunity").Count);
    }

    [Fact]
    public void ADamagedStore_isRefused_andSaysHowToRecover()
    {
        var path = Path.Combine(_dir, "alert-definitions.json");
        File.WriteAllText(path, "{ not json");
        var defs = U3DefinitionsFiles.Service(path);
        Assert.True(defs.IsStoreDamaged);
        var audit = new AuditLogService(Path.Combine(_dir, "audit"), startFlushTimer: false);

        var (outcome, refusal) = AlertNotificationDefaults.Decide(defs, audit, true, "op");
        Assert.Equal(StoreWriteOutcome.WriteFailed, outcome);
        Assert.Equal(defs.DescribeStoreRecovery(), refusal);
        Assert.Empty(Rows(audit, "AlertNotificationDefaults"));
        Assert.Equal("{ not json", File.ReadAllText(path));
    }
}
