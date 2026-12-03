/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (lane findings-name-the-object, 2026-10-14): every alert that is about a specific database object or
/// session names it in its message, and says what to do. <see cref="AlertSubjectCatalogue"/> is the one place that
/// says, for every shipped alert, what it is about and which resolver names it.
///
/// <para><b>Structure, not characters.</b> The alert ids are read from the EMBEDDED catalogue
/// (<see cref="AlertDefinitionMigrator.ReadShippedDefaults"/>, the copy the runtime reads; the SignalKindCatalogueCensusTests
/// pattern) as a System.Text.Json tree, and the C# catalogue is read as the dictionary it is. Red when: a shipped id is
/// missing from the catalogue; a catalogue id is not shipped; a subject-bearing entry has neither a resolver nor a reason;
/// a resolver entry has no advice; a resolver key has no implementation; or the Unresolved set differs from
/// <see cref="PinnedUnresolved"/>. Never pins a count of shipped alerts.</para>
/// </summary>
public sealed class AlertSubjectCatalogueCensusTests
{
    private readonly ITestOutputHelper _out;
    public AlertSubjectCatalogueCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>
    /// The subject-bearing alerts with NO resolver yet, pinned so the list can only SHRINK: build a resolver, then DELETE
    /// its id here. Adding an id here is a reviewed decision, never a way to turn this red test green. The count of this
    /// list is the class-remainder queue item of lane findings-name-the-object.
    /// </summary>
    internal static readonly IReadOnlySet<string> PinnedUnresolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "long_running_query", "io_stall_time", "disk_space_low",
        "data_file_autogrow", "log_file_autogrow", "filegroup_space", "disk_latency_read", "disk_latency_write",
        "tempdb_contention", "tempdb_files_unequal", "database_unavailable", "agent_job_failure", "agent_job_long_running",
        "agent_job_completion", "integrity_check_overdue",
        "ag_failover", "ag_replica_unhealthy", "ag_sync_behind", "ag_estimated_data_loss", "ag_redo_queue",
        "ag_listener_offline", "cluster_failover", "mirror_status_change", "error_log_severity", "error_log_fatal",
        "logon_failure", "config_change", "io_error", "index_fragmentation", "job_duration_unusual",
        "page_verify_disabled", "ag_query_slowdown_primary", "ag_not_ready_automatic_failover", "unencrypted_tcp_connections",
        "high_risk_linked_servers", "public_role_dangerous_permissions", "orphaned_sql_agent_jobs",
        "low_compression_success_rates", "sql_agent_jobs_without_notifications", "auto_update_stats_async",
    };

    private static List<string> ShippedIds()
    {
        var text = AlertDefinitionMigrator.ReadShippedDefaults();
        Assert.False(string.IsNullOrEmpty(text), "HARNESS: the embedded alert catalogue could not be read, so this census has nothing to check.");
        var ids = JsonNode.Parse(text!)!["alerts"]!.AsArray().Select(n => n!["id"]!.GetValue<string>()).ToList();
        Assert.True(ids.Count > 0, "HARNESS: the embedded alert catalogue has no alerts.");
        return ids;
    }

    [Fact]
    public void EveryShippedAlertIsInTheCatalogue_andEveryCatalogueIdIsShipped()
    {
        var shipped = ShippedIds();
        var missing = shipped.Where(id => AlertSubjectCatalogue.EntryFor(id) == null).ToList();
        var stray = AlertSubjectCatalogue.Entries.Keys.Where(k => !shipped.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
        _out.WriteLine($"shipped {shipped.Count}, catalogue {AlertSubjectCatalogue.Entries.Count}");
        Assert.True(missing.Count == 0, "Shipped alerts with no AlertSubjectCatalogue entry (say what each is about, or None): "
            + string.Join(", ", missing));
        Assert.True(stray.Count == 0, "AlertSubjectCatalogue ids that no shipped alert has (remove them): " + string.Join(", ", stray));
    }

    [Fact]
    public void EverySubjectBearingEntryHasAResolverOrAReason_andEveryResolverIsImplemented()
    {
        var problems = new List<string>();
        foreach (var (id, e) in AlertSubjectCatalogue.Entries)
        {
            if (e.Kind == AlertSubjectKind.None)
            {
                if (e.Resolver != AlertSubjectResolverKey.None || e.UnresolvedReason != null || e.Advice != null)
                    problems.Add($"{id}: kind None carries a resolver, advice or reason");
                continue;
            }
            if (e.Resolver == AlertSubjectResolverKey.None && string.IsNullOrWhiteSpace(e.UnresolvedReason))
                problems.Add($"{id}: about a {e.Kind} but has neither a resolver nor an Unresolved reason");
            if (e.Resolver != AlertSubjectResolverKey.None && e.UnresolvedReason != null)
                problems.Add($"{id}: has a resolver AND an Unresolved reason");
            // Lane sqltriage-fix-text-for-named-objects: an entry that maps to a fix class takes its advice from the fix
            // composer's Summary at resolve time (FixTextInvariantCensusTests pins that it carries no constant).
            if (e.Resolver != AlertSubjectResolverKey.None && string.IsNullOrWhiteSpace(e.Advice) && e.Fix is null)
                problems.Add($"{id}: has a resolver but no advice (the message must say what to do)");
            if (e.Resolver != AlertSubjectResolverKey.None && !AlertSubjectResolver.Implements(e.Resolver))
                problems.Add($"{id}: resolver {e.Resolver} has no implementation in AlertSubjectResolver");
            if (e.Advice is { } a && (a.Contains('—') || a.Contains('“') || a.Contains('”') || !a.TrimEnd().EndsWith('.')))
                problems.Add($"{id}: advice breaks dev/VOICE_GUIDE.md punctuation (em dash, curly quote) or has no full stop");
        }
        foreach (var key in Enum.GetValues<AlertSubjectResolverKey>().Where(k => k != AlertSubjectResolverKey.None))
            if (!AlertSubjectResolver.Implements(key))
                problems.Add($"resolver key {key} is declared but not implemented");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void TheUnresolvedSetIsPinned_soItCanOnlyShrink()
    {
        var now = AlertSubjectCatalogue.UnresolvedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _out.WriteLine($"Unresolved: {now.Count}");
        foreach (var id in now.OrderBy(x => x, StringComparer.Ordinal))
            _out.WriteLine($"  {id}: {AlertSubjectCatalogue.Entries[id].UnresolvedReason}");
        var added = now.Except(PinnedUnresolved, StringComparer.OrdinalIgnoreCase).ToList();
        var resolved = PinnedUnresolved.Except(now, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.True(added.Count == 0, "Alerts newly marked Unresolved (the list may only shrink; build the resolver): " + string.Join(", ", added));
        Assert.True(resolved.Count == 0, "Alerts no longer Unresolved: delete them from PinnedUnresolved so the pin keeps its meaning: "
            + string.Join(", ", resolved));
    }

    [Fact]
    public void TheRequiredResolversAreBuilt()
    {
        // Brief R4: the done-criteria resolvers. A later lane may add more; these four may never fall back to Unresolved.
        Assert.Equal(AlertSubjectResolverKey.Deadlock, AlertSubjectCatalogue.EntryFor("deadlock")!.Resolver);
        Assert.Equal(AlertSubjectResolverKey.Deadlock, AlertSubjectCatalogue.EntryFor("deadlock_rate")!.Resolver);
        Assert.Equal(AlertSubjectResolverKey.Blocking, AlertSubjectCatalogue.EntryFor("blocking_process")!.Resolver);
        Assert.Equal(AlertSubjectResolverKey.Blocking, AlertSubjectCatalogue.EntryFor("blocked_sessions_count")!.Resolver);
        Assert.Equal(AlertSubjectResolverKey.VlfCount, AlertSubjectCatalogue.EntryFor("vlf_count")!.Resolver);
    }
}
