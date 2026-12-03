/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// Lane service-first-U3b (ALR-4: every notifying alert has a scenario and a stated no-data behaviour). Reads
/// STRUCTURE: the EMBEDDED catalogue (<see cref="AlertDefinitionMigrator.ReadShippedDefaults"/>) parsed as JSON, each
/// alert also deserialised to <see cref="AlertDefinition"/> for the engine's own routing predicate, and the scenario
/// file <c>Tests/SQLTriage.Tests/Scenarios/alert-scenarios.json</c> parsed as JSON. Never pins a count.
/// <list type="bullet">
/// <item>INV-S1 (declared): every shipped alert carries a <c>scenarioId</c> and a <c>noData</c> of <c>clears</c> or
/// <c>unknown</c>. Every shipped alert counts as notifying: a cause alert still notifies on a Critical breakthrough,
/// an escalation or an opt-in.</item>
/// <item>INV-S2 (resolvable): every <c>scenarioId</c> names exactly one scenario entry, that entry names the same alert
/// back, and no entry is orphaned.</item>
/// <item>INV-S3 (true): <c>noData</c> is what the engine does, decided by
/// <see cref="AlertEvaluationService.IsRoutedToBuiltInHandler"/> (called here, never re-implemented): not routed, a
/// completed query with no value changes nothing and the stale-state reaper clears a fired alert (<c>clears</c>);
/// routed, a handler with no measurement records an evaluation failure and the alert reads Unknown
/// (<c>unknown</c>).</item>
/// <item>INV-S5 (no runtime change): the two keys are declarations only. No <see cref="AlertDefinition"/> member
/// binds them, and neither is merged into installed files or hashed as a catalogue fact.</item>
/// </list>
/// The scenario file's top-level <c>guard</c> key names this class (checked below with <c>nameof</c>). The lab runner
/// that exercises the scenarios lives in the private dev tree (<c>tools/alert-scenarios/Run-AlertScenarios.ps1</c>);
/// its <c>-Generate</c> switch writes the scenario file from the catalogue.
/// </summary>
public sealed class AlertScenarioCatalogueCensusTests
{
    private static readonly string[] NoDataValues = { "clears", "unknown" };
    private static readonly string[] Methods = { "scheduled-value", "force-threshold", "provoke" };
    private static readonly string[] DeclarationKeys = { "scenarioId", "noData" };
    private const string ProvokeFolder = "tools/alert-scenarios/sql/";

    private static JsonArray Alerts()
    {
        var text = AlertDefinitionMigrator.ReadShippedDefaults();
        Assert.False(string.IsNullOrEmpty(text), "The embedded catalogue could not be read, so this census has nothing to check.");
        var alerts = JsonNode.Parse(text!)!["alerts"]!.AsArray();
        Assert.NotEmpty(alerts);
        return alerts;
    }

