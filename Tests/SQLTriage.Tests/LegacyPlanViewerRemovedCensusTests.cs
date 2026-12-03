/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Guard for queue item <c>legacy-plan-viewer-unreachable-remove-or-keep</c>:
/// the dead V1 execution plan viewer scripts (<c>wwwroot/scripts/qp.js</c> and <c>wwwroot/scripts/queryPlan.js</c>)
/// and their unreachable interop tags/fallback are removed, while <c>wwwroot/css/qp.css</c> stays because
/// <c>queryPlanV2.js</c> actively uses its <c>.qp-v2-*</c> and <c>.qp-icon-*</c> selectors.
///
/// <para><b>TRIPWIRE, not a census, despite the class name</b> (generation rule 2b; W5-11, gate finding MUT-09 of lane
/// antigravity-waves-1-7-land). It enumerates nothing. It checks that two named files are absent and one is present,
/// and reads the CHARACTERS of four named files (<c>wwwroot/css/qp.css</c>, <c>Components/ServerApp.razor</c>,
/// <c>wwwroot/index.html</c>, <c>Components/Shared/QueryPlanModal.razor</c>) for fixed substrings. So it does not see
/// a legacy script tag in any other file, a tag that spells the path another way, or the old scripts kept under
/// another name.</para>
/// </summary>
public sealed class LegacyPlanViewerRemovedCensusTests
{
    [Fact]
    public void LegacyPlanViewerScripts_AndTags_AreRemoved_WhileV2CssStays()
    {
        var root = RawPassedScan.RepoRoot().FullName;

        Assert.False(File.Exists(Path.Combine(root, "wwwroot", "scripts", "qp.js")),
            "Dead legacy script wwwroot/scripts/qp.js should stay removed.");
        Assert.False(File.Exists(Path.Combine(root, "wwwroot", "scripts", "queryPlan.js")),
            "Dead legacy script wwwroot/scripts/queryPlan.js should stay removed.");

        var qpCssPath = Path.Combine(root, "wwwroot", "css", "qp.css");
        Assert.True(File.Exists(qpCssPath), "wwwroot/css/qp.css is still used by queryPlanV2.js.");
        Assert.Contains(".qp-v2-", File.ReadAllText(qpCssPath), StringComparison.Ordinal);

        var serverApp = File.ReadAllText(Path.Combine(root, "Components", "ServerApp.razor"));
        Assert.DoesNotContain("scripts/qp.js", serverApp, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("scripts/queryPlan.js", serverApp, StringComparison.OrdinalIgnoreCase);

        var indexHtml = File.ReadAllText(Path.Combine(root, "wwwroot", "index.html"));
        Assert.DoesNotContain("scripts/qp.js", indexHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("scripts/queryPlan.js", indexHtml, StringComparison.OrdinalIgnoreCase);

        var modal = File.ReadAllText(Path.Combine(root, "Components", "Shared", "QueryPlanModal.razor"));
        Assert.DoesNotContain("UseV2Renderer", modal, StringComparison.Ordinal);
        Assert.DoesNotContain("queryPlanInterop.", modal, StringComparison.Ordinal);
        Assert.Contains("queryPlanInteropV2.", modal, StringComparison.Ordinal);
    }
}
