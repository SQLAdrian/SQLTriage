/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (lane alerts-blind-under-load, 2026-10-14): <b>an alert that cannot evaluate because the server is
/// busy must never go silent and never read as a generic failure</b>, so every alert SQL execution in
/// <see cref="AlertEvaluationService"/> and <see cref="AlertBaselineService"/> runs through ONE shared policy,
/// <see cref="AlertQueryBudget.ExecuteScalarAsync"/>. A command built anywhere else escapes the budget, the timeout
/// test, the one retry and the under-load wording at once.
///
/// <para><b>The instrument: the compiled IL (STRUCTURE, generation rule 2b), not source text.</b> In every type whose
/// OUTERMOST owner is the evaluator or the seeder (so their async state machines, lambdas and closures are included),
/// it decodes every method body with <see cref="I1ConfigStoreAnalyzer"/>'s decoder, resolves every call, callvirt and
/// newobj token, and refuses: <c>newobj SqlCommand::.ctor</c>; <c>CreateCommand</c> declared on
/// <see cref="SqlConnection"/>, <see cref="DbConnection"/> or <see cref="IDbConnection"/>; and <c>set_CommandTimeout</c>
/// declared on <see cref="SqlCommand"/>, <see cref="DbCommand"/> or <see cref="IDbCommand"/>.
/// <c>SqliteConnection.CreateCommand</c> is allowed: the seeder's local baseline store, not a monitored server.</para>
///
/// <para><b>Its limits, named.</b> It sees only DIRECT calls in those types' own bodies: a command built by a helper in
/// ANOTHER type that the evaluator calls, or through reflection or a delegate created elsewhere, is invisible to it
/// (SessionSafetyCensusTests' taint walk covers the helper case from the connection's side: the evaluator and the
/// seeder must report zero command sites there). It reads the configuration it was built in, and it asserts presences
/// and absences only, never a total, so it pins no number ([PinsNoProductNumber], read by ProductCountGuardCensusTests).</para>
///
/// <para>The second half is the DEFINITIONS census: every alert in the shipped <c>Config/alert-definitions.json</c>
/// maps to a declared <see cref="AlertQuerySite"/> through <see cref="AlertQueryBudget.SiteForQueryMode"/>, so no
/// alert falls through to an undeclared budget, and an unknown queryMode fails.</para>
/// </summary>
// Lane alerts-blind-under-load (2026-10-14): an IL read of the evaluator's and the seeder's calls, presences and
// absences only.
[PinsNoProductNumber("pins no number: asserts that no type owned by AlertEvaluationService or AlertBaselineService creates a SqlCommand, "
    + "calls a banned CreateCommand or sets a CommandTimeout (offender list empty), that both call "
    + "AlertQueryBudget.ExecuteScalarAsync and the seeder's SqliteConnection.CreateCommand is seen (presences), that the "
    + "policy's own command and timeout are seen (a positive control) and that every shipped definition maps to a "
    + "budget site (a set). Nothing counted, nothing frozen, nothing to invalidate.")]
public sealed class AlertQueryBudgetCensusTests
{
    private readonly ITestOutputHelper _out;
    public AlertQueryBudgetCensusTests(ITestOutputHelper output) => _out = output;

    private static Assembly Product => typeof(AlertEvaluationService).Assembly;

    private static readonly string[] Callers =
    {
        "SQLTriage.Data.Services.AlertEvaluationService",
        "SQLTriage.Data.Services.AlertBaselineService",
    };

    private static readonly HashSet<short> CallOps = new()
    {
        OpCodes.Call.Value, OpCodes.Callvirt.Value, OpCodes.Newobj.Value,
    };

    private static Type Root(Type t)
    {
        var cur = t;
        while (cur.DeclaringType != null) cur = cur.DeclaringType;
        return cur;
    }

    internal sealed record CallSite(string Owner, string Method, int Offset, MethodBase Callee)
    {
        public override string ToString() =>
            $"{Owner}.{Method} +0x{Offset:X4} -> {Callee.DeclaringType?.FullName}.{Callee.Name}";
    }

