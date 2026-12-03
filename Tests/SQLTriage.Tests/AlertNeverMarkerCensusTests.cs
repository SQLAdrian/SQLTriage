/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Census and behaviour tests for <see cref="AlertEvaluationService.FixedNeverMarkers"/>,
    /// <see cref="AlertEvaluationService.IsFixedNeverMarker"/>, and
    /// <see cref="AlertEvaluationService.NoBackupOnRecordMessage"/> (lane alert-message-reads-sentinel-as-hours).
    ///
    /// <para><b>Tripwire note:</b> <see cref="Every_declared_marker_matches_its_shipped_alert_unit_and_query_text"/>
    /// and <see cref="Every_shipped_alert_with_an_isnull_datediff_query_is_in_FixedNeverMarkers"/> read the SQL TEXT
    /// of the shipped definitions in <c>Config/alert-definitions.json</c>, acting as a tripwire for the query side if
    /// an alert's marker literal changes or another <c>ISNULL(DATEDIFF(</c> alert is added.</para>
    /// </summary>
    public sealed class AlertNeverMarkerCensusTests : IDisposable
    {
        private readonly string _dir;

        public AlertNeverMarkerCensusTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "never-marker-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private AlertDefinitionService ShippedDefinitionsCopy()
        {
            var local = Path.Combine(_dir, Guid.NewGuid().ToString("N") + "-alert-definitions.json");
            File.Copy(ShippedConfig.Path("alert-definitions.json"), local);
            return new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, local);
        }

        [Fact]
        public void Every_declared_marker_matches_its_shipped_alert_unit_and_query_text()
        {
            var defs = ShippedDefinitionsCopy();
            Assert.NotEmpty(AlertEvaluationService.FixedNeverMarkers);

            foreach (var (id, (unit, marker)) in AlertEvaluationService.FixedNeverMarkers)
            {
                var alert = defs.GetAlert(id);
                Assert.NotNull(alert);
                Assert.Equal(unit, alert!.Unit);
                Assert.Contains($", {marker})", alert.Query, StringComparison.Ordinal);
            }
        }

        [Fact]
        public void Every_shipped_alert_with_an_isnull_datediff_query_is_in_FixedNeverMarkers()
        {
            var defs = ShippedDefinitionsCopy();
            var matchingIds = defs.GetAllAlerts()
                .Where(a => !string.IsNullOrEmpty(a.Query)
                         && a.Query.Contains("ISNULL(DATEDIFF(", StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Id)
                .ToList();

            Assert.NotEmpty(matchingIds);
            foreach (var id in matchingIds)
            {
                Assert.True(AlertEvaluationService.FixedNeverMarkers.ContainsKey(id),
                    $"Shipped alert '{id}' uses ISNULL(DATEDIFF( in its query and must be declared in FixedNeverMarkers.");
            }
        }

        [Fact]
        public void Each_declared_marker_renders_its_no_backup_on_record_sentence_and_never_the_N1_age_form()
        {
            var defs = ShippedDefinitionsCopy();
            var now = new DateTime(2026, 10, 21, 0, 0, 0, DateTimeKind.Utc);

            foreach (var (id, (_, marker)) in AlertEvaluationService.FixedNeverMarkers)
            {
                var alert = defs.GetAlert(id)!;
                var criticalThreshold = alert.Thresholds.Critical!.Value;
                var reason = AlertSubjectResolver.WorstDatabaseSpecs[id].NeverReason!;
                var head = char.ToUpperInvariant(reason[0]) + reason.Substring(1);

                var message = AlertEvaluationService.FormatMessage(
                    alert, "SRV1", marker, FiringBasis.Fixed(criticalThreshold), "Critical", now);

                Assert.StartsWith($"{head} (critical) for at least one database.", message);
                Assert.DoesNotContain($"{marker:N1}", message);
                Assert.Contains($"{marker:N0} {alert.Unit}", message);
            }
        }

        [Fact]
        public void A_reading_of_marker_plus_one_renders_todays_number_form()
        {
            var defs = ShippedDefinitionsCopy();
            var now = new DateTime(2026, 10, 21, 0, 0, 0, DateTimeKind.Utc);

            foreach (var (id, (_, marker)) in AlertEvaluationService.FixedNeverMarkers)
            {
                var alert = defs.GetAlert(id)!;
                var criticalThreshold = alert.Thresholds.Critical!.Value;
                var reading = marker + 1;

                Assert.False(AlertEvaluationService.IsFixedNeverMarker(alert, reading));
                var message = AlertEvaluationService.FormatMessage(
                    alert, "SRV1", reading, FiringBasis.Fixed(criticalThreshold), "Critical", now);

                Assert.StartsWith($"{reading:N1}", message);
            }
        }

        [Fact]
        public void The_new_message_follows_the_voice_guide()
        {
            var defs = ShippedDefinitionsCopy();
            foreach (var (id, (_, marker)) in AlertEvaluationService.FixedNeverMarkers)
            {
                var alert = defs.GetAlert(id)!;
                var message = AlertEvaluationService.NoBackupOnRecordMessage(alert, marker, "Critical");
                var sentences = message.Split(". ", StringSplitOptions.RemoveEmptyEntries).Length;
                Assert.True(sentences <= 3, $"three sentences at most: {message}");
                Assert.DoesNotContain('—', message);   // em-dash
                Assert.DoesNotContain('–', message);   // en-dash
                Assert.DoesNotContain('“', message);
                Assert.DoesNotContain('”', message);
                Assert.DoesNotContain('‘', message);
                Assert.DoesNotContain('’', message);
            }

            Assert.Equal(
                "No backup on record (critical) for at least one database. "
                + "The alert query marks that as 9,999 hours, so the reading is not an age. "
                + "Back up every database the alert lists.",
                AlertEvaluationService.NoBackupOnRecordMessage(defs.GetAlert("backup_full_overdue")!, 9999, "Critical"));

            Assert.Equal(
                "No log backup on record (critical) for at least one database. "
                + "The alert query marks that as 99,999 minutes, so the reading is not an age. "
                + "Back up every database the alert lists.",
                AlertEvaluationService.NoBackupOnRecordMessage(defs.GetAlert("backup_log_overdue")!, 99999, "Critical"));
        }
    }
}