    private static string ScenarioPath() =>
        Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "Scenarios", "alert-scenarios.json");

    private static JsonObject ScenarioFile()
    {
        var path = ScenarioPath();
        Assert.True(File.Exists(path), $"The scenario file {path} is missing, so no alert's scenario can resolve.");
        return JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    }

    private static string? Str(JsonNode? node, string key) =>
        node?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string Id(JsonNode? alert) => Str(alert, "id") ?? "<alert with no id>";

    [Fact]
    public void EveryShippedAlertDeclaresAScenarioAndANoDataBehaviour()
    {
        var offenders = new List<string>();
        foreach (var alert in Alerts())
        {
            var scenarioId = Str(alert, "scenarioId");
            var noData = Str(alert, "noData");
            if (string.IsNullOrWhiteSpace(scenarioId))
                offenders.Add($"{Id(alert)}: no \"scenarioId\" string");
            if (noData is null || !NoDataValues.Contains(noData, StringComparer.Ordinal))
                offenders.Add($"{Id(alert)}: \"noData\" is {(noData is null ? "missing" : "'" + noData + "'")}, not one of {string.Join(", ", NoDataValues)}");
        }
        Assert.True(offenders.Count == 0,
            "Every shipped alert in Config/alert-definitions.json needs \"scenarioId\": \"scn.<id>\" and \"noData\" "
            + "(\"unknown\" when the alert has a queryMode other than standard, else \"clears\"), plus its entry in "
            + "Tests/SQLTriage.Tests/Scenarios/alert-scenarios.json:\n" + string.Join("\n", offenders));

        // INV-S5: nothing in the product binds the two keys. The reader is case-insensitive under a camelCase policy
        // (AlertDefinitionService.JsonOptions), so an unattributed property named NoData would bind "noData": match
        // the CLR name AND the JsonPropertyName, ignoring case.
        var binders = typeof(AlertDefinition).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => DeclarationKeys.Any(k =>
                string.Equals(p.Name, k, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name, k, StringComparison.OrdinalIgnoreCase)))
            .Select(p => p.Name)
            .ToList();
        Assert.True(binders.Count == 0,
            "scenarioId and noData are declarations the engine must never read, but AlertDefinition now binds them through "
            + string.Join(", ", binders) + ". Remove the member; the census reads the embedded catalogue, not the runtime type.");

        // INV-S5 by every binding route (U3b-GATE-2): a [JsonExtensionData] member binds both keys under no name of its
        // own, so the member check above cannot see it. Checked by attribute, then by a round trip of every shipped
        // alert through the product's own reader and writer (AlertDefinitionService.JsonOptions), which also covers a
        // converter or a non-public member. Red specimen: the U3b gate's mutation G17 (a public Extra dictionary with
        // [JsonExtensionData] on AlertDefinition), which the member check alone left green.
        var extensionData = typeof(AlertDefinition).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetCustomAttribute<JsonExtensionDataAttribute>() is not null)
            .Select(p => p.Name)
            .ToList();
        Assert.True(extensionData.Count == 0,
            "AlertDefinition has a [JsonExtensionData] member (" + string.Join(", ", extensionData) + "), which would bind "
            + "scenarioId and noData into the runtime model and write them into saved operator files. Remove it.");

        var carried = new List<string>();
        foreach (var alert in Alerts())
        {
            var written = JsonNode.Parse(JsonSerializer.Serialize(ToDefinition(alert), AlertDefinitionService.JsonOptions))!.AsObject();
            carried.AddRange(written.Select(kv => kv.Key)
                .Where(k => DeclarationKeys.Contains(k, StringComparer.OrdinalIgnoreCase))
                .Select(k => $"{Id(alert)}: {k}"));
        }
        Assert.True(carried.Count == 0,
            "Read with AlertDefinitionService.JsonOptions and written back, a shipped alert still carries a declaration key, "
            + "so something in AlertDefinition binds it and a saved operator file would keep it:\n" + string.Join("\n", carried));

        var merged = AlertDefinitionMigrator.MergeableProperties.Where(p => DeclarationKeys.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
        var facts = AlertDefinitionMigrator.CatalogueFactProperties.Where(p => DeclarationKeys.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
        Assert.True(merged.Count == 0 && facts.Count == 0,
            "scenarioId and noData must stay out of AlertDefinitionMigrator.MergeableProperties (they are never merged into "
            + "installed files) and out of CatalogueFactProperties (they are not catalogue facts, so they move no signature). Found: "
            + string.Join(", ", merged.Select(m => "MergeableProperties:" + m).Concat(facts.Select(f => "CatalogueFactProperties:" + f))));
    }

    [Fact]
    public void EveryScenarioIdResolvesToOneScenarioNamingTheSameAlert()
    {
        var file = ScenarioFile();
        Assert.True(Str(file, "guard") == nameof(AlertScenarioCatalogueCensusTests),
            $"alert-scenarios.json's \"guard\" must name the census that checks it, {nameof(AlertScenarioCatalogueCensusTests)}; it reads '{Str(file, "guard")}'.");

        var entries = file["scenarios"]?.AsArray() ?? new JsonArray();
        var alerts = Alerts();
        var offenders = new List<string>();
        var claimed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var alert in alerts)
        {
            var id = Id(alert);
            var scenarioId = Str(alert, "scenarioId");
            if (string.IsNullOrWhiteSpace(scenarioId)) { offenders.Add($"{id}: no scenarioId (see EveryShippedAlertDeclaresAScenarioAndANoDataBehaviour)"); continue; }
            claimed.Add(scenarioId);

            var matches = entries.Where(e => Str(e, "id") == scenarioId).ToList();
            if (matches.Count != 1) { offenders.Add($"{id}: scenarioId '{scenarioId}' matches {matches.Count} scenario entries, not exactly one"); continue; }
            var entry = matches[0];
            if (Str(entry, "alertId") != id)
                offenders.Add($"{id}: scenario '{scenarioId}' names alert '{Str(entry, "alertId")}', not '{id}'");

            var method = Str(entry, "method");
            if (method is null || !Methods.Contains(method, StringComparer.Ordinal)) { offenders.Add($"{id}: method '{method}' is not one of {string.Join(", ", Methods)}"); continue; }

            var routed = AlertEvaluationService.IsRoutedToBuiltInHandler(ToDefinition(alert));
            if (routed && method != "force-threshold")
                offenders.Add($"{id}: a built-in handler measures it, so no query can be scheduled; its method must be force-threshold, not {method}");
            if (!routed && method == "force-threshold")
                offenders.Add($"{id}: its query runs, so its method is scheduled-value (or provoke), not force-threshold");

            if (method == "provoke")
            {
                var provoke = Str(entry, "provoke");
                if (provoke is null || !provoke.StartsWith(ProvokeFolder, StringComparison.Ordinal) || !provoke.EndsWith(".provoke.sql", StringComparison.Ordinal))
                    offenders.Add($"{id}: a provoke entry needs \"provoke\": \"{ProvokeFolder}<name>.provoke.sql\", it has '{provoke}'");
                if (string.IsNullOrWhiteSpace(Str(entry, "why")))
                    offenders.Add($"{id}: a provoke entry needs a \"why\" (why a scheduled value alone does not prove it)");
            }
        }

        foreach (var entry in entries)
        {
            var sid = Str(entry, "id");
            if (sid is null || !claimed.Contains(sid))
                offenders.Add($"scenario entry '{sid}' (alertId '{Str(entry, "alertId")}') is named by no shipped alert: delete it or restore the alert");
        }

        Assert.True(offenders.Count == 0,
            "Every scenarioId in the embedded catalogue must resolve to exactly one entry of "
            + "Tests/SQLTriage.Tests/Scenarios/alert-scenarios.json that names the same alert back, with no orphan entries:\n"
            + string.Join("\n", offenders));
    }

    [Fact]
    public void EveryNoDataValueMatchesTheEngineRoute()
    {
        var offenders = new List<string>();
        foreach (var alert in Alerts())
        {
            var routed = AlertEvaluationService.IsRoutedToBuiltInHandler(ToDefinition(alert));
            var expected = routed ? "unknown" : "clears";
            var declared = Str(alert, "noData");
            if (declared != expected)
                offenders.Add($"{Id(alert)}: declares noData '{declared}', but the engine {(routed ? "routes it to a built-in handler (queryMode '" + Str(alert, "queryMode") + "'), so no measurement reads Unknown" : "runs its query, so no value changes nothing and the reaper clears")}: '{expected}'");
        }
        Assert.True(offenders.Count == 0,
            "An alert's declared noData must be what the engine does when the check returns nothing "
            + "(AlertEvaluationService.IsRoutedToBuiltInHandler decides). Fix the declaration, not the engine:\n"
            + string.Join("\n", offenders));
    }

    private static AlertDefinition ToDefinition(JsonNode? alert)
    {
        var definition = JsonSerializer.Deserialize<AlertDefinition>(alert!.ToJsonString(), AlertDefinitionService.JsonOptions);
        Assert.NotNull(definition);
        return definition!;
    }
}
