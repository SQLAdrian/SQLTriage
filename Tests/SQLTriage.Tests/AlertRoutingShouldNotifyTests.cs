/* In the name of God, the Merciful, the Compassionate */

using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// T1 (lane service-first-U3, INV-Q1). <see cref="AlertRouting.ShouldNotify"/> is THE ONE PLACE the send-or-withhold
/// decision is made. Every branch, as table rows. The kind comes from the EMBEDDED catalogue by id
/// (ProductSignalKinds): cpu_sql_usage is a cause, instance_unreachable a symptom, windows_power_plan the one
/// declared-Critical cause; any other id has no kind.
/// </summary>
public sealed class AlertRoutingShouldNotifyTests
{
    private const string Fixed = nameof(AlertBasisKind.FixedThreshold);
    private const string Learned = nameof(AlertBasisKind.LearnedBaseline);

    private static AlertDefinition A(string id, bool optIn = false) => new() { Id = id, NotifyEvenIfCause = optIn };

    [Fact]
    public void TheCatalogueKindsTheseRowsRelyOn_areWhatTheProductShips()
    {
        Assert.True(A("cpu_sql_usage").IsCause);
        Assert.True(A("windows_power_plan").IsCause);
        Assert.False(A("instance_unreachable").IsCause);
        Assert.False(A("a_custom_alert_nobody_shipped").IsCause);
    }

    [Theory]
    // an escalation always notifies
    [InlineData("cpu_sql_usage", false, true, "Warning", Fixed, true, true)]
    // the setting undecided (null) or off: as before, everything notifies
    [InlineData("cpu_sql_usage", false, null, "Warning", Fixed, false, true)]
    [InlineData("cpu_sql_usage", false, false, "Warning", Fixed, false, true)]
    // a symptom, a custom (no kind) alert: always notifies
    [InlineData("instance_unreachable", false, true, "Warning", Fixed, false, true)]
    [InlineData("a_custom_alert_nobody_shipped", false, true, "Warning", Fixed, false, true)]
    // the operator's opt-in
    [InlineData("cpu_sql_usage", true, true, "Warning", Fixed, false, true)]
    // a quiet cause: Warning withheld, its own fixed Critical crossed notifies
    [InlineData("cpu_sql_usage", false, true, "Warning", Fixed, false, false)]
    [InlineData("cpu_sql_usage", false, true, "Critical", Fixed, false, true)]
    // a learned "Critical" is not a crossing of the alert's own number
    [InlineData("cpu_sql_usage", false, true, "Critical", Learned, false, false)]
    // windows_power_plan: declared Critical, but this cycle crossed its Warning tier: a lift is not a crossing
    [InlineData("windows_power_plan", false, true, "Warning", Fixed, false, false)]
    public void EveryBranch(string id, bool optIn, bool? quiet, string tier, string basis, bool escalation, bool expected)
    {
        var alert = A(id, optIn);
        if (id == "windows_power_plan") alert.Severity = "Critical";   // the shape: routed Critical, crossed Warning
        Assert.Equal(expected, AlertRouting.ShouldNotify(alert, quiet, tier, basis, escalation));
    }
}
