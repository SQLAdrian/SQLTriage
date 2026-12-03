/* In the name of God, the Merciful, the Compassionate */

using System.Text.Json.Nodes;
using SQLTriage.Data;
using SQLTriage.Data.Models;

namespace SQLTriage.Tests;

/// <summary>
/// T9 (lane service-first-U3, INV-Q1). Parses the EMBEDDED catalogue (<see cref="AlertDefinitionMigrator.ReadShippedDefaults"/>,
/// the copy the runtime reads kinds from) as JSON, so STRUCTURE, not characters. Every alert carries a kind in
/// {symptom, cause}; a cause in an outage category (availability, backup, ha) must be on the reasoned exemption list.
/// Never pins a count.
/// </summary>
public sealed class SignalKindCatalogueCensusTests
{
    private static readonly string[] OutageCategories = { "availability", "backup", "ha" };

    private static readonly IReadOnlyDictionary<string, string> OutageCategoryCauses = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["agent_job_completion"] = "informational; agent_job_failure is the symptom",
        ["job_duration_unusual"] = "a relative duration; agent_job_long_running is the symptom",
        ["database_mail_not_configured"] = "configuration posture, no outage",
        ["orphaned_sql_agent_jobs"] = "configuration posture, no outage",
        ["sql_agent_jobs_without_notifications"] = "configuration posture, no outage",
    };

    private static JsonArray Alerts()
    {
        var text = AlertDefinitionMigrator.ReadShippedDefaults();
        Assert.False(string.IsNullOrEmpty(text), "The embedded catalogue could not be read, so this census has nothing to check.");
        var alerts = JsonNode.Parse(text!)!["alerts"]!.AsArray();
        Assert.NotEmpty(alerts);
        return alerts;
    }

    [Fact]
    public void EveryShippedAlertHasAKind_andEveryOutageCategoryCauseIsAReasonedExemption()
    {
        var problems = new List<string>();
        foreach (var node in Alerts())
        {
            var o = node!.AsObject();
            var id = o["id"]!.GetValue<string>();
            var kind = o["signalKind"]?.GetValue<string>();
            var category = o["category"]?.GetValue<string>() ?? "";
            if (kind != AlertDefinition.CauseKind && kind != AlertDefinition.SymptomKind)
                problems.Add($"{id}: signalKind is '{kind ?? "(absent)"}', not symptom or cause");
            else if (kind == AlertDefinition.CauseKind && OutageCategories.Contains(category) && !OutageCategoryCauses.ContainsKey(id))
                problems.Add($"{id}: a cause in the outage category '{category}'. An outage alert must notify: make it a symptom, or add it to the exemption list with its reason.");
        }
        foreach (var id in OutageCategoryCauses.Keys)
            if (!Alerts().Any(n => n!["id"]!.GetValue<string>() == id && n["signalKind"]?.GetValue<string>() == AlertDefinition.CauseKind))
                problems.Add($"{id}: on the exemption list but not a shipped cause; remove it.");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void TheRuntimeReadsTheSameKinds_asTheCatalogueStates()
    {
        foreach (var node in Alerts())
        {
            var id = node!["id"]!.GetValue<string>();
            var kind = node["signalKind"]!.GetValue<string>();
            Assert.Equal(kind == AlertDefinition.CauseKind, new AlertDefinition { Id = id }.IsCause);
        }
    }
}
