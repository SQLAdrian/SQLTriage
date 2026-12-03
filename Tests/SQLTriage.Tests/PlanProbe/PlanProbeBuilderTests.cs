/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.IO;
using SQLTriage.Data.Parser;
using SQLTriage.Data.Services.PlanProbe;
using Xunit;

namespace SQLTriage.Tests.PlanProbe;

/// <summary>
/// <see cref="SqlCheckBuilder"/> for <c>method: plan-probe</c> and <c>fix_url</c> (lane plan-warnings-per-query,
/// invariants S1-I1 and S1-I6). A plan-probe check needs a probe_key AND a <c>## Query</c> (the fallback older apps run);
/// whether the key is known is decided at execution (an unknown key builds, then SKIPs naming the key:
/// PlanProbeSingleFlightTests), so a newer corpus never drops a check from this app's catalogue at load.
/// </summary>
public sealed class PlanProbeBuilderTests
{
    private static string Doc(string id, string extraFrontmatter = "", bool includeQuery = true, string sourceExtra = "") =>
$@"---
id: {id}
title: t
category: Performance
severity: Medium
source:
  framework: sp_Blitz
  ref: 66
{sourceExtra}applicability:
  engine_editions: [SqlServer]
  scope: instance
result_contract: verdict
framework_mappings: []
provenance: custom
{extraFrontmatter}---

## Intent
d
{(includeQuery ? "\n## Query\n```sql\nSELECT 'PASS' AS result, 'ok' AS message, 0 AS count\n```\n" : "\n")}".Replace("\r\n", "\n");

    private static SqlCheckBuilder.BuildResult Build(string doc)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"pp-build-{Guid.NewGuid():N}.md");
        File.WriteAllText(tmp, doc);
        try
        {
            return SqlCheckBuilder.Build(SourceCatalogueLoader.ParseMappingFromText(File.ReadAllText(tmp), tmp), tmp,
                sqlFallbackBody: null, seenIds: new HashSet<string>());
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void Plan_probe_with_key_and_query_builds_and_keeps_both()
    {
        var c = Build(Doc("SQLT-CORE-00201", "method: plan-probe\nprobe_key: plan.cursor\n")).Check;
        Assert.Equal("plan-probe", c.Method);
        Assert.Equal(PlanProbeKeys.Cursor, c.ProbeKey);
        Assert.Contains("SELECT 'PASS'", c.SqlQuery);   // the fallback older apps run
    }

    [Fact]
    public void Plan_probe_with_an_unknown_key_still_builds_so_execution_can_SKIP_it_by_name()
    {
        var c = Build(Doc("SQLT-CORE-00202", "method: plan-probe\nprobe_key: plan.from-the-future\n")).Check;
        Assert.Equal("plan.from-the-future", c.ProbeKey);
        Assert.False(PlanProbeKeys.IsKnown(c.ProbeKey));
    }

    [Fact]
    public void Plan_probe_without_a_query_is_the_existing_no_SQL_error()
    {
        var ex = Assert.Throws<SourceParseException>(() =>
            Build(Doc("SQLT-CORE-00203", "method: plan-probe\nprobe_key: plan.cursor\n", includeQuery: false)));
        Assert.Contains("no SQL", ex.Message);
    }

    [Fact]
    public void Plan_probe_without_a_key_is_refused()
    {
        var ex = Assert.Throws<SourceParseException>(() => Build(Doc("SQLT-CORE-00204", "method: plan-probe\n")));
        Assert.Contains("probe_key", ex.Message);
    }

    [Fact]
    public void Fix_url_reaches_Sources_after_the_ref()
    {
        var c = Build(Doc("SQLT-CORE-00205", "fix_url: https://www.brentozar.com/blitz/cursors-found-slow-queries/\n")).Check;
        Assert.Equal(new[] { "66", "https://www.brentozar.com/blitz/cursors-found-slow-queries/" }, c.Sources);
    }

    [Fact]
    public void Source_url_stays_attribution_and_never_reaches_Sources()
    {
        // fix_url; source.url on the other checks is not wired (queue/audit-findings-show-fix-links.md).
        var c = Build(Doc("SQLT-CORE-00207", sourceExtra: "  url: https://github.com/BrentOzarULTD/SQL-Server-First-Responder-Kit\n")).Check;
        Assert.Equal(new[] { "66" }, c.Sources);
    }

    [Theory]
    [InlineData("fix_url: not a url\n")]
    [InlineData("fix_url: ftp://example.com/x\n")]
    [InlineData("fix_url: /relative/path\n")]
    public void A_fix_url_that_is_not_absolute_http_is_left_out(string fixUrl)
    {
        var c = Build(Doc("SQLT-CORE-00206", fixUrl)).Check;
        Assert.Equal(new[] { "66" }, c.Sources);
    }
}
