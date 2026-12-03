/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE GROUP CENSUS (lane bundle-alert-round-trips, member B, brief B-1 and critic C1). <see cref="AlertBatchGroups"/>
/// declares, by alert id, which standard alerts share a DMV family and therefore run as one batched round trip when they
/// are due together. This reads the SHIPPED <c>Config/alert-definitions.json</c> as JSON STRUCTURE (System.Text.Json, the
/// <c>alerts</c> array, each object's own <c>id</c>, <c>queryMode</c>, <c>frequencySeconds</c> and <c>query</c>), and
/// refuses a mapped id that:
/// <list type="bullet">
/// <item>is missing from the shipped definitions, or mapped to two groups;</item>
/// <item>is not a standard alert (<c>queryMode</c> null, empty or <c>standard</c>: the batch is the standard path's);</item>
/// <item>has no other member of its group at its frequency (it would never meet a peer, so the map would be a lie);</item>
/// <item>has a query containing <c>WAITFOR</c> (critic C1: serially batched, three 5 s waits use the batch's whole 15 s
/// budget; the dm_io_virtual_file_stats group was PROVED to time out on both local instances and was dropped). The WAITFOR
/// test is a substring test over the query FIELD's text, so it is a tripwire on that text, not a parse of the SQL;</item>
/// <item>has a query containing the batch's marker column name (the reader would take the member's own row for a
/// marker).</item>
/// </list>
/// </summary>
public sealed class AlertBatchGroupsCensusTests
{
    private readonly ITestOutputHelper _out;
    public AlertBatchGroupsCensusTests(ITestOutputHelper output) => _out = output;

    private sealed record Def(string Id, string? QueryMode, int Frequency, string? Query, bool Enabled);

    private static Dictionary<string, Def> Shipped()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var map = new Dictionary<string, Def>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in doc.RootElement.GetProperty("alerts").EnumerateArray())
        {
            var id = a.GetProperty("id").GetString()!;
            string? mode = a.TryGetProperty("queryMode", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            var freq = a.TryGetProperty("frequencySeconds", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt32() : 0;
            string? query = a.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() : null;
            var enabled = a.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True;
            map[id] = new Def(id, mode, freq, query, enabled);
        }
        return map;
    }

    [Fact]
    public void Every_mapped_alert_is_a_shipped_standard_alert_with_a_peer_at_its_frequency_and_no_WAITFOR()
    {
        var shipped = Shipped();
        Assert.True(shipped.Count >= 50, "HARNESS: the shipped definitions parsed to " + shipped.Count + " alerts");
        Assert.True(AlertBatchGroups.Groups.Count > 0, "HARNESS: the group map is empty, so this census would prove nothing");

        var problems = new List<string>();
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (group, ids) in AlertBatchGroups.Groups)
        {
            if (ids.Count < 2) problems.Add($"{group}: a group needs at least two members, has {ids.Count}");
            foreach (var id in ids)
            {
                if (seen.TryGetValue(id, out var other)) problems.Add($"{id}: mapped to {other} and {group}");
                seen[id] = group;
                if (!shipped.TryGetValue(id, out var d)) { problems.Add($"{group}/{id}: not in the shipped definitions"); continue; }
                if (!(string.IsNullOrEmpty(d.QueryMode) || d.QueryMode == "standard"))
                    problems.Add($"{group}/{id}: queryMode '{d.QueryMode}' is not the standard path");
                if (string.IsNullOrWhiteSpace(d.Query)) problems.Add($"{group}/{id}: no query");
                else
                {
                    if (d.Query.Contains("WAITFOR", StringComparison.OrdinalIgnoreCase))
                        problems.Add($"{group}/{id}: its query contains WAITFOR (critic C1: it would spend the batch's whole budget)");
                    if (d.Query.Contains(AlertQueryBudget.BatchMarkerColumn, StringComparison.OrdinalIgnoreCase))
                        problems.Add($"{group}/{id}: its query contains the batch marker column name");
                }
                var peers = ids.Where(p => !string.Equals(p, id, StringComparison.OrdinalIgnoreCase)
                                           && shipped.TryGetValue(p, out var pd) && pd.Frequency == d.Frequency).ToList();
                if (peers.Count == 0) problems.Add($"{group}/{id}: no other member at its frequency ({d.Frequency} s), so it never batches");
                _out.WriteLine($"{group}/{id}: freq={d.Frequency} enabled={d.Enabled} peers={string.Join(",", peers)}");
            }
        }
        Assert.True(problems.Count == 0, "The batch group map disagrees with the shipped definitions:\n  " + string.Join("\n  ", problems));

        // The reverse direction, so the map and its index cannot drift.
        Assert.Equal(seen.Count, AlertBatchGroups.GroupOf.Count);
        foreach (var (id, group) in seen) Assert.Equal(group, AlertBatchGroups.GroupOf[id]);
    }

    /// <summary>A CONTROL THAT CAN REPRODUCE: the same rules over the shipped io alerts (critic C1's dropped group) must
    /// refuse them, or the WAITFOR rule is blind.</summary>
    [Fact]
    public void The_dropped_io_group_would_be_refused()
    {
        var shipped = Shipped();
        foreach (var id in new[] { "io_stall_time", "disk_latency_read", "disk_latency_write" })
        {
            Assert.True(shipped.TryGetValue(id, out var d), "HARNESS: " + id + " is no longer shipped; pick another WAITFOR control");
            Assert.Contains("WAITFOR", d!.Query!, StringComparison.OrdinalIgnoreCase);
            Assert.False(AlertBatchGroups.GroupOf.ContainsKey(id), id + " is batched although its query WAITs (critic C1)");
        }
    }
}
