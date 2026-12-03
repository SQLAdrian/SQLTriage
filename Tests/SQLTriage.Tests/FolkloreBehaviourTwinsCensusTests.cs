/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services.FixText;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Cross-profile guards for queue item <c>folklore-behaviour-twins</c>:
/// <list type="bullet">
/// <item>Q1: <see cref="ObjectFixComposer"/> emits no 'optimize for ad hoc workloads' fix when <c>SingleUsePlans</c> is null.</item>
/// <item>R-3 &amp; ad-hoc default off: <c>ConfigScripts/Server Configuration and Hardening.sql</c> leaves <c>@ApplyOptimizeAdhoc = 0</c>,
/// <c>@ApplyMaxDOP = 0</c>, <c>@MaxDopTarget = NULL</c>, and carries no folklore MAXDOP formula or "storms" claim.</item>
/// </list>
///
/// <para><b>TRIPWIRE, not a census, despite the class name</b> (generation rule 2b; W5-11, gate finding MUT-09 of lane
/// antigravity-waves-1-7-land). Nothing here enumerates sites from structure.
/// <see cref="ChangePlan_OptimizeForAdHoc_RefusesWithoutPlanCacheMeasurement"/> is a behaviour test of one composer
/// call. <see cref="HardeningScript_GatedOff_AdHocAndMaxDop_AndDropsFolkloreFormula"/> reads the CHARACTERS of one
/// file, <c>ConfigScripts/Server Configuration and Hardening.sql</c>: three regex matches on its DECLARE defaults and
/// three substring absences. It does not parse T-SQL. So it does not see a default changed by a later SET or declared
/// in another spelling, the same folklore in other words, or any other script.</para>
/// </summary>
public sealed class FolkloreBehaviourTwinsCensusTests
{
    [Fact]
    public void ChangePlan_OptimizeForAdHoc_RefusesWithoutPlanCacheMeasurement()
    {
        var unmeasured = new OptimizeForAdHocSubject(
            "optimize for ad hoc workloads",
            0,
            0,
            true,
            1,
            null,
            null);

        var outcome = ObjectFixComposer.Compose(unmeasured, new ServerTraits(16, 2, false));
        Assert.Null(outcome.Fix);
        Assert.NotNull(outcome.Unavailable);
        Assert.Contains("measure single-use plan share", outcome.Unavailable, StringComparison.OrdinalIgnoreCase);

        var measured = unmeasured with { SingleUsePlans = 1200, SingleUseMb = 150m };
        var ok = ObjectFixComposer.Compose(measured, new ServerTraits(16, 2, false));
        Assert.NotNull(ok.Fix);
        Assert.Equal("EXEC sys.sp_configure N'optimize for ad hoc workloads', 1;\nRECONFIGURE;", ok.Fix!.Statement);
    }

    [Fact]
    public void HardeningScript_GatedOff_AdHocAndMaxDop_AndDropsFolkloreFormula()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "ConfigScripts", "Server Configuration and Hardening.sql");
        var sql = File.ReadAllText(path);

        Assert.Matches(new Regex(@"DECLARE\s+@ApplyOptimizeAdhoc\s+BIT\s*=\s*0\b", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"DECLARE\s+@ApplyMaxDOP\s+BIT\s*=\s*0\b", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"DECLARE\s+@MaxDopTarget\s+INT\s*=\s*NULL\b", RegexOptions.IgnoreCase), sql);

        Assert.DoesNotContain("@TargetMAXDOP", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("full-server parallelism storms", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("always-safe toggle", sql, StringComparison.OrdinalIgnoreCase);
    }
}