    /// <summary>Every resolved call/callvirt/newobj in every method of every type whose outermost owner is one of
    /// <paramref name="roots"/>.</summary>
    internal static List<CallSite> CallsIn(params string[] roots)
    {
        var list = new List<CallSite>();
        foreach (var t in I1ConfigStoreAnalyzer.TypesOf(Product))
        {
            var root = Root(t);
            if (!roots.Contains(root.FullName)) continue;
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il == null || il.Length == 0) continue;
                foreach (var ins in I1ConfigStoreAnalyzer.Decode(il))
                {
                    if (ins.Op.OperandType != OperandType.InlineMethod || !CallOps.Contains(ins.Op.Value)) continue;
                    var callee = I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m);
                    Assert.True(callee != null, $"HARNESS: unresolved method token in {t.FullName}.{m.Name} at +0x{ins.Offset:X4}");
                    list.Add(new CallSite(t.FullName ?? t.Name, m.Name, ins.Offset, callee!));
                }
            }
        }
        return list;
    }

    private static readonly Type[] ConnectionTypes = { typeof(SqlConnection), typeof(DbConnection), typeof(IDbConnection) };
    private static readonly Type[] CommandTypes = { typeof(SqlCommand), typeof(DbCommand), typeof(IDbCommand) };

    /// <summary>The ban list (brief acceptance 1). Null when the call is allowed.</summary>
    internal static string? Banned(MethodBase callee)
    {
        var owner = callee.DeclaringType;
        if (owner == null) return null;
        if (callee is ConstructorInfo && owner == typeof(SqlCommand)) return "new SqlCommand";
        if (callee.Name == "CreateCommand" && ConnectionTypes.Contains(owner)) return owner.Name + ".CreateCommand";
        if (callee.Name == "set_CommandTimeout" && CommandTypes.Contains(owner)) return owner.Name + ".CommandTimeout =";
        return null;
    }

    [Fact]
    public void The_evaluator_and_the_seeder_create_no_command_and_set_no_timeout()
    {
        var calls = CallsIn(Callers);

        // HAYSTACK before needle: an empty walk reports no offender, which is this census's PASS.
        foreach (var root in Callers)
            Assert.True(calls.Any(c => c.Owner == root || c.Owner.StartsWith(root + "+", StringComparison.Ordinal)),
                "HARNESS: the IL walk saw no call at all in " + root + ", so its silence below would mean nothing");

        // PRESENCES that prove the walk reaches the shapes it judges.
        Assert.True(calls.Any(c => c.Owner.StartsWith(Callers[0], StringComparison.Ordinal)
                                   && c.Callee.DeclaringType == typeof(AlertQueryBudget)
                                   && c.Callee.Name == nameof(AlertQueryBudget.ExecuteScalarAsync)),
            "the evaluator never calls AlertQueryBudget.ExecuteScalarAsync: its alert queries left the shared policy");
        Assert.True(calls.Any(c => c.Owner.StartsWith(Callers[1], StringComparison.Ordinal)
                                   && c.Callee.DeclaringType == typeof(AlertQueryBudget)
                                   && c.Callee.Name == nameof(AlertQueryBudget.ExecuteScalarAsync)),
            "the baseline seeder never calls AlertQueryBudget.ExecuteScalarAsync: its alert queries left the shared policy (brief R9)");
        Assert.True(calls.Any(c => c.Callee.Name == "CreateCommand"
                                   && c.Callee.DeclaringType?.FullName == "Microsoft.Data.Sqlite.SqliteConnection"),
            "HARNESS: the seeder's local-store SqliteConnection.CreateCommand calls were not seen, so the allow rule is untested");

        var offenders = calls.Select(c => (Call: c, Why: Banned(c.Callee))).Where(x => x.Why != null).ToList();
        foreach (var o in offenders) _out.WriteLine($"OFFENDER {o.Why}: {o.Call}");

        Assert.True(offenders.Count == 0,
            "An alert query in the evaluator or the baseline seeder builds its own command or sets its own timeout, so "
            + "it escapes AlertQueryBudget (the one budget, the timeout test, the one retry and the 'Cannot evaluate under "
            + "load' wording). Route it through AlertQueryBudget.ExecuteScalarAsync with an OPEN connection and BARE SQL:\n  "
            + string.Join("\n  ", offenders.Select(o => o.Why + ": " + o.Call)));
    }

    /// <summary>A CONTROL THAT CAN REPRODUCE: the same walk over the policy type itself MUST find the banned shapes,
    /// because that is where the one command and the one timeout live. If it finds neither, the ban list or the
    /// decoder is blind and the green above means nothing.</summary>
    [Fact]
    public void The_ban_list_sees_the_policys_own_command_and_timeout()
    {
        var policy = CallsIn(typeof(AlertQueryBudget).FullName!);
        var seen = policy.Select(c => Banned(c.Callee)).Where(w => w != null).Distinct().ToList();
        foreach (var s in seen) _out.WriteLine("policy: " + s);
        Assert.Contains("new SqlCommand", seen);
        // The C# compiler emits `{ CommandTimeout = n }` on a SqlCommand as a callvirt to DbCommand.set_CommandTimeout
        // (MEASURED 2026-10-14, lane-check lc-5: the policy's own walk saw "DbCommand.CommandTimeout =", and mutation m1's
        // RED named the same label), so that is the label the ban must see here.
        Assert.Contains("DbCommand.CommandTimeout =", seen);

        Assert.True(typeof(AlertQueryBudget).DeclaringType == null, "the policy must be a TOP-LEVEL type (brief R1)");
        Assert.True(!Callers.Contains(Root(typeof(AlertQueryBudget)).FullName),
            "the policy must not be nested in the evaluator or the seeder");
    }

    /// <summary>
    /// The helper-type half (rebase onto findings-name-the-object, 2026-10-14). The census above cannot see a command a
    /// HELPER type builds for the evaluator or the seeder. So: every product type those two call DIRECTLY (by
    /// outermost owner) whose own IL builds a command or sets a command timeout must be the policy itself or a NAMED
    /// exemption with its reason. A new helper that builds its own alert-path command turns this red until it routes
    /// through <see cref="AlertQueryBudget"/> or is added here with a reason a reviewer can judge.
    /// Its limit: one hop only (a helper's helper is not walked).
    /// </summary>
    [Fact]
    public void Every_helper_the_evaluator_calls_that_builds_a_command_is_the_policy_or_a_named_exemption()
    {
        var exempt = new Dictionary<string, string>
        {
            [typeof(AlertQueryBudget).FullName!] = "the policy itself: the one command and the one timeout",
            ["SQLTriage.Data.Services.AlertSubjectResolver"] =
                "findings-name-the-object's subject lookup: it reads ROWS (not a scalar), runs only AFTER an alert has "
                + "measured, and is fail-open under its own 3 s deadline, so a timeout there drops the subject sentence and "
                + "never makes an alert unmeasured or silent (AlertSubjectFailOpenTests)",
            // MEASURED 2026-10-14 (lane-check lc-7): the walk found two on its first run. The other,
            // SqlConnectionPoolService (its session-reset command, un-budgeted, gate G8), LEFT on 2026-10-26: lane
            // bundle-alert-round-trips member R deleted that reset (SqlClient's own pool resets the session at no extra
            // round trip), so the pool builds no command and needs no exemption. Putting a command back turns this red.
            ["SQLTriage.Data.Services.ConnectionHealthService"] =
                "the evaluator calls only IsAzureSql, a dictionary read with no SQL (ConnectionHealthService.cs:86); the "
                + "type's own probes run on its own schedule, not in an alert evaluation. A one-hop census judges the "
                + "whole type, so it is named here rather than missed",
        };

        var helpers = CallsIn(Callers)
            .Select(c => c.Callee.DeclaringType)
            .Where(t => t != null && t.Assembly == Product)
            .Select(t => Root(t!).FullName!)
            .Where(n => !Callers.Contains(n))
            .Distinct()
            .ToList();
        Assert.True(helpers.Contains(typeof(AlertQueryBudget).FullName!), "HARNESS: the walk did not see the evaluator call the policy");

        var builders = helpers
            .Where(h => CallsIn(h).Any(c => Banned(c.Callee) != null))
            .OrderBy(h => h, StringComparer.Ordinal)
            .ToList();
        foreach (var b in builders) _out.WriteLine("helper builds a command: " + b);

        var unexplained = builders.Where(b => !exempt.ContainsKey(b)).ToList();
        Assert.True(unexplained.Count == 0,
            "A type the evaluator or the seeder calls builds its own SQL command outside AlertQueryBudget: "
            + string.Join(", ", unexplained) + ". Route it through AlertQueryBudget.ExecuteScalarAsync, or add it to the "
            + "exemption list with the reason a timeout there cannot make an alert silent.");
    }

    // ── The definitions census (brief acceptance 2) ─────────────────────────────────────────────────

    private static List<AlertDefinition> ShippedDefinitions()
    {
        var json = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json"));
        var file = JsonSerializer.Deserialize<AlertDefinitionsFile>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(file);
        Assert.NotEmpty(file!.Alerts);
        return file.Alerts;
    }

    [Fact]
    public void Every_shipped_alert_maps_to_a_declared_budget_site()
    {
        var unmapped = new List<string>();
        foreach (var a in ShippedDefinitions())
        {
            var site = AlertQueryBudget.SiteForQueryMode(a.QueryMode);
            var routed = AlertEvaluationService.IsRoutedToBuiltInHandler(a);
            _out.WriteLine($"{a.Id}\t{a.QueryMode ?? "(standard)"}\t{site?.Name ?? "NONE"}\t{site?.BaseSeconds}\tenabled={a.Enabled}");
            if (site == null) { unmapped.Add($"{a.Id} (queryMode '{a.QueryMode}')"); continue; }
            // The evaluator's routing predicate and the budget agree on which path runs it.
            Assert.True(routed == !ReferenceEquals(site, AlertQuerySite.Standard),
                $"{a.Id}: the routing predicate says routed={routed} but the budget site is {site.Name}");
            Assert.Contains(site, AlertQuerySite.All);
        }
        Assert.True(unmapped.Count == 0,
            "these shipped alerts have a queryMode with no declared budget site, so they would fall through: "
            + string.Join(", ", unmapped));
    }

    [Theory]
    [InlineData("connectivity_check")]
    [InlineData("host_connectivity_check")]
    [InlineData("registry_check")]
    [InlineData("response_time_probe")]
    [InlineData("error_log_scan")]
    [InlineData("io_error_check")]
    [InlineData("deadlock_count")]
    [InlineData("standard")]
    [InlineData(null)]
    public void Every_mode_the_evaluator_handles_has_a_site(string? mode) =>
        Assert.NotNull(AlertQueryBudget.SiteForQueryMode(mode));

    [Fact]
    public void An_unknown_query_mode_has_no_site_and_so_fails_the_census() =>
        Assert.Null(AlertQueryBudget.SiteForQueryMode("no_such_mode"));

    /// <summary>The census table the gate records: alert id, site, base, extended (at the alert's EFFECTIVE frequency,
    /// as the evaluator computes it; the seeder never retries) and the source it reads.</summary>
    [Fact]
    public void Census_table_is_printed_for_the_gate()
    {
        _out.WriteLine("id\tsite\tbase_s\textended_s\tsource");
        foreach (var a in ShippedDefinitions().OrderBy(a => a.Id, StringComparer.Ordinal))
        {
            var site = AlertQueryBudget.SiteForQueryMode(a.QueryMode)!;
            var freq = AlertEvaluationService.EffectiveFrequencySeconds(a);
            var ext = AlertQueryBudget.ExtendedSeconds(site.BaseSeconds, freq);
            var source = a.QueryMode switch
            {
                "deadlock_count" => "perf counter Number of Deadlocks/sec _Total (5-min window)",
                "connectivity_check" or "host_connectivity_check" or "response_time_probe" => "SELECT 1",
                "error_log_scan" => "error log scan",
                "registry_check" => "xp_instance_regread",
                "io_error_check" => "msdb.dbo.suspect_pages",
                _ => "alert.Query"
            };
            _out.WriteLine($"{a.Id}\t{site.Name}\t{site.BaseSeconds}\t{(ext?.ToString() ?? "none")}\t{source}");
        }
    }
}
