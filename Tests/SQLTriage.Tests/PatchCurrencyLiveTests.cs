/* In the name of God, the Merciful, the Compassionate */

// ── lane patch-currency, 2026-11-10: the box acceptance for the LatestCU post-filter (brief C3 box (iii), C5, C19) ──
//
// WHAT THIS PROVES, on one real instance, read-only:
//   (0) what SERVERPROPERTY('ProductVersion') and SERVERPROPERTY('EngineEdition') the instance reports (printed);
//   (i) every LatestCU result the Microsoft SQL Assessment engine (a NEW Engine with its embedded default rules) returns
//       for the server BEFORE the post-filter (printed: settles E1/E2 - believed: NEW2022 16.0.4305.5 none, OLD2017
//       14.0.2140.2 one 'not up to date' row);
//   (ii) the product path, SqlAssessmentService.RunServerAssessmentAsync with the committed Config/sql-build-catalogue.json
//       pinned to 2026-11-10, returns exactly ONE LatestCU row whose message is C19's expected line and whose Status is
//       Info (E4), with the version read by GetServerInfoAsync's new columns (C5).
// A build other than the two C19 names FAILS with the build it saw: a result that differs becomes a brief row before any fix.
//
// WHAT IT DOES NOT PROVE: a login without VIEW SERVER STATE (B8); the Servers page's rendering. It creates, alters and
// enables nothing; it writes no CSV (autoSaveCsv: false) and uploads nothing.
//
// INVOCATION. Inert unless armed: PATCH_CURRENCY_LIVE_INSTANCE = one instance reachable with WINDOWS authentication,
// e.g.  PATCH_CURRENCY_LIVE_INSTANCE=.\NEW2022   (then .\OLD2017: the build-window packet runs both).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SqlServer.Management.Assessment;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Assessment;
using SQLTriage.Tests.Licensing;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public class PatchCurrencyLiveTests
{
    internal const string InstanceVar = "PATCH_CURRENCY_LIVE_INSTANCE";

    private readonly ITestOutputHelper _out;
    public PatchCurrencyLiveTests(ITestOutputHelper output) => _out = output;

    [LiveFact(InstanceVar)]
    public async Task The_engines_latestcu_is_replaced_by_one_catalogue_row_with_the_c19_line()
    {
        var instance = LiveFactAttribute.RequireArmed(InstanceVar);
        var cs = $"Server={instance};Integrated Security=true;Pooling=false;TrustServerCertificate=true;Encrypt=false;"
               + "Application Name=lane-patch-currency";
        using var conn = new SqlConnection(cs);
        await conn.OpenAsync();

        // (0) what the instance reports.
        string productVersion;
        int engineEdition;
        using (var cmd = new SqlCommand(
                   "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(32)), CAST(SERVERPROPERTY('EngineEdition') AS int)", conn))
        using (var rdr = await cmd.ExecuteReaderAsync())
        {
            (await rdr.ReadAsync()).Should().BeTrue();
            productVersion = rdr.GetString(0);
            engineEdition = rdr.GetInt32(1);
        }
        _out.WriteLine($"SERVERPROPERTY instance={instance} ProductVersion={productVersion} EngineEdition={engineEdition}");

        // (i) the engine, before the post-filter.
        var engine = new Engine();
        var serverResults = (await engine.GetServerResultsList(conn)).Cast<IAssessmentResult>().ToList();
        var engineLatest = serverResults.Where(r => r.Check?.Id == SqlAssessmentService.LatestCuCheckId).ToList();
        _out.WriteLine($"ENGINE-LATESTCU instance={instance} results={serverResults.Count} latestcu={engineLatest.Count}");
        foreach (var r in engineLatest)
            _out.WriteLine($"ENGINE-LATESTCU-ROW type={r.GetType().Name} "
                + $"severity={(r is IAssessmentNote n ? n.Severity.ToString() : "-")} message={r.Message}");

        // (ii) the product path, post-filtered, with the committed catalogue pinned to its retrieval day.
        var catalogue = BuildCatalogueService.FromJson(
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "sql-build-catalogue.json")),
            NullLogger<BuildCatalogueService>.Instance, new DateTime(2026, 11, 10));
        var svc = new SqlAssessmentService(NullLogger<SqlAssessmentService>.Instance, connectionManager: null!,
            bundle: new FakeBundleAccessor().SetLocked(), buildCatalogue: catalogue);
        var summary = await svc.RunServerAssessmentAsync(cs, instance, autoSaveCsv: false);
        var rows = summary.Results.Where(r => r.CheckId == SqlAssessmentService.LatestCuCheckId).ToList();
        _out.WriteLine($"PRODUCT rows={summary.Results.Count} latestcu={rows.Count}");
        foreach (var r in rows)
            _out.WriteLine($"PRODUCT-LATESTCU status={r.Status} severity={r.Severity} target={r.TargetName} message={r.Message}");

        rows.Should().ContainSingle("E1/E2: exactly one LatestCU row per server, from the build reference");
        string? expected = productVersion switch
        {
            "16.0.4305.5" => BuildCatalogueServiceTests.C19New2022Message,
            "14.0.2140.2" => BuildCatalogueServiceTests.C19Old2017Message,
            _ => null,
        };
        expected.Should().NotBeNull(
            $"C19 names 16.0.4305.5 (NEW2022) and 14.0.2140.2 (OLD2017); {instance} reports {productVersion}: record it as a new brief row");
        rows[0].Message.Should().Be(expected);
        rows[0].Status.Should().Be(AssessmentResultClassifier.InfoStatus, "E4: 0 behind on a fresh reference is informational, never Passed");
        engineEdition.Should().BeInRange(1, 4, "the rig instances are boxed SQL Server");
    }
}
