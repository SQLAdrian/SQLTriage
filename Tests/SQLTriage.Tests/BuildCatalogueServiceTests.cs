/* In the name of God, the Merciful, the Compassionate */

// Lane patch-currency (2026-11-10): REWRITTEN. Every lookup test reads REAL rows copied verbatim from Microsoft's builds
// list, never an invented build/label pair (brief C10):
//   Fixtures/sql-build-catalogue-2026-11-10.json  the refreshed catalogue (dev c633096b), versions 2008, 2008R2, 2016,
//                                                 2017, 2022, 2025, rows and fix lists verbatim;
//   Fixtures/sql-build-catalogue-2026-07-16.json  the shipped catalogue before the lane (dev 5274ffe0), byte for byte.
// The reference date is pinned (Today), so nothing here rots with the wall clock. The shipped Config file is read only by
// the structure test (Shipped_catalogue_*), which asserts shape, never a date or a count that a refresh moves.
// Row ids (B1-B14, C1-C4, L-order, E1-E7, F1-F5, C19) are the brief's shape table:
// meta evidence/patch-currency-2026-11-10/BRIEF.md sections 3 and 8.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Assessment;
using SQLTriage.Tests.Licensing;
using Xunit;

namespace SQLTriage.Tests
{
    public class BuildCatalogueServiceTests
    {
        // Fixed reference date: the day the refreshed catalogue was retrieved.
        private static readonly DateTime Today = new DateTime(2026, 11, 10);
        private const int Enterprise = 3;   // SERVERPROPERTY('EngineEdition') of a boxed Enterprise/Developer instance
        private static string D(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        private static BuildCatalogueService Build(string json, DateTime? asOf = null) =>
            BuildCatalogueService.FromJson(json, NullLogger<BuildCatalogueService>.Instance, asOf ?? Today);

        private static string Fixture(string name) =>
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

        private static readonly Lazy<string> NovJson = new(() => Fixture("sql-build-catalogue-2026-11-10.json"));
        private static readonly Lazy<string> JulyJson = new(() => Fixture("sql-build-catalogue-2026-07-16.json"));
        private static BuildCatalogueService Nov(DateTime? asOf = null) => Build(NovJson.Value, asOf);
        private static BuildCatalogueService July(DateTime? asOf = null) => Build(JulyJson.Value, asOf);

        private static BuildStatus L(BuildCatalogueService svc, string build) => svc.Lookup(build, Enterprise);

        // ── Availability and the reference's age (C1-C4) ─────────────────────────────────────────────────────────────

        [Fact]
        public void Available_WhenJsonValid_IsTrue()
        {
            var svc = Nov();
            Assert.True(svc.IsAvailable);
            Assert.Equal("2026-11-10T01:35:22Z", svc.LastUpdated);
        }

        [Fact]
        public void Available_WhenJsonMalformed_IsFalse()
        {
            var svc = Build("{ not json at all");
            Assert.False(svc.IsAvailable);
            Assert.Null(svc.LastUpdated);
        }

        // Rewritten (was Available_WhenEmptyObject_IsTrueButLookupsReturnNull): a lookup never returns null now.
        [Fact]
        public void Available_WhenEmptyObject_IsTrue_and_a_lookup_says_the_build_is_not_in_the_reference()
        {
            var svc = Build("{}");
            Assert.True(svc.IsAvailable);
            var s = L(svc, "16.0.4305.5");
            Assert.Equal(BuildLookupOutcome.NotInReference, s.Outcome);
            Assert.Equal("build 16.0.4305.5 is not in the build reference", BuildCatalogueService.Describe(s).Headline);
        }

        [Fact]
        public void AgeInDays_ComputedFromCatalogueLastUpdated_NotWallClock()
        {
            var svc = Build(CatalogueWithLastUpdated(D(Today.AddDays(-14))));
            Assert.Equal(14, svc.AgeInDays);
        }

        [Fact]
        public void AgeInDays_WhenLastUpdatedMissing_IsNull()
        {
            Assert.Null(Build("{}").AgeInDays);
        }

        [Fact]
        public void AgeInDays_WhenLastUpdatedUnparsable_IsNull()
        {
            Assert.Null(Build(CatalogueWithLastUpdated("not-a-date")).AgeInDays);
        }

        [Fact]
        public void AgeInDays_WhenLastUpdatedInFuture_ClampsToZero()
        {
            Assert.Equal(0, Build(CatalogueWithLastUpdated(D(Today.AddDays(5)))).AgeInDays);
        }

        [Fact]
        public void IsStale_AtExactlyThirtyDays_IsFalse()
        {
            // Threshold is "older than 30 days" — exactly 30 is not yet stale.
            Assert.False(Build(CatalogueWithLastUpdated(D(Today.AddDays(-30)))).IsStale);
        }

        [Fact]
        public void IsStale_AtThirtyOneDays_IsTrue()
        {
            Assert.True(Build(CatalogueWithLastUpdated(D(Today.AddDays(-31)))).IsStale);
        }

        // C6 (fix round 2, G2): with no pinned date (the production path) the age is read from the clock, so a catalogue
        // stamped 31 days before today is stale and one stamped 29 days before is not.
        [Theory]
        [InlineData(31, true)]
        [InlineData(29, false)]
        public void C6_unpinned_service_reads_the_clock_for_age_and_staleness(int daysOld, bool stale)
        {
            var json = CatalogueWithLastUpdated(D(DateTime.UtcNow.Date.AddDays(-daysOld)));
            var svc = BuildCatalogueService.FromJson(json, NullLogger<BuildCatalogueService>.Instance);
            Assert.Equal(stale, svc.IsStale);
            Assert.InRange(svc.AgeInDays!.Value, daysOld, daysOld + 1);   // +1: the test may straddle UTC midnight
        }

        // C3 (rewritten, was IsStale_WhenCatalogueUnavailable_IsFalse): an unknown age is stale.
        [Theory]
        [InlineData("{ not json at all")]
        [InlineData("{}")]
        [InlineData("{ \"lastUpdated\": \"not-a-date\", \"versions\": {} }")]
        public void C3_IsStale_WhenAgeUnknown_IsTrue(string json)
        {
            Assert.True(Build(json).IsStale);
        }

        // C3: a real catalogue whose stamp is missing says so, on a real row, and never reads "no newer update known as of".
        [Fact]
        public void C3_undated_reference_says_it_has_no_date_on_an_exact_latest_build()
        {
            var node = JsonNode.Parse(NovJson.Value)!;
            node["lastUpdated"] = null;
            var d = Build(node.ToJsonString()).DescribeServer("16.0.4305.5", Enterprise);
            Assert.Equal(PatchVerdict.CannotTell, d.Verdict);
            Assert.Equal("build reference has no date", d.ReferenceNote);
            Assert.True(d.ReferenceIsWarning);
            Assert.Equal("no newer update known (the build reference has no date)", d.Headline);
        }

        // C1: a fresh reference and an exact build on the newest row of its track.
        [Fact]
        public void C1_fresh_reference_exact_latest_build_reads_no_newer_update_known_as_of_the_reference_date()
        {
            var d = Nov().DescribeServer("16.0.4305.5", Enterprise);
            Assert.Equal(PatchVerdict.NoNewerKnown, d.Verdict);
            Assert.Equal("no newer update known as of 2026-11-10", d.Headline);
            Assert.Equal("build reference dated 2026-11-10", d.ReferenceNote);
            Assert.False(d.ReferenceIsWarning);
        }

        // C2: a stale reference: an exact, 0-behind build is never bare "Current" and says the reference's age.
        [Fact]
        public void C2_stale_reference_zero_behind_reads_no_newer_update_known_with_the_age()
        {
            var d = July().DescribeServer("16.0.4255.1", Enterprise);   // the July file's newest 2022 row (CU25)
            Assert.Equal(PatchVerdict.CannotTell, d.Verdict);
            Assert.Equal("no newer update known as of 2026-07-16", d.Headline);
            Assert.Equal("build reference is 117 days old (dated 2026-07-16)", d.ReferenceNote);
            Assert.True(d.ReferenceIsWarning);
            Assert.Contains("Build reference is 117 days old (dated 2026-07-16).", d.RiskStory);
        }

        // C4 (C13 wording): a reference that could not be loaded, and one that could not be read.
        [Fact]
        public void C4_unavailable_reference_says_patch_level_not_assessed_and_never_silent()
        {
            var locked = new BuildCatalogueService(NullLogger<BuildCatalogueService>.Instance, new FakeBundleAccessor().SetLocked());
            Assert.False(locked.IsAvailable);
            var a = locked.DescribeServer("16.0.4305.5", Enterprise);
            Assert.Equal(PatchVerdict.NotAssessed, a.Verdict);
            Assert.Equal("patch level not assessed: the build reference could not be loaded", a.Headline);

            var b = Build("{ not json at all").DescribeServer("16.0.4305.5", Enterprise);
            Assert.Equal("patch level not assessed: the build reference could not be read", b.Headline);

            Assert.Equal("patch level not assessed: the build reference could not be loaded", BuildCatalogueService.DescribeNoCatalogue().Headline);
        }

        // ── The branch rule (C2 ruling) over real rows ───────────────────────────────────────────────────────────────

        [Fact]
        public void B1_cu_track_counts_only_higher_rows_of_the_same_track()
        {
            var s = L(Nov(), "16.0.4275.2");   // CU26 + GDR
            Assert.Equal(BuildLookupOutcome.Assessed, s.Outcome);
            Assert.True(s.ExactBuildKnown);
            Assert.Equal(PatchTrack.Cu, s.Track);
            Assert.Equal(2, s.UpdatesBehind);
            Assert.Equal(new[] { "16.0.4295.3", "16.0.4305.5" }, s.MissedUpdates.Select(m => m.Build));
            Assert.Equal("16.0.4305.5", s.LatestOnTrackBuild);
            Assert.Equal(35, s.DaysBehind);   // 2026-09-08 -> 2026-10-13
            var d = BuildCatalogueService.Describe(s);
            Assert.Equal(PatchVerdict.Behind, d.Verdict);
            Assert.Equal("2 updates behind", d.Headline);
        }

        [Fact]
        public void B2_gdr_track_counts_gdr_rows_only_and_names_the_cu_branch()
        {
            var s = L(Nov(), "16.0.1200.5");   // RTM + GDR
            Assert.Equal(PatchTrack.Gdr, s.Track);
            Assert.Equal(1, s.UpdatesBehind);
            Assert.Equal("16.0.1210.3", s.MissedUpdates.Single().Build);
            var d = BuildCatalogueService.Describe(s);
            Assert.Contains("a CU branch exists (latest CU27 + GDR, 16.0.4305.5)", d.Notes);
        }

        [Fact]
        public void B2a_exact_rtm_row_is_on_the_gdr_track_nineteen_behind()
        {
            var s = L(Nov(), "16.0.1000.6");
            Assert.Equal(PatchTrack.Gdr, s.Track);
            Assert.Equal(19, s.UpdatesBehind);
            Assert.Contains("a CU branch exists (latest CU27 + GDR, 16.0.4305.5)", BuildCatalogueService.Describe(s).Notes);
        }

        [Fact]
        public void B2b_cu_track_across_the_4xxx_to_5xxx_jump()
        {
            var s = L(Nov(), "17.0.4085.5");   // 2025 CU8 + GDR
            Assert.Equal(PatchTrack.Cu, s.Track);
            Assert.Equal(new[] { "17.0.5005.3", "17.0.5015.4", "17.0.5035.5" }, s.MissedUpdates.Select(m => m.Build));
        }

        [Fact]
        public void B12_older_baseline_is_zero_behind_on_its_own_track_and_names_the_newer_service_pack()
        {
            var s = L(Nov(), "13.0.5893.48");   // 2016 SP2 CU17 + GDR
            Assert.Equal("SP2", s.BaselineLabel);
            Assert.Equal(PatchTrack.Cu, s.Track);
            Assert.Equal(0, s.UpdatesBehind);
            var d = BuildCatalogueService.Describe(s);
            Assert.Contains("a newer service pack exists (SP3, 13.0.6300.2)", d.Notes);
            Assert.Equal("Out of support (extended support ended 2026-07-14)", d.Lifecycle);
        }

        [Fact]
        public void B13_sp3_gdr_is_never_behind_because_of_the_sibling_feature_pack_line()
        {
            var s = L(Nov(), "13.0.6500.1");   // 2016 SP3 + GDR; 13.0.7095.1 (feature pack + GDR) is the version's latestBuild
            Assert.Equal("SP3", s.BaselineLabel);
            Assert.Equal(PatchTrack.Gdr, s.Track);
            Assert.Equal(0, s.UpdatesBehind);
            Assert.Null(s.NewerServicePackBuild);
            Assert.False(s.NewerThanReference);
        }

        [Theory]
        [InlineData("10.00.6556.0", "SP4", 1)]   // 2008 SP4 security row above the final CU
        [InlineData("10.0.6814.4", "SP4", 0)]    // 2008 'SP4 GDR', the version's last row
        [InlineData("14.0.3490.10", "RTM", 10)]  // 2017 type 'Azure' (Azure Connect Feature Pack)
        public void B14_security_rows_above_the_final_cu_are_on_the_cu_track_by_build_number(string build, string baseline, int behind)
        {
            var s = L(Nov(), build);
            Assert.Equal(baseline, s.BaselineLabel);
            Assert.Equal(PatchTrack.Cu, s.Track);
            Assert.Equal(behind, s.UpdatesBehind);
        }

        // B3 (rewritten, was Lookup_BuildAboveLatest_MatchesLatest, which pinned the rewrite this lane removes).
        [Fact]
        public void B3_newer_than_the_reference_keeps_the_detected_build_and_says_refresh()
        {
            var s = L(July(), "16.0.4305.5");   // NEW2022's build against the July file (newest 2022 row 16.0.4255.1)
            Assert.Equal("16.0.4305.5", s.DetectedBuild);
            Assert.True(s.NewerThanReference);
            Assert.Equal(0, s.UpdatesBehind);
            var d = BuildCatalogueService.Describe(s);
            Assert.Equal(PatchVerdict.CannotTell, d.Verdict);
            Assert.Equal("build 16.0.4305.5 is newer than the build reference (dated 2026-07-16): refresh it", d.Headline);
        }

        // B3a (fix round 2, G3; was B4 on this build, which pinned NewerThanReference false): OLD2017's build against the
        // July file sits above every RTM + GDR row the July file has (newest 14.0.2110.2) and below 14.0.3xxx. Newer than
        // its track is newer than the reference: the branch still comes from the nearest lower row, nothing is counted.
        [Fact]
        public void B3a_old2017_build_above_its_gdr_track_in_the_july_file_is_newer_than_the_reference()
        {
            var s = L(July(), "14.0.2140.2");
            Assert.False(s.ExactBuildKnown);
            Assert.True(s.NewerThanReference);
            Assert.Equal(PatchTrack.Gdr, s.Track);
            Assert.Equal("14.0.2110.2", s.MatchedBuild);
            Assert.Equal("14.0.2140.2", s.DetectedBuild);
            var d = BuildCatalogueService.Describe(s);
            Assert.Equal(PatchVerdict.CannotTell, d.Verdict);
            Assert.Equal("build 14.0.2140.2 is newer than the build reference (dated 2026-07-16): refresh it", d.Headline);
        }

        // B3a (fix round 2, G3): the next 2017 GDR after OLD2017's (14.0.2150.1, not yet a Microsoft build) against the
        // refreshed file, whose newest RTM + GDR row is 14.0.2140.2 and whose newest 2017 row is 14.0.3560.2.
        [Fact]
        public void B3a_build_above_the_newest_row_of_its_track_below_the_majors_newest_is_newer_than_the_reference()
        {
            var s = L(Nov(), "14.0.2150.1");
            Assert.False(s.ExactBuildKnown);
            Assert.Equal(PatchTrack.Gdr, s.Track);
            Assert.True(s.NewerThanReference);
            Assert.Equal(0, s.UpdatesBehind);
            var d = BuildCatalogueService.Describe(s);
            Assert.Equal(PatchVerdict.CannotTell, d.Verdict);
            Assert.Equal("build 14.0.2150.1 is newer than the build reference (dated 2026-11-10): refresh it", d.Headline);

            var exact = L(Nov(), "14.0.2140.2");   // OLD2017's build, the newest RTM + GDR row: an exact row is never newer
            Assert.True(exact.ExactBuildKnown);
            Assert.False(exact.NewerThanReference);
        }

        // B4 with a count: a build between two CU-track rows of the refreshed file (16.0.4280.0 is not a Microsoft build).
        // It takes its branch from the nearest lower row and says so. G6 (fix round 2): no days figure, since the nearest
        // lower row's release date is not the installed build's.
        [Fact]
        public void B4_absent_build_between_two_rows_counts_from_the_nearest_lower_row()
        {
            var s = L(Nov(), "16.0.4280.0");
            Assert.False(s.ExactBuildKnown);
            Assert.False(s.NewerThanReference);
            Assert.Equal("16.0.4275.2", s.MatchedBuild);
            Assert.Equal(2, s.UpdatesBehind);
            Assert.Null(s.DaysBehind);
            var d = BuildCatalogueService.Describe(s);
            Assert.Equal(PatchVerdict.Behind, d.Verdict);
            Assert.Contains("exact build not in the reference (nearest lower: 16.0.4275.2, CU26 + GDR)", d.Notes);
            Assert.Contains((BuildCatalogueService.Wording.BehindLabel, "2 updates behind"), d.Details);
            Assert.DoesNotContain("days after the installed build", d.RiskStory);
        }

        [Theory]
        [InlineData(5)]   // Azure SQL Database
        [InlineData(6)]   // Synapse dedicated
        [InlineData(8)]   // Managed Instance (ProductVersion 12.0.2000.8)
        [InlineData(9)]   // Azure SQL Edge
        [InlineData(11)]  // Synapse serverless
        [InlineData(12)]  // Fabric
        [InlineData(0)]
        [InlineData(99)]
        public void B5_engine_edition_outside_1_to_4_is_cloud_managed_never_resolved_by_version(int edition)
        {
            var s = Nov().Lookup("12.0.2000.8", edition);
            Assert.Equal(BuildLookupOutcome.CloudManaged, s.Outcome);
            Assert.Equal($"cloud-managed or not a boxed SQL Server (engine edition {edition}): no patch level to assess",
                BuildCatalogueService.Describe(s).Headline);
        }

        [Fact]
        public void B5_engine_edition_unread_is_not_assessed()
        {
            var d = Nov().DescribeServer("16.0.4305.5", null);
            Assert.Equal(PatchVerdict.NotAssessed, d.Verdict);
            Assert.Equal("patch level not assessed: the server's engine edition could not be read", d.Headline);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void B5_boxed_editions_are_assessed(int edition)
        {
            Assert.Equal(BuildLookupOutcome.Assessed, Nov().Lookup("16.0.4305.5", edition).Outcome);
        }

        // B6 (rewritten, was Lookup_NonNumericMajor / Lookup_UnknownMajorVersion / Lookup_VersionNotInCatalogue).
        [Theory]
        [InlineData("18.0.1000.0")]
        [InlineData("9.0.5000.0")]
        [InlineData("notaversion")]
        [InlineData("15.0.4500.2")]   // 2019: not in the fixture's six versions
        public void B6_unknown_major_or_unparseable_build_is_not_in_the_reference(string build)
        {
            var d = Nov().DescribeServer(build, Enterprise);
            Assert.Equal(PatchVerdict.NotAssessed, d.Verdict);
            Assert.Equal($"build {build} is not in the build reference", d.Headline);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void C5_version_unread_is_not_assessed(string? build)
        {
            Assert.Equal("patch level not assessed: the server version could not be read", Nov().DescribeServer(build, Enterprise).Headline);
        }

        // B7: 2008 vs 2008 R2, leading zeros, three-part strings (rewritten, was Lookup_MajorVersionMaps_AsExpected and
        // Lookup_BuildWithFewerSegments_StillCompares).
        [Theory]
        [InlineData("10.00.1600.22", "2008", true)]    // the row as written, leading zeros
        [InlineData("10.0.1600.22", "2008", true)]     // the same build as SQL Server reports it
        [InlineData("10.50.1600.1", "2008R2", true)]
        [InlineData("13.0.6300.2", "2016", true)]
        [InlineData("14.0.1000.169", "2017", true)]
        [InlineData("16.0.4275", "2022", false)]       // three parts: below 16.0.4275.2, not equal to it
        [InlineData("17.0.1000.7", "2025", true)]
        public void B7_major_resolution_and_build_comparison(string build, string major, bool exact)
        {
            var s = L(Nov(), build);
            Assert.Equal(BuildLookupOutcome.Assessed, s.Outcome);
            Assert.Equal(major, s.MajorVersion);
            Assert.Equal(exact, s.ExactBuildKnown);
        }

        // B11 (rewritten, was Lookup_BuildBeforeFirstEntry_ReturnsNull).
        [Fact]
        public void B11_build_older_than_every_row_is_pre_release_never_current()
        {
            var d = Nov().DescribeServer("16.0.600.9", Enterprise);
            Assert.Equal(PatchVerdict.NotAssessed, d.Verdict);
            Assert.Equal("build 16.0.600.9 is older than every build in the reference (pre-release?)", d.Headline);
        }

        // L-order: the July file's 2008 SP1 row has no release date. Ordering by date put it first and counted nothing.
        [Fact]
        public void L_order_rows_with_a_null_date_are_ordered_and_counted_by_build_number()
        {
            var s = L(July(), "10.00.2531.00");   // 2008 SP1, releaseDate null in the July file
            Assert.Null(s.MatchedReleaseDate);
            Assert.Equal(PatchTrack.Gdr, s.Track);
            Assert.Equal("10.00.2573.00", s.MissedUpdates.Single().Build);
            Assert.Null(s.DaysBehind);
            var d = BuildCatalogueService.Describe(s);
            Assert.Contains((BuildCatalogueService.Wording.BehindLabel, "1 update behind"), d.Details);
            Assert.DoesNotContain("released", d.RiskStory);
        }

        // ── Lifecycle (real dates, pinned reference days) ────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("16.0.4305.5", "2026-11-10", LifecycleStatusKind.Mainstream, "Mainstream support (ends 2028-01-11)")]
        [InlineData("16.0.4305.5", "2027-06-01", LifecycleStatusKind.MainstreamEndingSoon, "Mainstream support ending soon (ends 2028-01-11)")]
        [InlineData("14.0.2140.2", "2026-11-10", LifecycleStatusKind.ExtendedSupportOnly, "Extended support only (mainstream ended 2022-10-11, extended ends 2027-10-12)")]
        [InlineData("13.0.6500.1", "2026-11-10", LifecycleStatusKind.OutOfSupport, "Out of support (extended support ended 2026-07-14)")]
        public void Lifecycle_from_the_reference_dates(string build, string asOf, LifecycleStatusKind kind, string text)
        {
            var s = L(Nov(DateTime.Parse(asOf, CultureInfo.InvariantCulture)), build);
            Assert.Equal(kind, s.LifecycleStatus);
            Assert.Equal(text, BuildCatalogueService.Describe(s).Lifecycle);
        }

        // P2 (rewritten, was Lifecycle_BothDatesNull_DefaultsToMainstream): null dates are Unknown, never Mainstream.
        [Fact]
        public void Lifecycle_both_dates_null_is_unknown_never_mainstream()
        {
            var node = JsonNode.Parse(NovJson.Value)!;
            node["versions"]!["2008"]!["mainstreamSupportEnds"] = null;
            node["versions"]!["2008"]!["extendedSupportEnds"] = null;
            var s = L(Build(node.ToJsonString()), "10.0.6814.4");
            Assert.Equal(LifecycleStatusKind.Unknown, s.LifecycleStatus);
            Assert.Equal("Support dates unknown: the build reference lists none for this version", BuildCatalogueService.Describe(s).Lifecycle);
        }

        // ── Fix lists (F1-F5) ────────────────────────────────────────────────────────────────────────────────────────

        // F5: the wording proposed to Adrian (brief Input F), from the real fix sheet.
        [Fact]
        public void F5_missed_fixes_by_area_and_the_gdr_fixes_with_kb_links()
        {
            var d = Nov().DescribeServer("16.0.4275.2", Enterprise);
            Assert.Equal(new[]
            {
                "Microsoft lists 65 fixes in the updates you are missing.",
                "By area: Replication 12, Security Infrastructure 8, Backup Restore 7, PolyBase 7, Programmability 5, other areas 26.",
                "23 of them shipped in a security update (GDR); each is listed below with its Microsoft KB link.",
            }, d.FixLines);
            Assert.Equal(23, d.GdrFixes.Count);
            Assert.All(d.GdrFixes, f => Assert.StartsWith("https://support.microsoft.com/", f.KbUrl));
            Assert.Equal(
                "This server is 2 updates behind on the CU branch. Installed: 16.0.4275.2 (CU26 + GDR). Latest: 16.0.4305.5 (CU27 + GDR, 2026-10-13). "
                + "Microsoft lists 65 fixes in the updates you are missing. By area: Replication 12, Security Infrastructure 8, Backup Restore 7, "
                + "PolyBase 7, Programmability 5, other areas 26. 23 of them shipped in a security update (GDR); each is listed below with its "
                + "Microsoft KB link. Build reference dated 2026-11-10. Source: Microsoft SQL Server builds list, retrieved 2026-11-10.",
                d.Summary);
            // The source has no CVE and no severity column: neither is ever shown.
            Assert.DoesNotContain("CVE", d.Summary);
        }

        // F1: fix rows are read per build.
        [Fact]
        public void F1_fix_rows_are_carried_per_missed_build()
        {
            var s = L(Nov(), "16.0.4275.2");
            Assert.Equal(65, s.MissedFixes.Count);
            Assert.All(s.MissedFixes, f => Assert.Contains(f.Build, new[] { "16.0.4295.3", "16.0.4305.5" }));
        }

        // F2: missed updates Microsoft lists no fixes for.
        [Fact]
        public void F2_missed_updates_without_fix_rows_are_counted_and_said()
        {
            var d = Nov().DescribeServer("16.0.1000.6", Enterprise);
            Assert.Contains("Microsoft lists no fixes for 2 of the missed updates.", d.FixLines);
            Assert.Contains("Microsoft lists 112 fixes in the updates you are missing.", d.FixLines);
        }

        // F4: a version with no fix sheet.
        [Fact]
        public void F4_version_without_a_fix_sheet_says_microsoft_publishes_none()
        {
            var d = Nov().DescribeServer("13.0.5026.0", Enterprise);   // 2016 SP2 RTM row: 5 SP2 GDR rows above it
            Assert.Equal(PatchVerdict.Behind, d.Verdict);
            Assert.Equal(new[] { "Microsoft publishes no fix list for this version in its builds file." }, d.FixLines);
        }

        // ── C19: the expected live lines, as unit tests over both files ──────────────────────────────────────────────

        [Fact]
        public void C19_new2022_against_the_refreshed_catalogue()
        {
            var s = L(Nov(), "16.0.4305.5");
            Assert.True(s.ExactBuildKnown);
            Assert.Equal(PatchTrack.Cu, s.Track);
            Assert.Equal(0, s.UpdatesBehind);
            var d = BuildCatalogueService.Describe(s);
            Assert.Equal("no newer update known as of 2026-11-10", d.Headline);
            Assert.Equal("Mainstream support (ends 2028-01-11)", d.Lifecycle);
            Assert.Equal(C19New2022Message, d.EngineMessage);
        }

        [Fact]
        public void C19_old2017_against_the_refreshed_catalogue()
        {
            var s = L(Nov(), "14.0.2140.2");
            Assert.True(s.ExactBuildKnown);
            Assert.Equal(PatchTrack.Gdr, s.Track);
            Assert.Equal(0, s.UpdatesBehind);
            var d = BuildCatalogueService.Describe(s);
            Assert.Contains("a CU branch exists (latest CU31 + GDR, 14.0.3560.2)", d.Notes);
            Assert.Equal("Extended support only (mainstream ended 2022-10-11, extended ends 2027-10-12)", d.Lifecycle);
            Assert.Equal(C19Old2017Message, d.EngineMessage);
        }

        [Fact]
        public void C19_new2022_against_the_july_catalogue_is_newer_than_the_reference()
        {
            var d = July().DescribeServer("16.0.4305.5", Enterprise);
            Assert.Equal("build 16.0.4305.5 is newer than the build reference (dated 2026-07-16): refresh it", d.Headline);
            Assert.Equal("build reference is 117 days old (dated 2026-07-16)", d.ReferenceNote);
        }

        [Fact]
        public void C19_old2017_against_the_july_catalogue_is_newer_than_its_track_and_stale()
        {
            // Was B4 ("nearest lower" note) until fix round 2 (G3, brief section 10 row B3a): 14.0.2140.2 sits above every
            // RTM + GDR row of the July file, so it is newer than the reference; B3a_old2017_... pins the status fields.
            var d = July().DescribeServer("14.0.2140.2", Enterprise);
            Assert.Equal(PatchVerdict.CannotTell, d.Verdict);
            Assert.Equal("build 14.0.2140.2 is newer than the build reference (dated 2026-07-16): refresh it", d.Headline);
            Assert.Equal("build reference is 117 days old (dated 2026-07-16)", d.ReferenceNote);
        }

        /// <summary>The LatestCU row messages C19 expects live on the two rig instances (refreshed catalogue, 2026-11-10).
        /// PatchCurrencyLiveTests asserts the same strings against the real engine path.</summary>
        internal const string C19New2022Message =
            "Build 16.0.4305.5: 0 updates behind on the CU branch; latest 16.0.4305.5 (CU27 + GDR, 2026-10-13); build reference dated 2026-11-10";
        internal const string C19Old2017Message =
            "Build 14.0.2140.2: 0 updates behind on the GDR branch; latest 14.0.2140.2 (RTM + GDR, 2026-10-13); "
            + "a CU branch exists (latest CU31 + GDR, 14.0.3560.2); build reference dated 2026-11-10";

        // ── E1-E7: the SQL Assessment LatestCU post-filter ───────────────────────────────────────────────────────────

        private static AssessmentResult EngineLatestCu(string server) => new()
        {
            CheckId = "LatestCU", DisplayName = "SQL Server instance is not up to date", Message = "engine row",
            Status = "Failed", Severity = "Warning", RawSeverity = "Medium", TargetName = $"Server[@Name='{server}']",
        };

        private static AssessmentResult Other(string server) => new()
        {
            CheckId = "XpCmdShellOn", Message = "other", Status = "Failed", Severity = "Low", TargetName = $"Server[@Name='{server}']",
        };

        [Fact]
        public void E1_engine_latestcu_rows_are_removed_and_one_catalogue_row_added()
        {
            var patch = Nov().DescribeServer("16.0.4275.2", Enterprise);
            var rows = SqlAssessmentService.ReplaceLatestCuRows(
                new List<AssessmentResult> { EngineLatestCu("S1"), Other("S1"), EngineLatestCu("S1") }, patch, "S1");
            var cu = Assert.Single(rows, r => r.CheckId == "LatestCU");
            Assert.Equal(patch.EngineMessage, cu.Message);
            Assert.Contains(rows, r => r.CheckId == "XpCmdShellOn");
        }

        [Fact]
        public void E2_no_engine_row_still_gets_one_catalogue_row()
        {
            var rows = SqlAssessmentService.ReplaceLatestCuRows(new List<AssessmentResult> { Other("S1") },
                Nov().DescribeServer("16.0.4305.5", Enterprise), "S1");
            var cu = Assert.Single(rows, r => r.CheckId == "LatestCU");
            Assert.Equal("Server[@Name='S1']", cu.TargetName);
        }

        [Fact]
        public void E3_behind_is_a_finding_at_the_engine_rules_medium_level()
        {
            var row = SqlAssessmentService.LatestCuRow(Nov().DescribeServer("16.0.4275.2", Enterprise), "S1");
            Assert.Equal("Failed", row.Status);
            Assert.Equal("Warning", row.Severity);
            Assert.Equal(AssessmentBucket.Finding, AssessmentResultClassifier.BucketOf(row));
            Assert.Equal("Build 16.0.4275.2: 2 updates behind on the CU branch; latest 16.0.4305.5 (CU27 + GDR, 2026-10-13); "
                + "build reference dated 2026-11-10", row.Message);
        }

        [Fact]
        public void E4_zero_behind_on_a_fresh_reference_is_informational_never_passed()
        {
            var row = SqlAssessmentService.LatestCuRow(Nov().DescribeServer("16.0.4305.5", Enterprise), "S1");
            Assert.Equal(AssessmentResultClassifier.StatusFor(AssessmentOutcome.Info), row.Status);
            Assert.Equal("Information", row.Severity);
            Assert.Equal(AssessmentBucket.Info, AssessmentResultClassifier.BucketOf(row));
            Assert.Equal(C19New2022Message, row.Message);
        }

        [Theory]
        [InlineData("july", "16.0.4255.1", 3)]   // stale reference, exact, 0 behind
        [InlineData("july", "16.0.4305.5", 3)]   // B3 newer than the reference
        [InlineData("nov", "12.0.2000.8", 8)]    // B5 cloud-managed
        [InlineData("nov", "18.0.1000.0", 3)]    // B6 unknown
        [InlineData("nov", "16.0.600.9", 3)]     // B11 pre-release
        [InlineData("july", "14.0.2140.2", 3)]   // B4 not exact
        public void E5_anything_the_reference_cannot_vouch_for_is_a_not_run_row(string file, string build, int edition)
        {
            var svc = file == "july" ? July() : Nov();
            var patch = svc.DescribeServer(build, edition);
            var row = SqlAssessmentService.LatestCuRow(patch, "S1");
            Assert.Equal(AssessmentBucket.NotRun, AssessmentResultClassifier.BucketOf(row));
            Assert.Equal(patch.EngineMessage, row.Message);
        }

        // C5: GetServerInfoAsync failed (ProductVersion null); and no catalogue service at all.
        [Fact]
        public void E5_version_unread_and_no_catalogue_are_not_run_rows_with_the_reason()
        {
            var unread = SqlAssessmentService.LatestCuRow(Nov().DescribeServer(null, null), "S1");
            Assert.Equal(AssessmentBucket.NotRun, AssessmentResultClassifier.BucketOf(unread));
            Assert.StartsWith("patch level not assessed: the server version could not be read", unread.Message);

            var none = SqlAssessmentService.LatestCuRow(BuildCatalogueService.DescribeNoCatalogue(), "S1");
            Assert.Equal(AssessmentBucket.NotRun, AssessmentResultClassifier.BucketOf(none));
            Assert.Equal("patch level not assessed: the build reference could not be loaded", none.Message);
        }

        // E6: the engine failed; the fallback's not-run LatestCU row (a ruleset definition) is replaced by the catalogue row.
        [Fact]
        public void E6_fallback_not_run_latestcu_is_replaced_by_the_catalogue_row()
        {
            var fallback = AssessmentResultClassifier.NotRunRow("LatestCU", "SQL Server version is not supported",
                "Microsoft SQL Assessment engine did not run on this server: boom", "Server[@Name='S1']", "Server");
            var rows = SqlAssessmentService.ReplaceLatestCuRows(new List<AssessmentResult> { fallback },
                Nov().DescribeServer("14.0.2140.2", Enterprise), "S1");
            var cu = Assert.Single(rows);
            Assert.Equal(C19Old2017Message, cu.Message);
            Assert.Equal(AssessmentBucket.Info, AssessmentResultClassifier.BucketOf(cu));
        }

        // E6 / C7: the free-tier built-in fallback no longer carries CFG003 (its string compare of ProductVersion).
        [Fact]
        public void E6_builtin_fallback_checks_carry_no_version_check_of_their_own()
        {
            var svc = new SqlAssessmentService(NullLogger<SqlAssessmentService>.Instance, connectionManager: null!,
                bundle: new FakeBundleAccessor().SetLocked());
            var (checks, _, fromRuleset) = svc.GetCheckDefinitions();
            Assert.False(fromRuleset);
            Assert.DoesNotContain(checks, c => c.CheckId == "CFG003");
            Assert.DoesNotContain(checks, c => (c.Sql ?? "").Contains("ProductVersion", StringComparison.OrdinalIgnoreCase));
        }

        // E7 (C20): same build and branch merge into one row naming both servers; different builds stay apart.
        [Fact]
        public void E7_multi_server_merge_keeps_one_row_per_distinct_build()
        {
            var nov = Nov();
            AssessmentSummary One(string server, string build) => AssessmentSummary.FromResults(
                SqlAssessmentService.ReplaceLatestCuRows(new List<AssessmentResult>(), nov.DescribeServer(build, Enterprise), server));
            var merged = SqlAssessmentService.MergeResults(new[]
            {
                One("A", "16.0.4305.5"), One("B", "16.0.4305.5"), One("C", "14.0.2140.2"),
            });
            var cu = merged.Results.Where(r => r.CheckId == "LatestCU").ToList();
            Assert.Equal(2, cu.Count);
            var shared = cu.Single(r => r.Message == C19New2022Message);
            Assert.Contains("A", shared.TargetName);
            Assert.Contains("B", shared.TargetName);
            Assert.Contains(cu, r => r.Message == C19Old2017Message);
        }

        // ── Wording (the one place) ─────────────────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(1, "1 update behind")]
        [InlineData(2, "2 updates behind")]
        public void Wording_says_updates_behind_never_cus(int n, string expected)
        {
            Assert.Equal(expected, BuildCatalogueService.Wording.UpdatesBehind(n));
        }

        // G5 (fix round 2): the Extended Support risk sentence, on a real 2017 row (extended support ends 2027-10-12).
        [Fact]
        public void Wording_extended_support_risk_says_microsoft_still_issues_security_updates()
        {
            const string expected = "In Extended Support only: Microsoft still issues security updates and no feature work or design changes.";
            Assert.Equal(expected, BuildCatalogueService.Wording.LifecycleRisk(LifecycleStatusKind.ExtendedSupportOnly));
            Assert.StartsWith(expected, Nov().DescribeServer("14.0.2140.2", Enterprise).RiskStory);
        }

        // Fix round 4 (gate G-1): Microsoft shipped security updates after extended end for 2008, 2008 R2 and 2012
        // (2023-02-14 rows in the catalogue) and sells ESUs, so the out-of-support sentence states the end date fact only.
        [Fact]
        public void Wording_out_of_support_risk_states_the_end_of_support_and_claims_nothing_about_updates()
        {
            Assert.Equal("Out of Microsoft support: extended support for this version has ended.",
                BuildCatalogueService.Wording.LifecycleRisk(LifecycleStatusKind.OutOfSupport));
        }

        // ── Bundle path ─────────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void Bundle_WithRealCatalogueJson_IsAvailable()
        {
            var bundle = new FakeBundleAccessor().PutFile("Config/sql-build-catalogue.json", LoadRealCatalogueJson());
            var svc = new BuildCatalogueService(NullLogger<BuildCatalogueService>.Instance, bundle);
            Assert.True(svc.IsAvailable);
            Assert.False(string.IsNullOrEmpty(svc.LastUpdated));
        }

        // Rewritten (was Bundle_Catalogue_KnowsAbout2022Major, which accepted the rewrite to the newest row).
        [Fact]
        public void Bundle_Catalogue_KnowsAbout2022Major_and_keeps_a_newer_build_as_detected()
        {
            var bundle = new FakeBundleAccessor().PutFile("Config/sql-build-catalogue.json", LoadRealCatalogueJson());
            var svc = new BuildCatalogueService(NullLogger<BuildCatalogueService>.Instance, bundle);
            var s = svc.Lookup("16.0.9999.9", Enterprise);
            Assert.Equal("2022", s.MajorVersion);
            Assert.Equal("16.0.9999.9", s.DetectedBuild);
            Assert.True(s.NewerThanReference);
        }

        // Shipped-catalogue STRUCTURE (cannot rot: no date and no count a refresh moves): nine versions, both lifecycle
        // dates on every one, every source cited.
        [Fact]
        public void Shipped_catalogue_carries_nine_versions_lifecycle_dates_and_its_sources()
        {
            var root = JsonNode.Parse(LoadRealCatalogueJson())!;
            Assert.False(string.IsNullOrWhiteSpace((string?)root["lastUpdated"]));
            var sources = root["sources"]!;
            Assert.StartsWith("https://", (string?)sources["xlsxUrl"]);
            Assert.False(string.IsNullOrWhiteSpace((string?)sources["retrievedUtc"]));
            Assert.Contains("--verify", (string?)sources["reverify"]);
            var versions = root["versions"]!.AsObject();
            Assert.Equal(new[] { "2008", "2008R2", "2012", "2014", "2016", "2017", "2019", "2022", "2025" },
                versions.Select(v => v.Key).OrderBy(k => k, StringComparer.Ordinal));
            foreach (var (name, v) in versions)
            {
                Assert.False(string.IsNullOrWhiteSpace((string?)v!["mainstreamSupportEnds"]), name + " mainstream date");
                Assert.False(string.IsNullOrWhiteSpace((string?)v["extendedSupportEnds"]), name + " extended date");
                Assert.False(string.IsNullOrWhiteSpace((string?)v["sheet"]), name + " sheet");
                Assert.StartsWith("https://", (string?)v["lifecycleUrl"]);
                Assert.False(string.IsNullOrWhiteSpace((string?)v["lifecycleRetrievedUtc"]), name + " lifecycle retrieved");
                Assert.NotEmpty(v["builds"]!.AsArray());
            }
        }

        // The committed Config/sql-build-catalogue.json, anchored on the repo root. Absent is a FAILURE:
        // the two tests above used to return quietly (a pass over nothing) when a first-hit walk up from
        // the test binary found no copy. Guarded by ShippedConfigResolutionCensusTests.Every_ReadRepoFile_helper_anchors_on_the_repo_root.
        private static string LoadRealCatalogueJson()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "sql-build-catalogue.json");
            Assert.True(File.Exists(path), "Config/sql-build-catalogue.json is not at " + path
                + " (resolved from the repo root that holds SQLTriage.sln); these tests read the committed catalogue.");
            return File.ReadAllText(path);
        }

        private static string CatalogueWithLastUpdated(string lastUpdated) => $$"""
        {
          "lastUpdated": "{{lastUpdated}}",
          "versions": {}
        }
        """;
    }
}
