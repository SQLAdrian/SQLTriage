/* In the name of God, the Merciful, the Compassionate */

// ── IndexDdlExecuteLiveTests (lane index-ddl-guardrails, fix round 1, 2026-10-07) ─────────────
//
// INVARIANT (brief P9, I-6). The plan viewer's "Execute on server" reports "created" ONLY when the index
// was created. A statement the server refuses reports "failed: <message>" and creates nothing. Until this
// lane the plan viewer said "Index created" after every call that did not throw. The offline rigs
// (IndexDdlExecuteWiringTests, DdlJournalingTests) have no renderer and no connection, so they stop
// before the statement is sent; this class is the guard for the outcome of a statement that WAS sent
// (verifier VF-3, gate F4). Promoted from the gate's S8 drive (evidence gate/probe/IddlGateProbeTests.cs)
// and the verifier's execute drive (verify/probe-src/VerifierIddlProbeTests.Execute.cs).
//
// INVOCATION. Armed by IDDL_LIST_TARGET, the ONE instance seeded state may go on (the lane's existing
// convention, shared with IndexDdlListMembershipLiveTests):
//   IDDL_LIST_TARGET='lpc:MSI\AG2'
// Unarmed, LiveFactAttribute reports every test here as SKIPPED. On this box it runs only inside a
// slot-1 build-mutex window (the lane-check that arms it holds the slot).
//
// SEEDED STATE, TORN DOWN. Each test creates its OWN database (per-run nonce, a ']' in the name) and drops
// it in `finally`; teardown asserts DB_ID IS NULL. Nothing else on the instance is written.
//
// HOW. The REAL QueryPlanModal, built by reflection, its services injected, attached to a minimal
// renderer (so its InvokeAsync(StateHasChanged) runs), and a REAL ServerConnectionManager whose one
// connection points at the armed instance. ExecuteIndexFromOperator is called with a spec for a table the
// plan reads, and a FakeJsRuntime answers the confirm "yes". The truth is read back from sys.indexes.
// In community No-Pants is compiled off: every call is refused before the confirm, which is asserted.

