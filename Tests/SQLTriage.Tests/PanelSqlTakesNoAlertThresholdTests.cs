/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// K15, W3-07, ruling W1R4 (lane antigravity-waves-1-7-land, A2 wave 1 tail): THE PROOF behind the latency census's
/// exemption of panel bp.io_stall ("panel thresholds are the panel's own legend").
///
/// <para>The disk latency alerts' thresholds are per-install values an operator edits (AlertDefinitionService). Panel
/// bp.io_stall judges in its own SQL (&gt;= 50 WARNING, &gt;= 20 CAUTION), and that SQL is a fixed shipped text. A value
/// can enter a panel's SQL only as a parameter, and the only parameters EVERY panel run binds are the five dashboard
/// filter parameters of <c>QueryExecutor.AddFilterParameters</c>; none is an alert threshold. The panel's SQL names no
/// parameter at all. So the alert's thresholds cannot reach this panel's SQL: its numbers are its own legend (and its
/// measure, an average since restart, is not the alerts' five-second window either).</para>
///
/// <para>TRIPWIRES, not guarantees: both tests scan CHARACTERS. They go red the day a sixth always-bound parameter
/// appears or the panel starts to take one, which is the day the exemption must be re-ruled. Green on the base
/// (7618e0b8): no behaviour changed.</para>
/// </summary>
public sealed class PanelSqlTakesNoAlertThresholdTests
{
    private static string RepoText(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RawPassedScan.RepoRoot().FullName }.Concat(parts).ToArray()));

    [Fact]
    public void Every_panel_run_binds_the_five_filter_parameters_and_no_alert_threshold_tripwire()
    {
        var text = RepoText("Data", "QueryExecutor.cs");
        var start = text.IndexOf("private void AddFilterParameters(", StringComparison.Ordinal);
        var end = start < 0 ? -1 : text.IndexOf("private static void AddParameter(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "QueryExecutor.AddFilterParameters was not found: re-point this tripwire.");

        var names = Regex.Matches(text[start..end], "AddParameter\\(cmd,\\s*\"(@\\w+)\"")
            .Select(m => m.Groups[1].Value)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(new[] { "@AggMin", "@SqlInstance", "@TimeFrom", "@TimeTo", "@TopRows" }, names);
    }

    private static string? PanelSql(JsonElement element, string panelId)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == panelId
                    && element.TryGetProperty("query", out var query) && query.ValueKind == JsonValueKind.Object
                    && query.TryGetProperty("sqlServer", out var sql) && sql.ValueKind == JsonValueKind.String)
                    return sql.GetString();
                foreach (var property in element.EnumerateObject())
                    if (PanelSql(property.Value, panelId) is { } found) return found;
                return null;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (PanelSql(item, panelId) is { } found) return found;
                return null;
            default:
                return null;
        }
    }

    [Fact]
    public void The_io_stall_panel_names_no_parameter_in_the_shipped_config_or_the_generator_tripwire()
    {
        using var doc = JsonDocument.Parse(RepoText("Config", "dashboard-config.json"),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var shipped = PanelSql(doc.RootElement, "bp.io_stall");
        Assert.False(string.IsNullOrWhiteSpace(shipped), "panel bp.io_stall was not found in Config/dashboard-config.json");
        Assert.DoesNotContain("@", shipped);

        var generator = RepoText("Data", "DefaultConfigGenerator.cs");
        var at = generator.IndexOf("\"bp.io_stall\"", StringComparison.Ordinal);
        Assert.True(at >= 0, "panel bp.io_stall was not found in Data/DefaultConfigGenerator.cs");
        var open = generator.IndexOf("@\"", at, StringComparison.Ordinal);
        var close = open < 0 ? -1 : generator.IndexOf('"', open + 2);
        Assert.True(open >= 0 && close > open, "the generator's bp.io_stall SQL literal was not found");
        var generated = generator[(open + 2)..close];
        Assert.Contains("dm_io_virtual_file_stats", generated);
        Assert.DoesNotContain("@", generated);
    }
}
