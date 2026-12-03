/* In the name of God, the Merciful, the Compassionate */

// Lane report-bundles-preserve-measured-message-and-offenders (2026-10-23): FindingRowMapper (I-1, the one
// CheckResult -> FindingRow mapper) and OffenderLines (I-3, the one offender formatter). The census that every
// FindingRow is built by the mapper is DeliverableMapperCensusTests; the rendered bundles are
// ReportBundleMeasuredMessageTests.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Findings;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class FindingRowMapperTests
    {
        private sealed class Entitled : IContentEntitlements
        {
            public bool Has(ContentKind kind) => true;
            public FullTierState State => FullTierState.FreeTier;
            public event EventHandler? Changed { add { } remove { } }
        }

        internal static FindingObject Obj(string db, string reason = "auto-shrink is on", string measure = "1", string? unit = null) =>
            new(db, "", "", "database", measure, unit, reason);

        private static CheckResult Failing(string id = "SQLT-ZZ-MAP-1") => new()
        {
            CheckId = id, CheckName = "Auto shrink", Category = "Configuration", Severity = "High",
            InstanceName = "SRV-A", Passed = false,
            Message = "Measured: 2 databases have auto-shrink enabled.",
            Description = "Intent paragraph.",
            RecommendedAction = "ALTER DATABASE ... SET AUTO_SHRINK OFF",
            BusinessImpact = "Slower queries.",
            Offenders = new[] { Obj("SalesDb"), Obj("HrDb") },
            OffendersTotal = 7,
        };

        [Fact]
        public void From_carries_every_field_including_the_offenders()
        {
            var r = Failing();
            var row = FindingRowMapper.From(r, new Entitled());

            Assert.Equal(FindingState.Fail, row.State);
            Assert.Equal("Auto shrink", row.Name);
            Assert.Equal("Configuration", row.Category);
            Assert.Equal("High", row.Severity);
            Assert.Equal("SRV-A", row.Server);
            Assert.Equal(r.Message, row.Detail);
            Assert.Equal(r.RecommendedAction, row.Recommendation);
            Assert.Equal("Slower queries.", row.BusinessImpact);
            Assert.Same(r.Offenders, row.Offenders);
            Assert.Equal(7, row.OffendersTotal);
            Assert.Null(row.CannotSee);
        }

        [Fact]
        public void Withheld_fix_text_prints_the_notice_never_the_description()
        {
            var row = FindingRowMapper.From(Failing(), e: null);   // null entitlements = not entitled (fail-closed)

            Assert.Equal(EditionCopy.For(ContentKind.FixSteps), row.Recommendation);
            Assert.DoesNotContain("Intent paragraph", row.Recommendation);
            Assert.DoesNotContain("AUTO_SHRINK", row.Recommendation);
            // Offenders are NOT edition-gated (ruling R9): plain facts reach the row without entitlements.
            Assert.Equal(2, row.Offenders!.Count);
        }

        [Fact]
        public void Server_and_state_overrides_and_the_name_falls_back_to_the_id()
        {
            var r = Failing();
            r.CheckName = "";
            var row = FindingRowMapper.From(r, null, server: "SRV-B", state: FindingState.Warn);

            Assert.Equal("SQLT-ZZ-MAP-1", row.Name);
            Assert.Equal("SRV-B", row.Server);
            Assert.Equal(FindingState.Warn, row.State);
        }

        [Fact]
        public void Detail_is_the_one_ladder_error_before_message_description_when_blank()
        {
            var r = Failing();
            r.ErrorMessage = "Invalid object name 'x'.";
            Assert.Equal("Invalid object name 'x'.", FindingRowMapper.From(r, null).Detail);
            Assert.Equal(FindingState.Error, FindingRowMapper.From(r, null).State);

            var blank = Failing();
            blank.Message = "";
            Assert.Equal("Intent paragraph.", FindingRowMapper.From(blank, null).Detail);
        }

        /// <summary>C1: HaDrPostureReportService hard-coded State = Fail for its open findings (scorable and not passed).
        /// FindingStateOf agrees for every such result except a corrupted one, which is why that call keeps the override.</summary>
        [Fact]
        public void HaDr_open_findings_are_Fail_under_FindingStateOf_except_a_corrupted_result()
        {
            var plain = Failing();
            Assert.True(CheckClassification.IsScorable(plain) && !CheckClassification.CountsAsPass(plain));
            Assert.Equal(FindingState.Fail, CheckClassification.FindingStateOf(plain));

            var corrupted = Failing();
            corrupted.IsCorrupted = true;
            Assert.True(CheckClassification.IsScorable(corrupted) && !CheckClassification.CountsAsPass(corrupted));
            Assert.Equal(FindingState.Error, CheckClassification.FindingStateOf(corrupted));
            Assert.Equal(FindingState.Fail, FindingRowMapper.From(corrupted, null, state: FindingState.Fail).State);
        }

        [Fact]
        public void Offender_lines_are_FindingObject_ToString_at_most_five_then_and_N_more()
        {
            var objs = Enumerable.Range(1, 7).Select(i => Obj("Db" + i)).ToList();
            var block = OffenderLines.For(objs, total: 9);

            Assert.Equal(OffenderLines.MaxLines, block.Lines.Count);
            Assert.Equal(objs.Take(5).Select(o => o.ToString()), block.Lines);
            Assert.Equal(4, block.More);
            Assert.Equal("and 4 more", block.All().Last());

            // A total smaller than the list (or absent) never under-counts what the list holds.
            Assert.Equal(2, OffenderLines.For(objs, total: null).More);
            Assert.True(OffenderLines.For(null, 3).IsEmpty);
        }

        [Fact]
        public void Estate_lines_carry_the_server_prefix()
        {
            var objs = new List<ReportOffender> { new("SRV-A", Obj("SalesDb")), new("SRV-B", Obj("HrDb")) };
            var block = OffenderLines.For(objs, total: 2, prefixServer: true);

            Assert.Equal(new[] { "[SRV-A] " + Obj("SalesDb"), "[SRV-B] " + Obj("HrDb") }, block.All());
            Assert.Equal(new[] { Obj("SalesDb").ToString(), Obj("HrDb").ToString() },
                OffenderLines.For(objs, total: 2, prefixServer: false).All());
        }

        [Fact]
        public void Fit_clamps_each_line_and_keeps_the_count_true_inside_a_budget()
        {
            var objs = Enumerable.Range(1, 5).Select(i => Obj("Db" + i, reason: new string('r', 300))).ToList();
            var fitted = OffenderLines.For(objs, total: 5).Fit(lineMax: 160, charBudget: 250);

            Assert.All(fitted.Lines, l => Assert.True(l.Length <= 160));
            Assert.True(fitted.CharCount <= 250, $"block was {fitted.CharCount} characters");
            Assert.Equal(5, fitted.Lines.Count + fitted.More);
            Assert.Equal(1, fitted.Lines.Count);
        }
    }
}
