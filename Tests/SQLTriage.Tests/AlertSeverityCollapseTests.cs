/* In the name of God, the Merciful, the Compassionate */

// (Info/Low/Medium/High/Critical) while AlertEvaluationService.RuntimeSeverity routes on TWO — an
// catalogue must say what it does, so the three advertised-but-dead levels were mapped to the two
// the engine honours: Critical stays Critical, High/Medium/Low/Info become Warning.
//
// The collapse must not change how a single existing alert is routed. These tests prove it two
// ways: (1) the SHIPPED catalogue now advertises only the two live levels; (2) for EVERY alert in
// the pre-collapse catalogue (the base-SHA image, Fixtures/prelane-alert-catalogue-8873806.json),
// the routed severity through the REAL RuntimeSeverity function is byte-for-byte identical before
// and after, at both criticalThresholdCrossed states. A mis-map — a Critical demoted to Warning,
// say — fails (2) with the offending alert id named.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    public class AlertSeverityCollapseTests
    {
        private static readonly string[] LiveLevels = { "Warning", "Critical" };
        private static readonly string[] DeadLevels = { "Info", "Low", "Medium", "High" };

        // One resolver for every test that reads a shipped config — see ShippedConfig's header. The
        // hand-rolled config\|Config\ probe that used to be here went blind at 3ba2a2b (2026-09-10),
        // when the operator-editable configs moved to config.default\.
        private static string ShippedCataloguePath() => ShippedConfig.Path("alert-definitions.json");

        private static string PreCollapseCataloguePath()
            => Path.Combine(AppContext.BaseDirectory, "Fixtures", "prelane-alert-catalogue-8873806.json");

        /// <summary>Alerts ADDED to the shipped catalogue after the collapse: they have no before-image, so both comparisons
        /// with the fixture leave them out, and Every_alert_added_after_the_collapse_ships_as_warning holds the collapse rule
        /// for each instead. One line per id, naming the lane that added it.</summary>
        private static readonly string[] AddedAfterCollapse =
        {
            "agent_job_history_limiter_long",   // lane bundle-sp-triage-and-alerts, 2026-11-25
        };

        /// <summary>The shipped catalogue minus <see cref="AddedAfterCollapse"/>.</summary>
        private static Dictionary<string, string> ShippedExistingAtCollapse()
            => SeverityById(ShippedCataloguePath()).Where(kv => !AddedAfterCollapse.Contains(kv.Key, StringComparer.Ordinal))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        /// <summary>id -> declared severity, read straight from the catalogue bytes.</summary>
        private static Dictionary<string, string> SeverityById(string path)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var alert in doc.RootElement.GetProperty("alerts").EnumerateArray())
            {
                var id = alert.GetProperty("id").GetString()!;
                map[id] = alert.GetProperty("severity").GetString()!;
            }
            map.Should().NotBeEmpty("a catalogue with no alerts is a parse or path failure");
            return map;
        }

        /// <summary>
        /// The shipped catalogue advertises ONLY the two levels the engine routes on. This is red on
        /// the pre-collapse catalogue (which carries Info/Low/Medium/High) and green after the map.
        /// </summary>
        [Fact]
        public void The_catalogue_advertises_only_the_two_levels_the_engine_routes_on()
        {
            var offered = SeverityById(ShippedCataloguePath()).Values
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();

            offered.Should().OnlyContain(s => LiveLevels.Contains(s, StringComparer.Ordinal),
                "AlertEvaluationService.RuntimeSeverity honours exactly Warning and Critical; a "
                + "catalogue level outside that set implies a granularity the engine does not have. "
                + "Offered: " + string.Join(", ", offered));
        }

        /// <summary>
        /// The fixture is a genuine BEFORE image. If it no longer carries the five advertised levels
        /// it is not the base-SHA catalogue and the invariance proof below would be vacuous.
        /// </summary>
        [Fact]
        public void The_pre_collapse_baseline_really_carried_the_five_advertised_levels()
        {
            var present = SeverityById(PreCollapseCataloguePath()).Values.ToHashSet(StringComparer.Ordinal);
            foreach (var level in DeadLevels.Concat(new[] { "Critical" }))
                present.Should().Contain(level,
                    "the base-SHA fixture must still advertise all five levels or it is not a valid "
                    + "before-image for the routing-invariance test");
        }

        /// <summary>
        /// THE OUTCOME, PROVED FOR EVERY EXISTING ALERT. For each id in the pre-collapse catalogue,
        /// the routed severity through the real RuntimeSeverity function is identical before and
        /// after the collapse, at both criticalThresholdCrossed states. This is the "preserve each
        /// alert's effective behaviour" the ruling mandates — a currently-Critical alert stays
        /// Critical, a High/Medium/Low/Info one becomes Warning, and both route exactly as before.
        /// </summary>
        [Fact]
        public void Collapsing_severity_preserves_every_existing_alerts_routing_outcome()
        {
            var before = SeverityById(PreCollapseCataloguePath());
            var after = ShippedExistingAtCollapse();

            after.Keys.Should().BeEquivalentTo(before.Keys,
                "the collapse only rewrites the severity label; it must not add or drop an alert");

            foreach (var id in before.Keys)
            {
                foreach (var criticalCrossed in new[] { false, true })
                {
                    var routedBefore = AlertEvaluationService.RuntimeSeverity(
                        new AlertDefinition { Severity = before[id] }, criticalCrossed);
                    var routedAfter = AlertEvaluationService.RuntimeSeverity(
                        new AlertDefinition { Severity = after[id] }, criticalCrossed);

                    routedAfter.Should().Be(routedBefore,
                        $"alert '{id}' declared '{before[id]}' routed '{routedBefore}' before the "
                        + $"collapse and now declares '{after[id]}'; its routed severity must be "
                        + $"unchanged (criticalThresholdCrossed={criticalCrossed})");
                }
            }
        }

        /// <summary>
        /// The honest mapping, stated at the alert level: exactly the alerts that were Critical stay
        /// Critical, and every other declared level becomes Warning. Pins the direction of the map so
        /// a future edit that promotes a Warning to Critical (or the reverse) is caught here.
        /// </summary>
        [Fact]
        public void The_critical_set_is_preserved_and_everything_else_became_warning()
        {
            var before = SeverityById(PreCollapseCataloguePath());
            var after = ShippedExistingAtCollapse();

            var criticalBefore = before.Where(kv => kv.Value == "Critical").Select(kv => kv.Key).OrderBy(x => x);
            var criticalAfter = after.Where(kv => kv.Value == "Critical").Select(kv => kv.Key).OrderBy(x => x);
            criticalAfter.Should().BeEquivalentTo(criticalBefore,
                "a currently-Critical alert must stay Critical and no other alert may be promoted");

            foreach (var kv in after.Where(kv => kv.Value != "Critical"))
                kv.Value.Should().Be("Warning",
                    $"alert '{kv.Key}' was '{before[kv.Key]}' and every non-critical level collapses "
                    + "to Warning");
        }

        /// <summary>
        /// Each id on <see cref="AddedAfterCollapse"/> is a shipped alert the before-image does not hold (so the exclusion
        /// hides no existing alert), and it ships as Warning, so the collapse rule still holds for it.
        /// </summary>
        [Fact]
        public void Every_alert_added_after_the_collapse_ships_as_warning()
        {
            var before = SeverityById(PreCollapseCataloguePath());
            var shipped = SeverityById(ShippedCataloguePath());
            foreach (var id in AddedAfterCollapse)
            {
                before.Should().NotContainKey(id, "an alert the pre-collapse catalogue holds is compared, never excluded");
                shipped.Should().ContainKey(id, "an AddedAfterCollapse entry must name a shipped alert");
                shipped[id].Should().Be("Warning", $"alert '{id}' was added after the collapse and must ship as Warning");
            }
        }
    }
}
