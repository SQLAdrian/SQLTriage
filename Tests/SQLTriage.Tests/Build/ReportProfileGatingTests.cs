/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace SQLTriage.Tests.Build;

/// <summary>
/// The per-report community rule and the report catalog, held by the TEST project. They used to sit
/// on the app's runtime build-profile store, which was deleted when build-time authoring of
/// buildprofile.json moved out of the app (it is authored in the operator console, internal
/// tooling). The build never read them: buildprofile.targets enforces the same fail-closed rule on
/// its own. They stay because <see cref="ReportProfileGatingTests"/> is the only guard that the
/// COMMITTED buildprofile.json keeps exactly the three keepers on and every other report off.
/// </summary>
internal static class CommunityReportCatalog
{
    /// <summary>The report keys a community build always keeps (the three keepers).</summary>
    public static readonly IReadOnlyList<string> CommunityKeeperReports = new[]
    {
        "audit-evidence", "risk-register", "risk-acknowledgement",
        // Lane bundle-community-public-download A7 (ruling 2026-11-11-0045:22): the free findings PDF, failed checks only.
        "findings-pdf",
    };

    /// <summary>The gated report keys: present in community ONLY when their value is exactly "on".
    /// compliance-report was briefly a fourth keeper and is gated ("three keepers only").</summary>
    public static readonly IReadOnlyList<string> GatedReports = new[]
    {
        "executive-summary", "dba-handoff", "hadr-posture",
        "executive-briefing", "cio-executive", "diagnostics-roadmap",
        "compliance-report", "change-plan",
    };

