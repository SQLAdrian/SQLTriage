/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.PlanProbe;
using Xunit;

namespace SQLTriage.Tests.PlanProbe;

/// <summary>
/// Invariant S1-I3 (lane plan-warnings-per-query, 2026-10-14): ONE plan-cache read per audit run per server, whatever the
/// number of plan-probe checks, under concurrency, in BOTH <c>ExecuteChecksAsync</c> overloads (the unfiltered one the CLI,
/// the API and the scheduler call; the filtered one the audit page and QuickCheckRunner call). The reader is a counting
/// fake that holds every caller for a while, so four checks at concurrency 4 really overlap. Also: an unknown key is a SKIP
/// naming the key and never reads; the result mapping follows the host-probe lane (FAIL with the offender count, PASS, SKIP).
/// No server is contacted: the connection names a port nothing listens on (the EngineEdition probe fails to 0).
/// </summary>
public sealed class PlanProbeSingleFlightTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "plan-probe-sf-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class CountingReader : IPlanCacheReader
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public PlanCacheSnapshot Snapshot { get; init; } = new();
        public async Task<PlanCacheSnapshot> ReadAsync(string connectionString, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            await Task.Delay(300, ct);   // hold the read open so every concurrent check arrives while it runs
            return Snapshot;
        }
    }

    private static SqlCheck PlanCheck(string id, string key) => new()
    {
        Id = id, Name = id, Category = "Performance", Severity = "Medium", Method = PlanProbeKeys.Method, ProbeKey = key,
        // The fallback older apps run. If this app ever ran it here, the offline server would turn it into an Error.
        SqlQuery = "SELECT 'FAIL' AS result, 'fallback ran' AS message, 1 AS count;",
    };

    private static readonly string[] FourKeys =
        { PlanProbeKeys.ImplicitConversion, PlanProbeKeys.Cursor, PlanProbeKeys.NonSargable, PlanProbeKeys.ScalarUdf };

    private (CheckExecutionService Exec, CountingReader Reader) NewExecutor(PlanCacheSnapshot snap, params SqlCheck[] checks) =>
        NewExecutor(snap, null, checks);

    private (CheckExecutionService Exec, CountingReader Reader) NewExecutor(PlanCacheSnapshot snap,
        SQLTriage.Data.Services.Editions.IContentEntitlements? entitlements, params SqlCheck[] checks)
    {
        Directory.CreateDirectory(_tempDir);
        var configuration = new ConfigurationBuilder().Build();
        var connMgr = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(_tempDir, Guid.NewGuid().ToString("N") + "-connections.json"));
        var repo = new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance, configuration);
        foreach (var c in checks) repo.AddCheck(c);
        var reader = new CountingReader { Snapshot = snap };
        var exec = new CheckExecutionService(NullLogger<CheckExecutionService>.Instance, repo, connMgr, configuration,
            planCacheReader: reader, entitlements: entitlements);
        return (exec, reader);
    }

    private static ServerConnection Offline() => new()
    {
        Id = Guid.NewGuid().ToString(), ServerNames = "tcp:localhost,56599", UseWindowsAuthentication = true,
        ConnectionTimeout = 2, IsEnabled = true,
    };

    private static PlanCacheSnapshot P02Snapshot() => new()
    {
        LeftOut = 7,
        Statements = new[]
        {
            new PlanStatement("sqlt_load_shop", null, "SELECT /*sqlt_load:P02*/ CustomerId, Name FROM dbo.Customers WHERE CustomerCode = @code",
                12, 5_000_000,
                new PlanFindings(new[] { new ImplicitConversionFinding("sqlt_load_shop.dbo.Customers.CustomerCode", "nvarchar(20)") },
                    Array.Empty<NonSargableFinding>(), Array.Empty<string>(), Array.Empty<string>()), null),
        },
        // One read plan with no cursor: an EMPTY set is a SKIP since gate finding 5, and this test is about the clean path.
        CursorPlans = new[] { new CursorPlanEntry("sqlt_load_shop", "dbo.usp_Clean", 1, Array.Empty<string>(), null) },
        FunctionStats = new Dictionary<string, FunctionCost>(),
    };

    [Fact]
    public async Task Unfiltered_overload_four_plan_probe_checks_at_concurrency_4_read_the_cache_once()
    {
        var (exec, reader) = NewExecutor(P02Snapshot(), FourKeys.Select((k, i) => PlanCheck($"PP-{i}", k)).ToArray());
        var summary = await exec.ExecuteChecksAsync(Offline(), "sf-unfiltered", CancellationToken.None, maxConcurrentPerInstance: 4);

        Assert.Equal(4, summary.TotalChecks);
        Assert.Equal(1, reader.Calls);
        AssertMapping(exec.GetLastRunResults("sf-unfiltered"));
    }

    [Fact]
    public async Task Filtered_overload_four_plan_probe_checks_at_concurrency_4_read_the_cache_once()
    {
        var (exec, reader) = NewExecutor(P02Snapshot(), FourKeys.Select((k, i) => PlanCheck($"PP-{i}", k)).ToArray());
        var summary = await exec.ExecuteChecksAsync(Offline(), "sf-filtered", _ => true, CancellationToken.None,
            maxConcurrentPerInstance: 4, persistRun: false);

        Assert.Equal(4, summary.TotalChecks);
        Assert.Equal(1, reader.Calls);
        AssertMapping(exec.GetLastRunResults("sf-filtered"));
    }

    [Fact]
    public async Task Each_run_reads_once_so_two_runs_read_twice()
    {
        var (exec, reader) = NewExecutor(P02Snapshot(), FourKeys.Select((k, i) => PlanCheck($"PP-{i}", k)).ToArray());
        await exec.ExecuteChecksAsync(Offline(), "sf-two", CancellationToken.None, 4);
        await exec.ExecuteChecksAsync(Offline(), "sf-two", _ => true, CancellationToken.None, 4, persistRun: false);
        Assert.Equal(2, reader.Calls);
    }

    private static void AssertMapping(IReadOnlyList<CheckResult> results)
    {
        var conv = results.Single(r => r.CheckId == "PP-0");
        Assert.False(conv.Passed);
        Assert.Equal(1, conv.ActualValue);
        Assert.Contains("sqlt_load_shop.dbo.Customers.CustomerCode", conv.Message);
        Assert.EndsWith("Left out 7 monitoring/system-catalogue statement(s).", conv.Message);
        foreach (var id in new[] { "PP-1", "PP-2", "PP-3" })
        {
            var r = results.Single(x => x.CheckId == id);
            Assert.True(r.Passed, $"{id}: {r.Message}");
            Assert.Equal(0, r.ActualValue);
            Assert.StartsWith("No ", r.Message);
            Assert.DoesNotContain("fallback ran", r.Message);
        }
    }

    [Fact]
    public async Task An_unknown_key_is_a_SKIP_naming_it_and_neither_reads_nor_runs_the_fallback()
    {
        var (exec, reader) = NewExecutor(P02Snapshot(), PlanCheck("PP-X", "plan.not-a-key"));
        await exec.ExecuteChecksAsync(Offline(), "sf-unknown", CancellationToken.None, 4);
        var r = Assert.Single(exec.GetLastRunResults("sf-unknown"));
        Assert.True(r.Passed);
        Assert.Equal(0, r.ActualValue);
        Assert.StartsWith("SKIP", r.Message);
        Assert.Contains("plan.not-a-key", r.Message);
        Assert.Null(r.ErrorMessage);
        Assert.Equal(0, reader.Calls);
    }

    /// <summary>
    /// Lane bundle-our-own-footprint-on-the-client-s-server (C2-03, shape rows T3-8, T3-15, T3-17): a plan.warnings FAIL
    /// carries the offenders rows its T-SQL fallback would have named (the plan handle as 0x hex, kind query-plan, the
    /// total), filled through FindingRows with no edition entitlement in play; the implicit-conversion check of the same run
    /// keeps no offenders rows, as before.
    /// </summary>
    [Fact]
    public async Task A_plan_warnings_FAIL_fills_the_offenders_rows_and_the_older_keys_fill_none()
    {
        var handle = new byte[64]; handle[0] = 0x05; handle[1] = 0x14;
        var snap = P02Snapshot();
        snap = new PlanCacheSnapshot
        {
            LeftOut = snap.LeftOut, CursorPlans = snap.CursorPlans, FunctionStats = snap.FunctionStats,
            Statements = snap.Statements.Append(new PlanStatement("sqlt_load_shop", null, "SELECT MAX(a.v + b.w) FROM dbo.A a, dbo.B b",
                2, 3_000_000, PlanFindings.None with { Warnings = new PlanWarningFindings(true, false, Array.Empty<string>()) }, null, handle, 0)).ToList(),
        };
        var (exec, _) = NewExecutor(snap, PlanCheck("PP-W", PlanProbeKeys.Warnings), PlanCheck("PP-I", PlanProbeKeys.ImplicitConversion));
        await exec.ExecuteChecksAsync(Offline(), "sf-warnings", CancellationToken.None, 4);
        var results = exec.GetLastRunResults("sf-warnings");

        var w = results.Single(r => r.CheckId == "PP-W");
        Assert.False(w.Passed);
        Assert.Equal(1, w.ActualValue);
        Assert.Equal(1, w.OffendersTotal);
        var row = Assert.Single(w.Offenders!);
        Assert.Equal("0x" + System.Convert.ToHexString(handle), row.Object);
        Assert.Equal("query-plan", row.Kind);
        Assert.Equal("3000", row.Measure);
        Assert.Null(w.OffendersUnreadable);
        Assert.DoesNotContain("fallback ran", w.Message);

        var i = results.Single(r => r.CheckId == "PP-I");
        Assert.False(i.Passed);
        Assert.Null(i.Offenders);
        Assert.Null(i.OffendersTotal);
    }

    /// <summary>
    /// Lane bundle-our-own-footprint-on-the-client-s-server, rest part 1b (C2-03, shape rows T3-8, T3-17): a plan.key-lookup
    /// and a plan.missing-index FAIL carry the offenders rows their T-SQL fallback would have named, filled through
    /// FindingRows in every edition; the missing-index suggestion becomes a per-object fix (CREATE INDEX) only when fix steps
    /// are entitled, and without the entitlement there is no fix while the offenders rows stay.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Key_lookup_and_missing_index_FAILs_fill_offenders_and_the_index_fix_only_when_entitled(bool entitled)
    {
        var hk = new byte[64]; hk[0] = 0x05; hk[1] = 0x21;
        var hm = new byte[64]; hm[0] = 0x05; hm[1] = 0x22;
        var group = new MissingIndexGroupFinding(74.0426m, "shop", "dbo", "M", new[]
        {
            new SQLTriage.Data.Services.FixText.MissingIndexColumn("a", SQLTriage.Data.Services.FixText.IndexColumnUsage.Equality),
            new SQLTriage.Data.Services.FixText.MissingIndexColumn("d", SQLTriage.Data.Services.FixText.IndexColumnUsage.Include),
        });
        var snap = new PlanCacheSnapshot
        {
            LeftOut = 1,
            Statements = P02Snapshot().Statements,
            CursorPlans = new[]
            {
                new CursorPlanEntry("shop", null, 2_000_000, Array.Empty<string>(), null, "SELECT SUM(l.v) FROM dbo.L l", hk,
                    PlanFindings.None with { StatementPlans = new[] { new StatementPlanFindings(0, "SELECT SUM(l.v) FROM dbo.L l",
                        new[] { new LookupFinding("Key Lookup", "shop", "dbo", "L") }, Array.Empty<MissingIndexGroupFinding>()) } }),
                new CursorPlanEntry("shop", null, 1_000_000, Array.Empty<string>(), null, "SELECT SUM(m.d) FROM dbo.M m WHERE m.a = 7", hm,
                    PlanFindings.None with { StatementPlans = new[] { new StatementPlanFindings(0, "SELECT SUM(m.d) FROM dbo.M m WHERE m.a = 7",
                        Array.Empty<LookupFinding>(), new[] { group }) } }),
            },
        };
        var (exec, _) = NewExecutor(snap, entitled ? SQLTriage.Tests.FixText.OffenderReaderTests.EntitledToFixSteps : null,
            PlanCheck("SQLT-PP-KL", PlanProbeKeys.KeyLookup), PlanCheck("SQLT-PP-MI", PlanProbeKeys.MissingIndex));
        await exec.ExecuteChecksAsync(Offline(), "sf-kl-mi-" + entitled, CancellationToken.None, 4);
        var results = exec.GetLastRunResults("sf-kl-mi-" + entitled);

        var k = results.Single(r => r.CheckId == "SQLT-PP-KL");
        Assert.False(k.Passed);
        Assert.Equal(1, k.ActualValue);
        Assert.Equal(1, k.OffendersTotal);
        var krow = Assert.Single(k.Offenders!);
        Assert.Equal(("0x" + System.Convert.ToHexString(hk), "query-plan", "1"), (krow.Object, krow.Kind, krow.Measure));
        Assert.Null(k.ObjectFixes);
        Assert.DoesNotContain("fallback ran", k.Message);

        var m = results.Single(r => r.CheckId == "SQLT-PP-MI");
        Assert.False(m.Passed);
        Assert.Equal(1, m.OffendersTotal);
        var mrow = Assert.Single(m.Offenders!);
        Assert.Equal(("0x" + System.Convert.ToHexString(hm), "query-plan", "1"), (mrow.Object, mrow.Kind, mrow.Measure));
        Assert.Null(m.OffendersUnreadable);
        if (entitled)
        {
            var fix = Assert.Single(m.ObjectFixes!);
            Assert.Contains("CREATE", fix.Statement, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[M]", fix.Statement, StringComparison.Ordinal);
        }
        else
            Assert.Null(m.ObjectFixes);
    }

    [Fact]
    public async Task A_reader_skip_maps_to_SKIP_with_the_reason_for_every_plan_probe_check()
    {
        var (exec, reader) = NewExecutor(PlanCacheSnapshot.Skip("VIEW SERVER STATE permission required to read the plan cache (SQL error 300)"),
            FourKeys.Select((k, i) => PlanCheck($"PP-{i}", k)).ToArray());
        await exec.ExecuteChecksAsync(Offline(), "sf-skip", CancellationToken.None, 4);
        Assert.Equal(1, reader.Calls);
        Assert.All(exec.GetLastRunResults("sf-skip"), r =>
        {
            Assert.True(r.Passed);
            Assert.Equal(0, r.ActualValue);
            Assert.StartsWith("SKIP — VIEW SERVER STATE", r.Message);
        });
    }
}
