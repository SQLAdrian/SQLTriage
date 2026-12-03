/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Delivery for lane autogrow-alerts-never-fire (2026-10-15). INVARIANT: every existing install that still carries the
    /// 936aff23 body of data_file_autogrow, log_file_autogrow or tempdb_autogrow (which counted a system_health event that is
    /// never recorded, so it read 0 for ever) is re-based at startup onto the shipped default-trace body, keeping its operator
    /// settings, unless that alert's query, unit, operator or a threshold was edited.
    ///
    /// <para>The old bodies are written here verbatim from <c>git show 936aff23:Config/alert-definitions.json</c>, each on top
    /// of the SHIPPED alert (only the query changed in this lane), and each is checked against the signature the lane brief
    /// derived from that blob, by the REAL <see cref="AlertDefinitionMigrator.DefinitionSignature"/>, so a copy that drifted
    /// from git cannot pass. ShippedConfigBodyHistoryCensusTests checks the same registration from the generated history.</para>
    /// </summary>
    public sealed class AlertDefinitionMigratorDefaultTraceTests
    {
        private readonly ITestOutputHelper _out;
        public AlertDefinitionMigratorDefaultTraceTests(ITestOutputHelper output) => _out = output;

        /// <summary>(id, the 936aff23 query, its 936aff23 DefinitionSignature).</summary>
        internal static readonly (string Id, string Query, string Signature)[] OldBodies =
        {
            ("data_file_autogrow", AlertEventSourceRecordedCensusTests.SeedDataBody,
             "52f280c5d871a18c6aad3f3234b25044baa765318821e3cc7f104ebca784abec"),
            ("log_file_autogrow",
             "SELECT COUNT(*) AS value FROM sys.fn_xe_file_target_read_file('system_health*.xel', NULL, NULL, NULL) WHERE object_name = 'database_file_size_change' AND CONVERT(XML, event_data).value('(event/data[@name=\"file_type\"]/text)[1]','varchar(10)') = 'Log' AND CONVERT(XML, event_data).value('(event/@timestamp)[1]','datetime2') > DATEADD(MINUTE, -5, SYSUTCDATETIME())",
             "fae41c4428324941c8e28f4bc0e85b0ab9cc764412302e28d2ff794520f73865"),
            ("tempdb_autogrow",
             "SELECT COUNT(*) AS value FROM sys.fn_xe_file_target_read_file('system_health*.xel', NULL, NULL, NULL) WHERE object_name = 'database_file_size_change' AND CONVERT(XML, event_data).value('(event/data[@name=\"database_id\"]/value)[1]','int') = 2 AND CONVERT(XML, event_data).value('(event/@timestamp)[1]','datetime2') > DATEADD(MINUTE, -5, SYSUTCDATETIME())",
             "0f0d2a8adf20ea2ccf31c9a2908dad0ccfca8bff7e8f69e201a57491ac21a53d"),
        };

        public static IEnumerable<object[]> Ids() => OldBodies.Select(b => new object[] { b.Id });

        private const string Check =
            "CHECK: the body in Config/alert-definitions.json, git show 936aff23:Config/alert-definitions.json, and the id's entry in "
            + "AlertDefinitionMigrator.SupersededDefinitionSignatures.";

        private static string ShippedJson() => File.ReadAllText(AlertQueryCensusSource.ShippedPath());

        private static JsonObject AlertOf(string json, string id) =>
            JsonNode.Parse(json)!["alerts"]!.AsArray().Select(n => n!.AsObject())
                .Single(o => string.Equals(o["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase));

        private static JsonObject OldBody(string id)
        {
            var old = (JsonObject)AlertOf(ShippedJson(), id).DeepClone();
            old["query"] = OldBodies.Single(b => b.Id == id).Query;
            return old;
        }

        private static JsonNode InstallWith(JsonObject replacement)
        {
            var root = JsonNode.Parse(ShippedJson())!;
            var alerts = root["alerts"]!.AsArray();
            var id = replacement["id"]!.GetValue<string>();
            var index = alerts.Select((n, i) => (n, i)).Single(p => p.n!["id"]!.GetValue<string>() == id).i;
            alerts[index] = replacement;
            return root;
        }

        private static string? Token(JsonObject alert, string property) =>
            alert.TryGetPropertyValue(property, out var value) ? (value?.ToJsonString() ?? "null") : null;

        [Theory]
        [MemberData(nameof(Ids))]
        public void The_936aff23_body_signs_as_derived_and_is_registered_and_the_shipped_body_is_not(string id)
        {
            var signature = AlertDefinitionMigrator.DefinitionSignature(OldBody(id));
            var expected = OldBodies.Single(b => b.Id == id).Signature;
            var shipped = AlertDefinitionMigrator.DefinitionSignature(AlertOf(ShippedJson(), id));
            _out.WriteLine($"{id}: 936aff23 body signs {signature}; shipped body signs {shipped}");
            Assert.True(signature == expected, $"{id}: the 936aff23 body signs {signature}, not {expected}. " + Check);
            Assert.True(AlertDefinitionMigrator.SupersededDefinitionSignatures.TryGetValue(id, out var known) && known.Contains(signature),
                $"{id}: the 936aff23 signature is not registered, so an install carrying it keeps counting an unrecorded event. " + Check);
            Assert.False(known!.Contains(shipped), $"{id}: the SHIPPED signature {shipped} is registered, so every start would re-base it again. " + Check);
            Assert.Contains("fn_trace_gettable", AlertOf(ShippedJson(), id)["query"]!.GetValue<string>());
        }

        [Theory]
        [MemberData(nameof(Ids))]
        public void An_install_carrying_the_936aff23_body_is_rebased_onto_the_default_trace_body_and_keeps_its_settings(string id)
        {
            var old = OldBody(id);
            old["enabled"] = !(old["enabled"]?.GetValue<bool>() ?? true);   // an operator setting, flipped: it must survive
            old["sendEmail"] = "operator-kept";

            Assert.True(AlertDefinitionMigrator.TryRepairSupersededDefinitions(InstallWith(old).ToJsonString(), ShippedJson(), out var merged, out var repaired),
                $"{id}: an unedited install carrying the 936aff23 body was NOT re-based. " + Check);
            Assert.Equal(new[] { id }, repaired.ToArray());

            var after = AlertOf(merged!, id);
            var shipped = AlertOf(ShippedJson(), id);
            foreach (var property in AlertDefinitionMigrator.CatalogueFactProperties)
                Assert.True(Token(after, property) == Token(shipped, property),
                    $"{id}: {property} after the re-base is {Token(after, property) ?? "(absent)"}, shipped {Token(shipped, property) ?? "(absent)"}. " + Check);
            Assert.Contains("fn_trace_gettable", after["query"]!.GetValue<string>());
            Assert.Equal(Token(old, "enabled"), Token(after, "enabled"));
            Assert.Equal("\"operator-kept\"", Token(after, "sendEmail"));

            Assert.False(AlertDefinitionMigrator.TryRepairSupersededDefinitions(merged!, ShippedJson(), out var again, out _),
                $"{id}: the re-based install was re-based AGAIN on a second pass. " + Check);
            Assert.Null(again);
        }

        [Theory]
        [MemberData(nameof(Ids))]
        public void An_operator_edited_936aff23_body_is_left_alone(string id)
        {
            var edited = OldBody(id);
            edited["query"] = edited["query"]!.GetValue<string>() + " -- operator edit";
            Assert.False(AlertDefinitionMigrator.TryRepairSupersededDefinitions(InstallWith(edited).ToJsonString(), ShippedJson(), out var none, out _),
                $"{id} with an operator query edit was re-based over the operator's change. " + Check);
            Assert.Null(none);
        }
    }
}