#pragma warning disable BL0006 // Renderer: a minimal root renderer, so the component's InvokeAsync runs.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public class IndexDdlExecuteLiveTests : IDisposable
{
    private const string ArmingVariable = "IDDL_LIST_TARGET";
    private const string Schema = "s]x";
    private const string Table = "Miss we]ird";
    private readonly ITestOutputHelper _out;
    private readonly string _tempDir;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public IndexDdlExecuteLiveTests(ITestOutputHelper output)
    {
        _out = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "iddl-execute-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* test cleanup */ }
    }

    private static Type Modal => typeof(SQLTriage.Components.Shared.QueryPlanModal);

    private static string Server() => LiveFactAttribute.RequireArmed(ArmingVariable);

    private static string Cs(string server, string database) => new SqlConnectionStringBuilder
    {
        DataSource = server,
        InitialCatalog = database,
        IntegratedSecurity = true,
        TrustServerCertificate = true,
        Pooling = false,
        ConnectTimeout = 60,
        ApplicationName = "SQLTriage.Tests IndexDdlExecuteLiveTests",
    }.ConnectionString;

    private static async Task ExecAsync(SqlConnection conn, string sql)
    {
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Every index on every user table of the database, as schema|table|index.</summary>
    private static async Task<HashSet<string>> IndexSetAsync(SqlConnection master, string qdb)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        await using var cmd = new SqlCommand(
            $"SELECT s.name + N'|' + o.name + N'|' + ISNULL(i.name, N'(heap)') FROM {qdb}.sys.indexes i "
            + $"JOIN {qdb}.sys.objects o ON o.object_id = i.object_id JOIN {qdb}.sys.schemas s ON s.schema_id = o.schema_id "
            + "WHERE o.is_ms_shipped = 0 AND o.type = 'U';", master) { CommandTimeout = 120 };
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) set.Add(r.GetString(0));
        return set;
    }

    /// <summary>Creates the database and the awkward-name table, runs the body, and drops it whatever happens.</summary>
    private async Task WithSeededDatabaseAsync(Func<string, string, SqlConnection, Task> body)
    {
        var server = Server();
        var db = "iddl_ex_" + Guid.NewGuid().ToString("N").Substring(0, 8) + "]x";
        var qdb = IndexDdl.QuoteName(db);
        await using var master = new SqlConnection(Cs(server, "master"));
        await master.OpenAsync();
        try
        {
            await ExecAsync(master, $"CREATE DATABASE {qdb};");
            await using (var conn = new SqlConnection(Cs(server, db)))
            {
                await conn.OpenAsync();
                await ExecAsync(conn, $"CREATE SCHEMA {IndexDdl.QuoteName(Schema)};");
                await ExecAsync(conn,
                    $"CREATE TABLE {IndexDdl.QuoteName(Schema)}.{IndexDdl.QuoteName(Table)} "
                    + "(id INT NOT NULL PRIMARY KEY, [a]]b] INT NULL, [Ünï cødé] NVARCHAR(20) NULL, [R&D] INT NULL, [<x>] INT NULL);");
                // A same-named decoy in dbo: the statement must land on the intended schema only.
                await ExecAsync(conn,
                    $"CREATE TABLE dbo.{IndexDdl.QuoteName(Table)} (id INT NOT NULL PRIMARY KEY, [a]]b] INT NULL);");
            }
            _out.WriteLine($"seeded {db} on {server}");
            await body(server, db, master);
        }
        finally
        {
            var literal = "N'" + db.Replace("'", "''") + "'";
            await ExecAsync(master,
                $"IF DB_ID({literal}) IS NOT NULL BEGIN ALTER DATABASE {qdb} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {qdb}; END");
            await using var check = new SqlCommand("SELECT CASE WHEN DB_ID(@db) IS NULL THEN 1 ELSE 0 END;", master);
            check.Parameters.AddWithValue("@db", db);
            var gone = Convert.ToInt32(await check.ExecuteScalarAsync()) == 1;
            _out.WriteLine(gone ? $"TEARDOWN OK: {db} absent" : $"TEARDOWN FAILED: {db} still present");
            gone.Should().BeTrue($"teardown must remove {db}");
        }
    }

    // ── the rig ──────────────────────────────────────────────────────────────────────────────

    /// <summary>The smallest renderer that lets an attached component's InvokeAsync run. It writes no HTML.</summary>
    private sealed class RootRenderer : Renderer
    {
        public RootRenderer() : base(new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance) { }
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        public List<Exception> Errors { get; } = new();
        protected override void HandleException(Exception exception) => Errors.Add(exception);
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public int Attach(IComponent component) => AssignRootComponentId(component);
    }

    /// <summary>The console user on an unconfigured install: run_scripts via the bootstrap hatch.</summary>
    private async Task<AppUserState> AllowedCircuitAsync()
    {
        var configPath = Path.Combine(_tempDir, "rbac-config-" + Guid.NewGuid().ToString("N") + ".json");
        var usersPath = Path.Combine(_tempDir, "rbac-users-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(configPath, JsonSerializer.Serialize(new RbacConfig()));
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:127.0.0.1");
        var services = new ServiceCollection();
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = ctx });
        var state = new AppUserState(HostEnvironmentInfo.BrowserHosted,
            new RbacService(NullLogger<RbacService>.Instance, configPath, usersPath),
            services.BuildServiceProvider(), NullLogger<AppUserState>.Instance);
        await state.InitAsync();
        return state;
    }

    private static void Inject(object component, object service)
    {
        var matches = component.GetType()
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(p => p.GetCustomAttributes(typeof(InjectAttribute), inherit: true).Any())
            .Where(p => p.PropertyType.IsAssignableFrom(service.GetType()))
            .ToList();
        matches.Count.Should().Be(1, $"QueryPlanModal must have exactly one injected {service.GetType().Name}-compatible property");
        matches[0].SetValue(component, service);
    }

    private List<AuditLogEntry> ReadAudit()
    {
        var dir = Path.Combine(_tempDir, "audit");
        if (!Directory.Exists(dir)) return new List<AuditLogEntry>();
        return Directory.GetFiles(dir, "audit-*.jsonl")
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .SelectMany(File.ReadAllLines)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => JsonSerializer.Deserialize<AuditLogEntry>(l, Json)!)
            .ToList();
    }

    private sealed record Drive(string? Outcome, Exception? Thrown, int ConfirmCalls, int RenderErrors);

    /// <summary>Calls the REAL ExecuteIndexFromOperator once, No-Pants on, the confirm answered "yes".</summary>
    private async Task<Drive> ExecuteAsync(string server, string db, SuggestedIndexSpec spec)
    {
        using var audit = new AuditLogService(Path.Combine(_tempDir, "audit"), startFlushTimer: false);
        using var ledger = new ChangeItemService(NullLogger<ChangeItemService>.Instance, audit: null,
            dbPath: Path.Combine(_tempDir, "change-items-" + Guid.NewGuid().ToString("N") + ".db"));
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null,
            Path.Combine(_tempDir, "no-such-connections.json"));
        var sconn = new ServerConnection
        {
            Id = "iddl-live", ServerNames = server, UseWindowsAuthentication = true, TrustServerCertificate = true, IsEnabled = true,
        };
        sconn.GetServerList().Should().Equal(new[] { server }, "precondition: the connection names the armed instance only");
        typeof(ServerConnectionManager).GetField("_connections", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, new List<ServerConnection> { sconn });
        var state = await AllowedCircuitAsync();
        state.IsAuthorized("run_scripts").Should().BeTrue("precondition: the console user holds run_scripts");

        var component = Activator.CreateInstance(Modal, nonPublic: true)!;
        var settings = new UserSettingsService(Path.Combine(_tempDir, "us-" + Guid.NewGuid().ToString("N") + ".json"));
        settings.SetNoPantsMode(true);
        var js = new FakeJsRuntime();
        js.Answers["confirm"] = true;
        Inject(component, state);
        Inject(component, settings);
        Inject(component, new ToastService());
        Inject(component, new DdlJournal(audit, ledger));
        Inject(component, js);
        Inject(component, manager);
        // A plan that reads the seeded table: the spec's target must be an Object of the rendered plan.
        var plan = new XElement("ShowPlanXML", new XElement("RelOp", new XElement("IndexScan",
            new XElement("Object",
                new XAttribute("Database", IndexDdl.QuoteName(db)),
                new XAttribute("Schema", IndexDdl.QuoteName(Schema)),
                new XAttribute("Table", IndexDdl.QuoteName(Table))))));
        Modal.GetProperty("PlanXml")!.SetValue(component, plan.ToString());
        Modal.GetProperty("ConnectionId")!.SetValue(component, "iddl-live");
        Modal.GetProperty("ServerName")!.SetValue(component, server);
        Modal.GetProperty("DatabaseName")!.SetValue(component, "master");

        var renderer = new RootRenderer();
        await renderer.Dispatcher.InvokeAsync(() => { renderer.Attach((IComponent)component); });
        string? outcome = null;
        Exception? thrown = null;
        try
        {
            outcome = await (Task<string>)Modal.GetMethod("ExecuteIndexFromOperator")!.Invoke(component, new object?[] { spec })!;
        }
        catch (TargetInvocationException ex) { thrown = ex.InnerException ?? ex; }
        catch (Exception ex) { thrown = ex; }
        var confirms = js.Calls.Count(c => c.Identifier == "confirm");
        _out.WriteLine($"EXECUTE keys=[{string.Join(", ", spec.KeyColumns ?? new())}] outcome=({outcome}) thrown=({thrown?.Message}) confirmCalls={confirms} renderErrors={renderer.Errors.Count}");
        return new Drive(outcome, thrown, confirms, renderer.Errors.Count);
    }

    private static SuggestedIndexSpec Spec(string db, params string[] keys) => new()
    {
        Database = db, Schema = Schema, Table = Table, KeyColumns = keys.ToList(), IncludeColumns = new() { "<x>" },
    };

    // ── the facts ────────────────────────────────────────────────────────────────────────────

    [LiveFact(ArmingVariable)]
    public async Task A_valid_create_reports_created_only_when_sys_indexes_gains_it_and_a_repeat_reports_failed()
    {
        Server();
        await WithSeededDatabaseAsync(async (server, db, master) =>
        {
            var qdb = IndexDdl.QuoteName(db);
            var before = await IndexSetAsync(master, qdb);
            before.Should().Contain(x => x.StartsWith(Schema + "|" + Table + "|"), "haystack: the seeded table is visible");

            var first = await ExecuteAsync(server, db, Spec(db, "a]b", "Ünï cødé", "R&D"));
            first.Thrown.Should().BeNull();
            var afterFirst = await IndexSetAsync(master, qdb);
            var added = afterFirst.Except(before).ToList();
            _out.WriteLine("ADDED [" + string.Join(" ; ", added) + "]");

            if (BuildModules.Community)
            {
                first.Outcome.Should().StartWith("refused:", "No-Pants is compiled off in community");
                first.ConfirmCalls.Should().Be(0);
                added.Should().BeEmpty("a refusal creates nothing");
                return;
            }

            first.ConfirmCalls.Should().Be(1, "the statement ran behind the operator's yes");
            first.Outcome.Should().Be("created");
            added.Should().ContainSingle("'created' means sys.indexes gained exactly the one index")
                .Which.Should().StartWith(Schema + "|" + Table + "|IX_", "on the intended table, not the dbo decoy");
            before.Except(afterFirst).Should().BeEmpty();
            ReadAudit().Should().Contain(e => e.EventType == AuditEventType.DdlAttempted, "journaled before it was sent");

            // The same CREATE again: SQL Server refuses it (the index exists), and the outcome must say so.
            var repeat = await ExecuteAsync(server, db, Spec(db, "a]b", "Ünï cødé", "R&D"));
            repeat.Thrown.Should().BeNull();
            repeat.ConfirmCalls.Should().Be(1, "it was sent, so a 'failed' is a server answer, not an early refusal");
            repeat.Outcome.Should().StartWith("failed: ", "a statement the server refused is never reported as created");
            (await IndexSetAsync(master, qdb)).SetEquals(afterFirst).Should().BeTrue("a failed CREATE changes nothing");
        });
    }

    [LiveFact(ArmingVariable)]
    public async Task A_create_on_a_column_that_does_not_exist_reports_failed_and_creates_nothing()
    {
        Server();
        await WithSeededDatabaseAsync(async (server, db, master) =>
        {
            var qdb = IndexDdl.QuoteName(db);
            var before = await IndexSetAsync(master, qdb);

            var r = await ExecuteAsync(server, db, Spec(db, "no_such_col"));
            r.Thrown.Should().BeNull();
            (await IndexSetAsync(master, qdb)).SetEquals(before).Should().BeTrue("an invalid CREATE creates nothing");

            if (BuildModules.Community)
            {
                r.Outcome.Should().StartWith("refused:", "No-Pants is compiled off in community");
                r.ConfirmCalls.Should().Be(0);
                return;
            }

            r.ConfirmCalls.Should().Be(1, "it was sent, so a 'failed' is a server answer, not an early refusal");
            r.Outcome.Should().StartWith("failed: ").And.NotBe("created");
        });
    }
}
