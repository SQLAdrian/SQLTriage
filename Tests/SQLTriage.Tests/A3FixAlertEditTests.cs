/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane antigravity-waves-1-7-land, stage A3 fix round A3-4, the continuation (brief row A3-4-R3): the ONE shared
/// thing in <see cref="AlertDefinitionService"/> that every one-field save of an alert or of the global settings
/// goes through, <c>UpdateAlertField(alertId, edit)</c> and <c>UpdateGlobalDefaultsField(edit)</c>.
///
/// <para><b>INVARIANT.</b> A save of one alert, or of the global settings, changes ONLY the field(s) its control
/// edits, applied to what the service holds NOW, under the service's lock. A save that did not land changes nothing
/// in the service. No caller changes an object the service holds: the service edits a COPY (through the JSON
/// contract), puts the copy in place and saves; on WriteFailed the previous object goes back; an alert id that is not
/// in the store answers NothingToWrite and nothing is changed.</para>
///
/// <para>The two methods do not exist at the round's base 4973c107, so they are reached by REFLECTION and this file
/// compiles there: each fact that calls one is RED at the base BY ASSERTION ("AlertDefinitionService has no ...").
/// The facts that the base passes say REGRESSION GUARD. The last fact reads the callers' TEXT: a TRIPWIRE, not a
/// guarantee. The pages' own facts (the /alerts rows, the Global Settings grid, the Full Edit form, the Check
/// Validator) are in <see cref="A3FixAlertsTests"/>. Not run by the builder (no dotnet): read, not run.</para>
/// </summary>
public sealed class A3FixAlertEditTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "a34-alert-edit-" + Guid.NewGuid().ToString("N"));

    public A3FixAlertEditTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* best effort: the temp folder is the test's own */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    // ── the store, over a copy of the shipped definitions under this test's own temp folder ────────────────────

    private AlertDefinitionService NewStore(out string path)
    {
        var runDir = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDir);
        path = Path.Combine(runDir, "alert-definitions.json");
        File.Copy(Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json"), path);
        var store = new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, path);
        Assert.False(store.IsStoreDamaged, "fixture: the shipped alert definitions did not load");
        Assert.True(store.GetAllAlerts().Count > 1, "fixture: the store holds fewer than two alerts");
        return store;
    }

    /// <summary>The next save fails the way ConfigStoreWriteGuardTests makes it fail: a folder where the save's temp
    /// file goes, which the store reports as WriteFailed.</summary>
    private static void MakeTheNextSaveFail(string path) => Directory.CreateDirectory(path + ".tmp");

    /// <summary>Every JSON-mapped value of an object, as the store saves it: two equal texts mean nothing changed.</summary>
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, AlertDefinitionService.JsonOptions);

    private static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(Json(value), AlertDefinitionService.JsonOptions)!;

    private static JsonElement FileRoot(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.Clone();
    }

    private static JsonElement FileAlert(string path, string alertId)
    {
        foreach (var alert in FileRoot(path).GetProperty("alerts").EnumerateArray())
            if (alert.GetProperty("id").GetString() == alertId) return alert;
        Assert.Fail($"fixture: the definitions file holds no alert {alertId}");
        return default;
    }

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static StoreWriteOutcome UpdateAlertField(AlertDefinitionService store, string alertId, Action<AlertDefinition> edit)
    {
        var method = typeof(AlertDefinitionService).GetMethod("UpdateAlertField", Any, null, new[] { typeof(string), typeof(Action<AlertDefinition>) }, null);
        Assert.True(method != null,
            "A3-4-R3: AlertDefinitionService has no UpdateAlertField(string, Action<AlertDefinition>). A save of ONE field of an alert has "
            + "no shared way to be applied to what the service holds now: a caller sends its whole object, and an old object "
            + "is written over a newer stored one (a lost update).");
        return (StoreWriteOutcome)method!.Invoke(store, new object[] { alertId, edit })!;
    }

    private static StoreWriteOutcome UpdateGlobalDefaultsField(AlertDefinitionService store, Action<AlertGlobalDefaults> edit)
    {
        var method = typeof(AlertDefinitionService).GetMethod("UpdateGlobalDefaultsField", Any, null, new[] { typeof(Action<AlertGlobalDefaults>) }, null);
        Assert.True(method != null,
            "A3-4-R3: AlertDefinitionService has no UpdateGlobalDefaultsField(Action<AlertGlobalDefaults>). A save of ONE global setting has "
            + "no shared way to be applied to what the service holds now: a caller sends its whole object, and an old object "
            + "is written over a newer stored one (a lost update).");
        return (StoreWriteOutcome)method!.Invoke(store, new object[] { edit })!;
    }

    // ── UpdateAlertField ─────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The landed row: only the edit changes, in the store and in the file, and the object a caller held before the
    /// save (the PREVIOUS stored object) is untouched. A second edit of another field is applied to what the service
    /// holds then, so both edits are there. RED at 4973c107 by assertion (the method is new).
    /// </summary>
    [Fact]
    public void A3_4_R3_UpdateAlertField_that_lands_changes_only_the_edit_and_never_the_object_a_caller_held()
    {
        var store = NewStore(out var path);
        var held = store.GetAllAlerts()[0];
        var before = Json(held);
        var othersBefore = Json(store.GetAllAlerts().Skip(1).ToList());
        var globalsBefore = Json(store.GetGlobalDefaults());
        const string edited = "edited by A3FixAlertEditTests";
        Assert.True(held.Description != edited, "fixture: the alert already carries the edit");

        var outcome = UpdateAlertField(store, held.Id, a => a.Description = edited);

        Assert.Equal(StoreWriteOutcome.Saved, outcome);
        var stored = store.GetAlert(held.Id);
        Assert.True(stored != null && stored.Description == edited, $"A3-4-R3: the edit is not in the store (description \"{stored?.Description}\")");
        Assert.False(ReferenceEquals(stored, held),
            "A3-4-R3: after UpdateAlertField the service still holds the object a caller held before it, so the edit was made in place");
        Assert.True(Json(held) == before,
            "A3-4-R3: UpdateAlertField changed the object a caller held before the save. The edit goes on a COPY of the stored definition.");

        var withoutTheEdit = Copy(stored!);
        withoutTheEdit.Description = held.Description;
        Assert.True(Json(withoutTheEdit) == before, "A3-4-R3: UpdateAlertField changed more of the alert than the edit it was handed");
        Assert.True(Json(store.GetAllAlerts().Skip(1).ToList()) == othersBefore, "A3-4-R3: UpdateAlertField changed another alert");
        Assert.True(Json(store.GetGlobalDefaults()) == globalsBefore, "A3-4-R3: UpdateAlertField changed the global settings");
        Assert.True(FileAlert(path, held.Id).GetProperty("description").GetString() == edited, "A3-4-R3: the edit is not in the file");

        // What the service holds NOW: a second edit, of another field, keeps the first.
        var severity = stored!.Severity == "Critical" ? "Warning" : "Critical";
        Assert.Equal(StoreWriteOutcome.Saved, UpdateAlertField(store, held.Id, a => a.Severity = severity));
        var second = store.GetAlert(held.Id)!;
        Assert.True(second.Description == edited && second.Severity == severity,
            $"A3-4-R3: a second UpdateAlertField was not applied to what the service held then: description \"{second.Description}\", severity {second.Severity}");
        Assert.True(Json(held) == before, "A3-4-R3: the second UpdateAlertField changed the object a caller held before the first");
    }

    /// <summary>
    /// The WriteFailed row: the service holds its PREVIOUS object again (the same object, unchanged), and the file is
    /// as it was. RED at 4973c107 by assertion (the method is new).
    /// </summary>
    [Fact]
    public void A3_4_R3_UpdateAlertField_that_does_not_land_puts_the_previous_object_back()
    {
        var store = NewStore(out var path);
        var held = store.GetAllAlerts()[0];
        var before = Json(held);
        var fileBefore = File.ReadAllText(path);

        MakeTheNextSaveFail(path);
        var outcome = UpdateAlertField(store, held.Id, a => a.Description = "an edit that must not stay");

        Assert.Equal(StoreWriteOutcome.WriteFailed, outcome);
        Assert.True(ReferenceEquals(store.GetAlert(held.Id), held),
            "A3-4-R3: after an UpdateAlertField that did not land the service does not hold its previous object: the unsaved edit stays in the running service");
        Assert.True(Json(held) == before, "A3-4-R3: an UpdateAlertField that did not land changed the object the service held before it");
        Assert.True(File.ReadAllText(path) == fileBefore, "A3-4-R3: an UpdateAlertField that did not land changed the file");
    }

    /// <summary>
    /// The absent-id row: NothingToWrite (the existing meaning: this alert id is not in the store), the edit is never
    /// run, and nothing is changed in the store or the file. RED at 4973c107 by assertion (the method is new).
    /// </summary>
    [Fact]
    public void A3_4_R3_UpdateAlertField_of_an_alert_that_is_not_in_the_store_answers_NothingToWrite_and_changes_nothing()
    {
        var store = NewStore(out var path);
        var alertsBefore = Json(store.GetAllAlerts());
        var fileBefore = File.ReadAllText(path);
        var ran = false;

        var outcome = UpdateAlertField(store, "a3-4-r3-no-such-alert", a => { ran = true; a.Description = "never"; });

        Assert.Equal(StoreWriteOutcome.NothingToWrite, outcome);
        Assert.False(ran, "A3-4-R3: UpdateAlertField ran the edit though the alert id is not in the store");
        Assert.True(Json(store.GetAllAlerts()) == alertsBefore, "A3-4-R3: UpdateAlertField of an absent alert changed the store");
        Assert.True(File.ReadAllText(path) == fileBefore, "A3-4-R3: UpdateAlertField of an absent alert changed the file");
    }

    /// <summary>
    /// SetAlertEnabled IS UpdateAlertField with the one field (row A3-4-R3, caller 2): the object a caller held before the
    /// switch is untouched, the switch is in the store and the file, and a switch that did not land puts the previous
    /// object back. RED at 4973c107 by assertion on the held object (read, not run by the builder): the base wrote the
    /// stored object in place.
    /// </summary>
    [Fact]
    public void A3_4_R3_SetAlertEnabled_never_changes_the_object_a_caller_held()
    {
        var store = NewStore(out var path);
        var held = store.GetAllAlerts()[0];
        var before = Json(held);
        var want = !held.Enabled;

        Assert.Equal(StoreWriteOutcome.Saved, store.SetAlertEnabled(held.Id, want));
        var stored = store.GetAlert(held.Id)!;
        Assert.True(stored.Enabled == want && FileAlert(path, held.Id).GetProperty("enabled").GetBoolean() == want,
            "fixture: the switch did not land in the store and the file");
        Assert.True(Json(held) == before,
            "A3-4-R3: SetAlertEnabled changed the object a caller held before the switch. It is UpdateAlertField with the one field: the edit goes on a copy.");

        MakeTheNextSaveFail(path);
        Assert.Equal(StoreWriteOutcome.WriteFailed, store.SetAlertEnabled(held.Id, !want));
        Assert.True(ReferenceEquals(store.GetAlert(held.Id), stored) && stored.Enabled == want,
            "A3-4-R3: a switch that did not land changed the running service");
    }

    // ── UpdateGlobalDefaultsField ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The landed row for the global settings: only the edit changes, in the service and in the file, and the object a
    /// caller held before the save is untouched. A second edit of another field keeps the first. RED at 4973c107 by
    /// assertion (the method is new).
    /// </summary>
    [Fact]
    public void A3_4_R3_UpdateGlobalDefaultsField_that_lands_changes_only_the_edit_and_never_the_object_a_caller_held()
    {
        var store = NewStore(out var path);
        var held = store.GetGlobalDefaults();
        var before = Json(held);
        var alertsBefore = Json(store.GetAllAlerts());
        var retention = held.RetentionDays + 412;

        var outcome = UpdateGlobalDefaultsField(store, d => d.RetentionDays = retention);

        Assert.Equal(StoreWriteOutcome.Saved, outcome);
        var now = store.GetGlobalDefaults();
        Assert.True(now.RetentionDays == retention, $"A3-4-R3: the edit is not in the service (retention {now.RetentionDays})");
        Assert.False(ReferenceEquals(now, held),
            "A3-4-R3: after UpdateGlobalDefaultsField the service still holds the object a caller held before it, so the edit was made in place");
        Assert.True(Json(held) == before,
            "A3-4-R3: UpdateGlobalDefaultsField changed the object a caller held before the save. The edit goes on a COPY of the stored settings.");

        var withoutTheEdit = Copy(now);
        withoutTheEdit.RetentionDays = held.RetentionDays;
        Assert.True(Json(withoutTheEdit) == before, "A3-4-R3: UpdateGlobalDefaultsField changed more of the settings than the edit it was handed");
        Assert.True(Json(store.GetAllAlerts()) == alertsBefore, "A3-4-R3: UpdateGlobalDefaultsField changed an alert");
        Assert.True(FileRoot(path).GetProperty("globalDefaults").GetProperty("retentionDays").GetInt32() == retention, "A3-4-R3: the edit is not in the file");

        var reminder = now.CooldownMinutes + 77;
        Assert.Equal(StoreWriteOutcome.Saved, UpdateGlobalDefaultsField(store, d => d.CooldownMinutes = reminder));
        var second = store.GetGlobalDefaults();
        Assert.True(second.RetentionDays == retention && second.CooldownMinutes == reminder,
            $"A3-4-R3: a second UpdateGlobalDefaultsField was not applied to what the service held then: retention {second.RetentionDays}, reminder {second.CooldownMinutes}");
    }

    /// <summary>
    /// The WriteFailed row for the global settings: the service holds its PREVIOUS object again, unchanged, and the
    /// file is as it was. RED at 4973c107 by assertion (the method is new).
    /// </summary>
    [Fact]
    public void A3_4_R3_UpdateGlobalDefaultsField_that_does_not_land_puts_the_previous_object_back()
    {
        var store = NewStore(out var path);
        var held = store.GetGlobalDefaults();
        var before = Json(held);
        var fileBefore = File.ReadAllText(path);

        MakeTheNextSaveFail(path);
        var outcome = UpdateGlobalDefaultsField(store, d => d.RetentionDays = held.RetentionDays + 412);

        Assert.Equal(StoreWriteOutcome.WriteFailed, outcome);
        Assert.True(ReferenceEquals(store.GetGlobalDefaults(), held),
            "A3-4-R3: after an UpdateGlobalDefaultsField that did not land the service does not hold its previous object: the unsaved edit stays in the running service");
        Assert.True(Json(held) == before, "A3-4-R3: an UpdateGlobalDefaultsField that did not land changed the object the service held before it");
        Assert.True(File.ReadAllText(path) == fileBefore, "A3-4-R3: an UpdateGlobalDefaultsField that did not land changed the file");
    }

    /// <summary>
    /// Row A3-4-R3, callers 4: AlertNotificationDefaults.Decide (the banner's Accept and Keep) and SetCommunityChecks
    /// (the community switch) save their own fields and never change the object the service held, landed or not; a
    /// save that did not land leaves the service holding its previous object. REGRESSION GUARD, not a red-first row:
    /// by reading, the base 4973c107 passes it (both made a copy, set their fields and sent the copy). From this
    /// round they hand the service their fields (UpdateGlobalDefaultsField), so the fields are set on what it holds NOW.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A3_4_R3_the_notification_default_helpers_never_change_the_object_the_service_held(bool bannerDecision)
    {
        var store = NewStore(out var path);
        // The fixture writes the live object directly: quiet cause alerts undecided, community checks undecided.
        store.GetGlobalDefaults().QuietCauseAlerts = null;
        store.GetGlobalDefaults().CommunityAlertChecks = null;
        var held = store.GetGlobalDefaults();
        var before = Json(held);
        var reminder = held.CooldownMinutes;

        var (outcome, refusal) = bannerDecision
            ? AlertNotificationDefaults.Decide(store, null, accept: true, changedBy: "A3FixAlertEditTests")
            : AlertNotificationDefaults.SetCommunityChecks(store, null, on: true, changedBy: "A3FixAlertEditTests");

        Assert.True(outcome == StoreWriteOutcome.Saved && refusal == null, $"fixture: the helper did not save ({outcome}, {refusal})");
        var now = store.GetGlobalDefaults();
        Assert.True(Json(held) == before, "A3-4-R3: the helper changed the object the service held before its save");
        Assert.True(now.QuietCauseAlerts == true && now.CooldownMinutes == reminder
                    && (bannerDecision ? now.EmailNotifyingAlerts == true : now.CommunityAlertChecks == true),
            $"the helper's own fields are not in the service: quiet {now.QuietCauseAlerts}, email {now.EmailNotifyingAlerts}, community {now.CommunityAlertChecks}");
        var file = FileRoot(path).GetProperty("globalDefaults");
        Assert.True(file.GetProperty("quietCauseAlerts").GetBoolean(), "the helper's quiet cause alerts are not in the file");

        MakeTheNextSaveFail(path);
        var afterLanded = Json(now);
        var failed = bannerDecision
            ? AlertNotificationDefaults.Decide(store, null, accept: false, changedBy: "A3FixAlertEditTests").Outcome
            : AlertNotificationDefaults.SetCommunityChecks(store, null, on: false, changedBy: "A3FixAlertEditTests").Outcome;
        Assert.Equal(StoreWriteOutcome.WriteFailed, failed);
        Assert.True(ReferenceEquals(store.GetGlobalDefaults(), now) && Json(now) == afterLanded,
            "A3-4-R3: a helper save that did not land changed the running service");
    }

    // ── the callers, read from their TEXT ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Row A3-4-R3, the callers. A TRIPWIRE, not a guarantee: it reads CHARACTERS (code lines of Data/, Pages/ and
    /// Components/, comment lines and trailing comments dropped), so a call spelled another way is not seen; the
    /// behaviour facts above and in A3FixAlertsTests are the guard. The whole-object writers have only their ruled
    /// callers: <c>UpdateAlert</c> is called once, by the Full Edit form (Pages/Alerts.razor SaveEdit);
    /// <c>UpdateGlobalDefaults</c> has no product caller; <c>SetAlertEnabled</c> is called once, by ToggleAlert. And
    /// the six row handlers of /alerts and the Check Validator reach <c>UpdateAlertField</c>. RED at 4973c107 by assertion:
    /// there the six row handlers and the Check Validator call UpdateAlert, and four callers call UpdateGlobalDefaults.
    /// </summary>
    [Fact]
    public void A3_4_R3_source_text_the_whole_object_writers_have_only_their_ruled_callers()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var calls = new List<string>();
        var edits = new List<string>();
        foreach (var folder in new[] { "Data", "Pages", "Components" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, folder), "*.*", SearchOption.AllDirectories)
                         .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)))
            {
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (rel == "Data/Services/AlertDefinitionService.cs") continue;   // the declarations, and SetAlertEnabled's own call of UpdateAlertField
                foreach (var line in File.ReadAllLines(file))
                {
                    var code = line.TrimStart();
                    if (code.StartsWith("//", StringComparison.Ordinal) || code.StartsWith("*", StringComparison.Ordinal)
                        || code.StartsWith("@*", StringComparison.Ordinal)) continue;
                    var comment = code.IndexOf(" //", StringComparison.Ordinal);
                    if (comment >= 0) code = code.Substring(0, comment);
                    foreach (var writer in new[] { ".UpdateAlert(", ".UpdateGlobalDefaults(", ".SetAlertEnabled(" })
                        if (code.Contains(writer, StringComparison.Ordinal)) calls.Add($"{rel}: {code.Trim()}");
                    if (code.Contains(".UpdateAlertField(", StringComparison.Ordinal)) edits.Add($"{rel}: {code.Trim()}");
                }
            }
        }

        var ruled = new[]
        {
            "Pages/Alerts.razor: var outcome = Definitions.UpdateAlert(_editingAlert);",
            "Pages/Alerts.razor: var outcome = Definitions.SetAlertEnabled(alert.Id, enabled);",
        };
        var unruled = calls.Where(c => !ruled.Contains(c)).ToList();
        Assert.True(unruled.Count == 0,
            "A3-4-R3: a caller sends a whole object, or switches an alert, outside the ruled sites. A save of ONE field goes through "
            + "AlertDefinitionService.UpdateAlertField or UpdateGlobalDefaultsField, so it is applied to what the service holds now:\n  "
            + string.Join("\n  ", unruled));
        foreach (var site in ruled)
            Assert.True(calls.Count(c => c == site) == 1, $"liveness: the ruled caller is not found exactly once; point this row at the save it makes: {site}");

        Assert.True(edits.Count(e => e.StartsWith("Pages/Alerts.razor: var outcome = Definitions.UpdateAlertField(alert.Id, a => a.", StringComparison.Ordinal)) == 6,
            "A3-4-R3: the six row handlers of Pages/Alerts.razor do not each hand the service ONE field by the alert's id. Found:\n  " + string.Join("\n  ", edits));
        Assert.True(edits.Count(e => e.StartsWith("Pages/CheckValidator.razor: var outcome = AlertDefs.UpdateAlertField(alertId, a => a.Query = ", StringComparison.Ordinal)) == 1,
            "A3-4-R3: Pages/CheckValidator.razor EditAlertRow does not hand the service the query by the alert's id. Found:\n  " + string.Join("\n  ", edits));
    }

    // ── the names, and the RBAC page net (ruling A3-4-R4) ────────────────────────────────────────────────────

    /// <summary>
    /// Ruling A3-4-R4. This guards that the RBAC page net keeps sight of the two field writers.
    /// <see cref="RbacPageGateCensusTests"/> finds a write by the VERB in the name of the method a page calls
    /// (<c>RbacPageGateCensusTests.ActingVerbs</c>). The list holds Update and Set and does not hold Edit, so the two
    /// writers, first named with the verb Edit, were invisible to it, and so was every row handler and
    /// Check Validator save that goes through them. The net is not widened: the writers carry a verb it already has.
    /// Required: some verb of the list is a prefix of each name, and <see cref="AlertDefinitionService"/> declares
    /// both methods by those names. RED at 4973c107 by assertion: the two methods are not declared there. No mutant:
    /// a rename of a declaration alone does not compile.
    /// </summary>
    [Fact]
    public void A3_4_R4_the_rbac_verb_net_sees_both_field_writers()
    {
        var verbs = RbacPageGateCensusTests.ActingVerbs;
        Assert.True(verbs.Length > 0, "liveness: RbacPageGateCensusTests.ActingVerbs is empty; the fact reads nothing");

        var writers = new (string Name, Type[] Parameters)[]
        {
            ("UpdateAlertField", new[] { typeof(string), typeof(Action<AlertDefinition>) }),
            ("UpdateGlobalDefaultsField", new[] { typeof(Action<AlertGlobalDefaults>) }),
        };
        foreach (var (name, parameters) in writers)
        {
            Assert.True(verbs.Any(v => name.StartsWith(v, StringComparison.Ordinal)),
                $"A3-4-R4: no verb of RbacPageGateCensusTests.ActingVerbs is a prefix of {name}, so the RBAC page net does not see a "
                + "call of it as a write. Give the writer a name that begins with a verb of that list; do not widen the list.");
            var method = typeof(AlertDefinitionService).GetMethod(name, Any | BindingFlags.DeclaredOnly, null, parameters, null);
            var signature = string.Join(", ", parameters.Select(p => p.Name));
            Assert.True(method != null,
                $"A3-4-R4: AlertDefinitionService declares no {name}({signature}). The one-field "
                + "writer has another name, and this fact no longer shows that the RBAC page net sees it: name the writer here, "
                + "with a verb of RbacPageGateCensusTests.ActingVerbs at the front.");
        }
    }
}
