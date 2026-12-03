/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests
{
    public class ComplianceMappingServiceTests
    {
        // ── Helpers ──────────────────────────────────────────────────────────

        private static ComplianceMappingService MakeWithJson(string json)
        {
            var bundle = new FakeBundleAccessor()
                .PutFile("Config/control_mappings.json", json);
            return new ComplianceMappingService(
                NullLogger<ComplianceMappingService>.Instance,
                bundle);
        }

        // The committed Config/control_mappings.json, anchored on the repo root. Absent is a FAILURE: the
        // callers below used to return quietly when a first-hit walk up from the test binary found no
        // copy and the framework list came back empty. Guarded by ShippedConfigResolutionCensusTests.Every_ReadRepoFile_helper_anchors_on_the_repo_root.
        private static ComplianceMappingService MakeWithRealFile()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "control_mappings.json");
            Assert.True(File.Exists(path), "Config/control_mappings.json is not at " + path
                + " (resolved from the repo root that holds SQLTriage.sln); these tests read the committed mapping.");
            var bundle = new FakeBundleAccessor().PutFile("Config/control_mappings.json", File.ReadAllText(path));
            return new ComplianceMappingService(
                NullLogger<ComplianceMappingService>.Instance,
                bundle);
        }

        // ── GetFrameworks — framework count ──────────────────────────────────

        [Fact]
        public void GetFrameworks_ReturnsExpectedCount_ExcludingHidden()
        {
            var svc = MakeWithRealFile();
            var frameworks = svc.GetFrameworks();
            Assert.Equal(30, frameworks.Count); // nothing hidden by default since 2026-06-24 (ISO 27001 un-hidden, SOC 2 added)
        }

        [Fact]
        public void GetFrameworks_IncludeHidden_ReturnsAll30()
        {
            var svc = MakeWithRealFile();
            var allFrameworks = svc.GetFrameworks(includeHidden: true);
            Assert.Equal(30, allFrameworks.Count);
            Assert.Contains("ISO 27001", allFrameworks, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("SOC 2", allFrameworks, StringComparer.OrdinalIgnoreCase);
        }

        [Fact]
        public void GetFrameworks_Default_Shows_Iso27001_AndIso27002()
        {
            // ISO 27001 was hidden by default historically; un-hidden 2026-06-24 (Adrian) so the
            // compliance map surfaces a framework the product names. No frameworks hidden by default now.
            var svc = MakeWithRealFile();
            var frameworks = svc.GetFrameworks();
            Assert.Contains("ISO 27001", frameworks, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("ISO 27002", frameworks, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("SOC 2", frameworks, StringComparer.OrdinalIgnoreCase);
        }

        // ── GetControlsForVaCategory — known Security category ───────────────

        [Fact]
        public void GetControlsForVaCategory_Security_ReturnsMappings()
        {
            var svc = MakeWithRealFile();
            var controls = svc.GetControlsForVaCategory("Security");
            Assert.NotEmpty(controls);
            Assert.All(controls, c =>
            {
                Assert.NotEmpty(c.Framework);
                Assert.NotEmpty(c.ControlId);
            });
        }

        // ── Bundle-locked / empty-bundle behaviour ───────────────────────────

        [Fact]
        public void Returns_Empty_When_Bundle_Locked()
        {
            var bundle = new FakeBundleAccessor().SetLocked();
            var svc = new ComplianceMappingService(
                NullLogger<ComplianceMappingService>.Instance,
                bundle);
            Assert.Empty(svc.GetFrameworks());
            Assert.Empty(svc.GetControlsForVaCategory("Security"));
        }

        [Fact]
        public void GetControlsForVaCategory_NonexistentCategory_ReturnsEmpty()
        {
            var bundle = new FakeBundleAccessor(); // unlocked but no file in bundle
            var svc = new ComplianceMappingService(
                NullLogger<ComplianceMappingService>.Instance,
                bundle);
            Assert.Empty(svc.GetControlsForVaCategory("NonexistentCategory"));
        }

        // ── #87: notTested flag parses, and such a control is dropped from the reverse hint map ──

        [Fact]
        public void NotTestedControl_IsParsed_AndDroppedFromReverseHintMap()
        {
            const string json = @"{
  ""regions"": {
    ""Test"": {
      ""frameworks"": [
        {
          ""name"": ""Test Framework"", ""acronym"": ""TESTFW"",
          ""categories"": [
            { ""id"": ""T-OK"",       ""name"": ""Config Control"",   ""sqlCheckHints"": [""configuration_hardening""] },
            { ""id"": ""T-UNTESTED"", ""name"": ""Untested Control"", ""sqlCheckHints"": [""change_management""], ""notTested"": true, ""notTestedReason"": ""Not tested by SQLTriage."" }
          ]
        }
      ]
    }
  }
}";
            var svc = MakeWithJson(json);

            // Parsed onto the category.
            var untested = svc.GetCategoriesForFramework("TESTFW").Single(c => c.Id == "T-UNTESTED");
            Assert.True(untested.NotTested);
            Assert.Equal("Not tested by SQLTriage.", untested.NotTestedReason);

            // "Configuration" maps to both configuration_hardening and change_management; the
            // notTested control (change_management) must NOT be advertised as satisfiable.
            var controls = svc.GetControlsForVaCategory("Configuration");
            Assert.Contains(controls, c => c.ControlId == "T-OK");
            Assert.DoesNotContain(controls, c => c.ControlId == "T-UNTESTED");
        }

        // ── #87: the real SOX ITGC bundle flags ITGC-CM as notTested ──

        [Fact]
        public void RealFile_SoxItgcChangeManagement_IsFlaggedNotTested()
        {
            var svc = MakeWithRealFile();
            var cats = svc.GetCategoriesForFramework("SOX ITGC");

            var cm = cats.Single(c => c.Id == "ITGC-CM");
            Assert.True(cm.NotTested);
            Assert.False(string.IsNullOrWhiteSpace(cm.NotTestedReason));
        }
    }
}