    /// <summary>
    /// The pure fail-closed rule, the same one buildprofile.targets enforces at build time
    /// (SQLTExcludeReport&lt;X&gt; defaults true, cleared only by a literal "on"): a report ships in a
    /// community build ONLY when its profile state is EXACTLY "on" (case-insensitive). null (an
    /// unlisted or future report), "off", or any garbled value is false.
    /// </summary>
    public static bool ReportShipsRule(string? state) =>
        string.Equals(state, "on", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the "reports" object of the COMMITTED buildprofile.json at the repo root. Fails, never
    /// passes, when the file or the object is missing: these facts measure the committed profile and
    /// have nothing to measure without it.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ReadCommittedReports()
    {
        var root = RawPassedScan.RepoRoot();
        var path = Path.Combine(root.FullName, "buildprofile.json");
        Assert.True(File.Exists(path),
            "No buildprofile.json at the repo root " + root.FullName + ", so there is no committed profile to "
            + "measure. These facts read the repo's buildprofile.json and must fail, not pass, without one.");

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var reports = doc.RootElement.EnumerateObject()
            .Where(p => string.Equals(p.Name, "reports", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Value)
            .ToList();
        Assert.True(reports.Count == 1 && reports[0].ValueKind == JsonValueKind.Object,
            path + " carries no single \"reports\" object, so no report disposition can be read from it.");

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in reports[0].EnumerateObject())
            map[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText();
        Assert.True(map.Count > 0, path + " has an empty \"reports\" object, so these facts would pass over nothing.");
        return map;
    }

    public static string? State(IReadOnlyDictionary<string, string> reports, string key) =>
        reports.TryGetValue(key, out var s) ? s : null;
}

/// <summary>
/// Per-report community gating. Every generated report/PDF is one key under "reports" in
/// buildprofile.json; a report ships in a community build ONLY when its value is EXACTLY "on".
/// FAIL-CLOSED: an unlisted/"off"/garbled key is gated. Community KEEPS exactly Audit Evidence, Risk
/// Register, Risk Acknowledgement ("three keepers only"; the compliance-map Export Evidence report
/// was briefly a fourth keeper and is gated).
///
/// These tests pin the RULE (<see cref="CommunityReportCatalog.ReportShipsRule"/>) and the committed
/// profile's dispositions. The build-time mechanism (buildprofile.targets → SQLT_NO_REPORT_&lt;X&gt; →
/// BuildModules.Reports.* → #if-compiled builders) is proven separately by verify-community-build.ps1
/// against .handoff/gated-routes.txt.
/// </summary>
public sealed class ReportProfileGatingTests
{
    // ── 1. The fail-closed rule, deterministically (no file needed) ──────────────────────────

    [Theory]
    [InlineData("on", true)]
    [InlineData("ON", true)]      // case-insensitive
    [InlineData("On", true)]
    [InlineData("off", false)]
    [InlineData("OFF", false)]
    [InlineData("ship", false)]   // module vocabulary is NOT a report "on"
    [InlineData("true", false)]
    [InlineData("1", false)]
    [InlineData("", false)]
    [InlineData("  on  ", false)] // must be exactly "on", not padded
    public void ReportShipsRule_ShipsOnlyOnExactlyOn(string state, bool expected) =>
        Assert.Equal(expected, CommunityReportCatalog.ReportShipsRule(state));

    [Fact]
    public void ReportShipsRule_FailsClosed_OnAnUnlistedKey()
    {
        // THE fail-closed default: a report key absent from the community profile resolves to null,
        // which must be OFF. A future report added to the code without a "reports" entry is gated,
        // never shipped by accident.
        Assert.False(CommunityReportCatalog.ReportShipsRule(null));
    }

    // ── 2. The catalog is coherent ───────────────────────────────────────────────────────────

    [Fact]
    public void KeeperAndGatedCatalogs_AreDisjoint_AndCoverTheNamedReports()
    {
        var keepers = CommunityReportCatalog.CommunityKeeperReports;
        var gated = CommunityReportCatalog.GatedReports;

        // No report is both kept and gated.
        Assert.Empty(keepers.Intersect(gated, StringComparer.OrdinalIgnoreCase));

        // The three named instruments are keepers, and ONLY those three ("three keepers only").
        Assert.Contains("audit-evidence", keepers);
        Assert.Contains("risk-register", keepers);
        Assert.Contains("risk-acknowledgement", keepers);
        Assert.Contains("findings-pdf", keepers);   // A7: the free findings PDF (ruling 2026-11-11-0045:22)
        Assert.Equal(4, keepers.Count);
        Assert.Contains("compliance-report", gated);

        // The deliverables listed as lost to community are gated.
        foreach (var lost in new[] { "executive-summary", "dba-handoff", "hadr-posture",
                                     "executive-briefing", "cio-executive",
                                     "diagnostics-roadmap" })
            Assert.Contains(lost, gated);
    }

    // ── 3. The committed profile actually enforces the split (dev-tree; FAILS off-tree) ─────

    [Fact]
    public void CommittedProfile_KeepsTheThreeInstruments_GatesEverythingElse()
    {
        var reports = CommunityReportCatalog.ReadCommittedReports();

        foreach (var keeper in CommunityReportCatalog.CommunityKeeperReports)
            Assert.True(CommunityReportCatalog.ReportShipsRule(CommunityReportCatalog.State(reports, keeper)),
                $"keeper '{keeper}' must ship in community (expected reports.{keeper} == \"on\").");

        foreach (var gated in CommunityReportCatalog.GatedReports)
            Assert.False(CommunityReportCatalog.ReportShipsRule(CommunityReportCatalog.State(reports, gated)),
                $"gated report '{gated}' must NOT ship in community (expected reports.{gated} != \"on\").");
    }

    [Fact]
    public void CommittedProfile_FailsClosed_ForAReportKeyItHasNeverHeardOf()
    {
        var reports = CommunityReportCatalog.ReadCommittedReports();

        // A brand-new report key that no one added to the profile: gated by default.
        var state = CommunityReportCatalog.State(reports, "a-future-report-nobody-listed-yet");
        Assert.False(CommunityReportCatalog.ReportShipsRule(state));
        Assert.Null(state);
    }
}
