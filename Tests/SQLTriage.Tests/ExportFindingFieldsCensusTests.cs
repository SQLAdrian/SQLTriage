/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Cli;
using SQLTriage.Data;
using SQLTriage.Data.Findings;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// I-E1 (lane bundle-export-deliverables, 2026-10-26). Two halves.
///
/// STRUCTURAL (IL over the built product assembly via ProductIl, both profiles). UNIVERSE: (a) every owning member
/// (lambdas, display classes and async state machines mapped back to their owner; Razor pages are their generated
/// classes) whose body calls a file-write callee (File.WriteAllText/Lines/Bytes and their Async forms,
/// File.AppendAllText(Async), File.Copy, a StreamWriter constructor) AND that REACHES, through calls inside the product
/// assembly (the transitive closure over ProductIl.AllCalls, owner to owner; fix round 1, G3), an owner that calls
/// CheckResult.get_Message; (b) every IExportDataset implementer whose IL (nested types included) calls any CheckResult
/// getter. RULE: an (a) owner reaches a governed projection (ExportFindingFields.For for a tabular export, I-E1; or a
/// deliverable mapper, FindingRowMapper.From / ReportBundleService.CorpusToAssessment, for a PDF or HTML deliverable,
/// I-1/I-3/I-4 and DeliverableMapperCensusTests); a (b) type calls ExportFindingFields.For; or it is on
/// <see cref="Exempt"/> with its reason. Plus the declared writers (<see cref="Writers"/>) each call For directly, and the
/// CLI host routes through them (<see cref="Routes"/>). The QuickCheck page's auto-export is enumerated by the closure
/// (The_page_writer_is_enumerated_structurally_through_the_call_graph), not declared. ⚠ Blind spots, recorded: a virtual
/// or interface call has no edge to its implementations (the closure under-approximates), and a tabular writer that
/// reaches a deliverable mapper passes the rule; the per-writer BEHAVIOUR tests below guard the four tabular writers.
/// ⚠ IL is configuration-specific: this pins ZERO offenders and liveness floors, never a count.
///
/// BEHAVIOUR: each export writer is RUN on one fixture result with every projection field set, and every property of
/// <see cref="ExportFindingFields"/> (enumerated by reflection, so a new field joins the census by being declared) must
/// appear under its own header or JSON key with the projection's value; Free shows the notice and never the fix text.
/// The portal pack's twin is Portal/CheckResultsExportFieldsTests (gated out of community with the Portal folder).
/// </summary>
public sealed class ExportFindingFieldsCensusTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir;

    public ExportFindingFieldsCensusTests(ITestOutputHelper output)
    {
        _out = output;
        _dir = Path.Combine(Path.GetTempPath(), "export-fields-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // ── the fixture: one result with every projection field set ────────────────────────────────────────────────────

    internal sealed class Full : IContentEntitlements
    {
        public bool Has(ContentKind kind) => true;
        public FullTierState State => FullTierState.FreeTier;
        public event EventHandler? Changed { add { } remove { } }
    }

    internal const string Id = "SQLT-ZZ-EXPORT-1";
    internal const string Fix = "ALTER DATABASE [AppDb] SET AUTO_SHRINK OFF;";
    internal const string Why = "Auto-shrink **fragments** indexes, so reads slow down.";
    internal const string Reason = "VIEW SERVER STATE was denied, so 3 of 9 databases were not read.";
    internal static readonly string[] Srcs = { "https://learn.microsoft.com/sql/auto-shrink", "sp_Blitz" };

    internal static SqlCheck Check() => new()
    {
        Id = Id, Name = "Auto shrink", Category = "Configuration", Severity = "High",
        Description = Why, RecommendedAction = Fix, Sources = Srcs.ToList(),
    };

    internal static ExportCheckLookup Lookup() => ExportCheckLookup.From(new[] { Check() });

    internal static CheckResult Result() => new()
    {
        CheckId = Id, CheckName = "Auto shrink", Category = "Configuration", Severity = "High",
        InstanceName = "SRV-A", Passed = false, Verdict = "WARN",
        Message = "Measured: 2 databases have auto-shrink enabled, 3 could not be read.",
        Description = Why, RecommendedAction = Fix,
        CannotSee = CannotSeeState.PartialCoverage, CannotSeeReason = Reason,
        Offenders = new[]
        {
            new FindingObject("AppDb", "", "", "database", "1", null, "auto-shrink is on"),
            new FindingObject("HrDb", "", "", "database", "1", null, "auto-shrink is on"),
        },
        OffendersTotal = 7,
        OffendersUnreadable = new[] { "Offender unreadable: x: conversion failed" },
        ExecutedAt = new DateTime(2026, 10, 26, 1, 2, 3, DateTimeKind.Utc),
    };

    /// <summary>Every export field, by reflection: the census grows when the record does.</summary>
    internal static IReadOnlyList<PropertyInfo> Fields()
    {
        var props = typeof(ExportFindingFields).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.Name != "EqualityContract").ToList();
        Assert.All(props, p => Assert.Equal(typeof(string), p.PropertyType));
        Assert.True(props.Count >= 8, "liveness: the projection lost fields");
        return props;
    }

    /// <summary>RFC 4180 reader (quoted commas, doubled quotes, quoted CR/LF).</summary>
    internal static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool q = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (q)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') q = false;
                else cell.Append(c);
            }
            else if (c == '"') q = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r') { }
            else if (c == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = new List<string>(); }
            else cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }

    internal static string Cell(List<List<string>> csv, int row, string column)
    {
        int idx = csv[0].IndexOf(column);
        Assert.True(idx >= 0, $"no column {column} in [{string.Join(",", csv[0])}]");
        return csv[row][idx];
    }

    /// <summary>The I-E1 assertion for a tabular writer: every field under its own name, equal to the projection.</summary>
    internal static void AssertCarriesEveryField(List<List<string>> csv, int row, ExportFindingFields expected,
        IReadOnlyDictionary<string, string>? alias = null)
    {
        foreach (var p in Fields())
        {
            var column = alias != null && alias.TryGetValue(p.Name, out var a) ? a : p.Name;
            var want = (string)p.GetValue(expected)!;
            Assert.False(string.IsNullOrEmpty(want), $"fixture defect: {p.Name} is empty, so the census proves nothing for it");
            Assert.Equal(want, Cell(csv, row, column));
        }
    }

    private static string Notice => EditionCopy.For(ContentKind.FixSteps);

    // ── STRUCTURAL ─────────────────────────────────────────────────────────────────────────────────────────────────

    private const string Cli = "SQLTriage.Cli.";

    /// <summary>Universe (a)/(b) owners that need not call the projection: (reason, compiled into this profile).</summary>
    internal static readonly IReadOnlyDictionary<string, (string Reason, bool Compiled)> Exempt =
        new Dictionary<string, (string, bool)>
        {
            ["SQLTriage.Data.AuditDiagnosticSink.Record"] =
                ("ON by default: the per-check diagnostics log the app writes under logs/ for whoever debugs a verdict; "
                 + "it is not a client export", true),
            // Found by the G3 call-graph universe (lc-3b, full profile). Both are profile-gated modules
            // (SQLT_NO_REPORT_CIO_EXEC, SQLTExcludeReportChangePlan in buildprofile.targets), absent from community, so
            // Compiled=false keeps the stale-exemption check from firing on the profile that does not build them.
            ["SQLTriage.Pages.CioDashboard.ExportPdf"] =
                ("the CIO Executive Report: an executive summary that lists the top findings by problem statement, "
                 + "severity, server and fix (fix through FixStepsPresenter) and nothing more, by design; per-finding "
                 + "detail (offenders, cannot-see, sources) is the DBA Handoff's and Risk Register's job, which this "
                 + "census governs through the deliverable mappers", false),
            ["SQLTriage.Data.Services.ChangePlan.ChangePlanService.GenerateAsync"] =
                ("the Change Plan: a change script and its PDF built by ChangePlanBuilder (entitlement-gated) from a "
                 + "run's results; it lists proposed changes, not a findings export", false),
            // R-C10: the HTTP API emits findings to a live response, not a client file, so it is outside universe (a);
            // named here so the next reader knows it was looked at (queue item filed by the orchestrator, reason a).
        };

    /// <summary>The declared export writers: each must call ExportFindingFields.For (owner key, compiled).</summary>
    internal static readonly IReadOnlyDictionary<string, bool> Writers = new Dictionary<string, bool>
    {
        [Cli + "CsvResultWriter.Write"] = true,
        [Cli + "CsvResultWriter.BuildQuickCheckPageCsv"] = true,
        [Cli + "CliJsonEnricher.Enrich"] = true,
        ["SQLTriage.Data.Services.Portal.Export.CheckResultsDataset.Project"] = BuildModules.Portal,
    };

    /// <summary>The file-writing hosts and the writer each must route through: (caller, callee type, callee).</summary>
    internal static readonly (string Caller, Type CalleeType, string Callee)[] Routes =
    {
        (Cli + "CliAuditHost.WriteOutputs", typeof(CsvResultWriter), nameof(CsvResultWriter.Write)),
        (Cli + "CliAuditHost.WriteOutputs", typeof(CliJsonEnricher), nameof(CliJsonEnricher.Enrich)),
    };

    private static readonly HashSet<string> FileWrites = new(StringComparer.Ordinal)
    {
        "WriteAllText", "WriteAllTextAsync", "WriteAllLines", "WriteAllLinesAsync", "WriteAllBytes",
        "WriteAllBytesAsync", "AppendAllText", "AppendAllTextAsync", "AppendAllLines", "AppendAllLinesAsync", "Copy",
    };

    private static bool IsFileWrite(MethodBase c) =>
        (c.DeclaringType == typeof(File) && FileWrites.Contains(c.Name))
        || (c is ConstructorInfo && c.DeclaringType == typeof(StreamWriter));

    private static bool IsProjection(MethodBase c) => ProductIl.Is(c, typeof(ExportFindingFields), nameof(ExportFindingFields.For));

    /// <summary>A governed projection: the tabular one (I-E1) or a deliverable mapper (DeliverableMapperCensusTests).</summary>
    private static bool IsGoverned(MethodBase c) =>
        IsProjection(c)
        || ProductIl.Is(c, typeof(FindingRowMapper), nameof(FindingRowMapper.From))
        || (c.DeclaringType == typeof(ReportBundleService) && c.Name == "CorpusToAssessment");

    /// <summary>The product call graph at owner level, with the owners that write a file, read CheckResult.Message, and
    /// call a governed projection directly.</summary>
    internal sealed record CallGraph(Dictionary<string, HashSet<string>> Edges, HashSet<string> Writes,
        HashSet<string> Reads, HashSet<string> Governed);

    private static CallGraph? _graph;

    internal static CallGraph Graph()
    {
        if (_graph is not null) return _graph;
        var edges = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        HashSet<string> writes = new(StringComparer.Ordinal), reads = new(StringComparer.Ordinal), gov = new(StringComparer.Ordinal);
        foreach (var (caller, callee) in ProductIl.AllCalls())
        {
            var o = ProductIl.OwnerOf(caller).Key;
            if (IsFileWrite(callee)) writes.Add(o);
            if (ProductIl.Is(callee, typeof(CheckResult), "get_" + nameof(CheckResult.Message))) reads.Add(o);
            if (IsGoverned(callee)) gov.Add(o);
            if (callee.DeclaringType is null || callee.Module.Assembly != ProductIl.Product) continue;
            string to;
            try { to = ProductIl.OwnerOf(callee).Key; } catch { continue; }
            if (to == o) continue;
            if (!edges.TryGetValue(o, out var set)) edges[o] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(to);
        }
        return _graph = new CallGraph(edges, writes, reads, gov);
    }

    /// <summary>Every owner from which one of <paramref name="targets"/> is reachable through product calls (targets
    /// included): a reverse breadth-first walk.</summary>
    internal static HashSet<string> Reaching(CallGraph g, IEnumerable<string> targets)
    {
        var rev = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (from, tos) in g.Edges)
            foreach (var to in tos)
            {
                if (!rev.TryGetValue(to, out var l)) rev[to] = l = new List<string>();
                l.Add(from);
            }
        var seen = new HashSet<string>(targets, StringComparer.Ordinal);
        var queue = new Queue<string>(seen);
        while (queue.Count > 0)
            if (rev.TryGetValue(queue.Dequeue(), out var ps))
                foreach (var p in ps)
                    if (seen.Add(p)) queue.Enqueue(p);
        return seen;
    }

    /// <summary>Universe (a): owner key -> whether it reaches a governed projection.</summary>
    internal static Dictionary<string, bool> UniverseA()
    {
        var g = Graph();
        var reads = Reaching(g, g.Reads);
        var governed = Reaching(g, g.Governed);
        return g.Writes.Where(reads.Contains).ToDictionary(o => o, governed.Contains, StringComparer.Ordinal);
    }

    private void Guard(string what) =>
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            ProductIl.Product, _out, what + " (bundle-export-deliverables 2026-10-26, Release)");

    /// <summary>Owner key -> (reads CheckResult.Message, writes a file, calls the projection).</summary>
    private static Dictionary<string, (bool Msg, bool Write, bool Proj)> Owners()
    {
        var d = new Dictionary<string, (bool, bool, bool)>(StringComparer.Ordinal);
        foreach (var (caller, callee) in ProductIl.AllCalls())
        {
            bool msg = ProductIl.Is(callee, typeof(CheckResult), "get_" + nameof(CheckResult.Message));
            bool write = IsFileWrite(callee);
            bool proj = IsProjection(callee);
            if (!msg && !write && !proj) continue;
            var key = ProductIl.OwnerOf(caller).Key;
            d.TryGetValue(key, out var v);
            d[key] = (v.Item1 || msg, v.Item2 || write, v.Item3 || proj);
        }
        return d;
    }

    /// <summary>Universe (b): IExportDataset implementers (by interface NAME: the type is gated out of community) whose IL
    /// reads a CheckResult getter, with whether any of their members calls the projection.</summary>
    private static Dictionary<string, bool> Datasets()
    {
        var d = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var t in ProductIl.Types(ProductIl.Product))
        {
            Type[] ifaces;
            try { ifaces = t.GetInterfaces(); } catch { continue; }
            if (t.IsInterface || t.IsAbstract || !ifaces.Any(i => i.Name == "IExportDataset")) continue;
            bool reads = false, proj = false;
            foreach (var nt in ProductIl.Types(ProductIl.Product).Where(x => x == t || IsNestedIn(x, t)))
                foreach (var m in ProductIl.Methods(nt))
                    foreach (var c in ProductIl.Callees(m))
                    {
                        if (c.DeclaringType == typeof(CheckResult) && c.Name.StartsWith("get_", StringComparison.Ordinal)) reads = true;
                        if (IsProjection(c)) proj = true;
                    }
            if (reads) d[t.FullName!] = proj;
        }
        return d;
    }

    private static bool IsNestedIn(Type x, Type outer)
    {
        for (var t = x.DeclaringType; t is not null; t = t.DeclaringType) if (t == outer) return true;
        return false;
    }

    [Fact]
    public void Every_finding_file_writer_calls_the_one_projection_or_a_named_exemption()
    {
        Guard("the export projection census (zero offenders)");
        var universeA = UniverseA().ToList();
        foreach (var kv in universeA.OrderBy(k => k.Key))
            _out.WriteLine($"(a) {kv.Key}: governed={kv.Value}");
        var datasets = Datasets();
        foreach (var kv in datasets.OrderBy(k => k.Key))
            _out.WriteLine($"(b) {kv.Key}: projection={kv.Value}");

        var offenders = universeA.Where(kv => !kv.Value && !Exempt.ContainsKey(kv.Key))
            .Select(kv => $"{kv.Key} writes a file and reaches CheckResult.Message, but reaches no governed projection")
            .Concat(datasets.Where(kv => !kv.Value && !Exempt.ContainsKey(kv.Key))
                .Select(kv => $"{kv.Key} is an IExportDataset reading CheckResult without ExportFindingFields.For"))
            .ToList();

        Assert.True(offenders.Count == 0,
            "a finding writer bypasses the one export projection (I-E1; call ExportFindingFields.For, or exempt it with "
            + "the reason it is not a client export):\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Liveness_every_declared_writer_calls_the_projection_and_every_host_routes_through_one()
    {
        Guard("the export projection census liveness floors");
        var owners = Owners();
        var missing = Writers.Where(w => w.Value && !(owners.TryGetValue(w.Key, out var v) && v.Proj))
            .Select(w => $"{w.Key} no longer calls ExportFindingFields.For").ToList();

        var callers = ProductIl.AllCalls()
            .Select(x => (Caller: ProductIl.OwnerOf(x.Caller).Key, x.Callee)).ToList();
        foreach (var (caller, type, callee) in Routes)
            if (!callers.Any(x => x.Caller == caller && ProductIl.Is(x.Callee, type, callee)))
                missing.Add($"{caller} no longer calls {type.Name}.{callee}");

        var universe = UniverseA();
        var stale = Exempt.Where(e => e.Value.Compiled && !universe.ContainsKey(e.Key)).Select(e => "stale exemption " + e.Key);
        missing.AddRange(stale);
        Assert.True(missing.Count == 0, string.Join("\n", missing));
    }

    [Fact]
    public void The_page_writer_is_enumerated_structurally_through_the_call_graph()
    {
        // G3: the QuickCheck page writes its CSV with File.WriteAllTextAsync and reads no CheckResult.Message itself (the
        // writer does): only the transitive closure puts it in universe (a). It must be there, and governed.
        Guard("the export projection census closure liveness");
        const string page = "SQLTriage.Pages.QuickCheck.AutoExportQuickCheckResults";
        var universe = UniverseA();
        Assert.True(universe.TryGetValue(page, out var governed),
            $"the closure no longer enumerates {page}; universe (a) is:\n" + string.Join("\n", universe.Keys.OrderBy(k => k)));
        Assert.True(governed, $"{page} no longer reaches ExportFindingFields.For");
    }

    // ── BEHAVIOUR: CLI csv ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Cli_csv_carries_every_projection_field_under_its_own_header_full_licence()
    {
        var path = CsvResultWriter.Write(new[] { Result() }, _dir, DateTime.UtcNow, null, new Full(), Lookup());
        var csv = ParseCsv(File.ReadAllText(path));
        AssertCarriesEveryField(csv, 1, ExportFindingFields.For(Result(), new Full(), Lookup()));
        Assert.Equal(Fix, Cell(csv, 1, "FixText"));
        Assert.Equal(string.Join(" | ", Srcs), Cell(csv, 1, "Sources"));
        Assert.Equal(OffenderLines.UnreadableNoteText, Cell(csv, 1, "OffendersNote"));
        Assert.Equal("7", Cell(csv, 1, "OffendersTotal"));
        Assert.EndsWith("and 5 more", Cell(csv, 1, "Offenders"));
    }

    [Fact]
    public void Cli_csv_keeps_its_17_columns_in_place_and_appends_the_seven()
    {
        var path = CsvResultWriter.Write(new[] { Result() }, _dir, DateTime.UtcNow, null, new Full(), Lookup());
        var header = ParseCsv(File.ReadAllText(path))[0];
        Assert.Equal(
            "Server,CheckId,CheckName,Category,Severity,Status,Passed,IsAccepted,IsCorrupted,ErrorMessage,Message,ActualValue,ExpectedValue,DurationMs,ExecutedAtUtc,Verdict,CannotSee"
                .Split(','),
            header.Take(17));
        Assert.Equal("CannotSeeReason,Description,FixText,Sources,Offenders,OffendersTotal,OffendersNote".Split(','), header.Skip(17));
    }

    [Fact]
    public void Cli_csv_free_run_shows_the_notice_and_never_the_fix_text()
    {
        var path = CsvResultWriter.Write(new[] { Result() }, _dir, DateTime.UtcNow, null, entitlements: null, Lookup());
        var text = File.ReadAllText(path);
        Assert.Equal(Notice, Cell(ParseCsv(text), 1, "FixText"));
        Assert.DoesNotContain(Fix, text);
    }

    // ── BEHAVIOUR: QuickCheck page csv (R-C6) ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void Page_csv_carries_every_projection_field_and_keeps_its_13_columns_in_place()
    {
        var text = CsvResultWriter.BuildQuickCheckPageCsv(new[] { Result() }, new Full(), Lookup());
        var csv = ParseCsv(text);
        Assert.Equal(
            "Instance,CheckId,CheckName,Category,Severity,Passed,Accepted,AcceptanceReason,ActualValue,ExpectedValue,Message,DurationMs,ExecutedAt"
                .Split(','),
            csv[0].Take(13));
        AssertCarriesEveryField(csv, 1, ExportFindingFields.For(Result(), new Full(), Lookup()));
    }

    [Fact]
    public void Page_csv_free_run_shows_the_notice_and_never_the_fix_text()
    {
        var text = CsvResultWriter.BuildQuickCheckPageCsv(new[] { Result() }, null, Lookup());
        Assert.Equal(Notice, Cell(ParseCsv(text), 1, "FixText"));
        Assert.DoesNotContain(Fix, text);
    }

    [Fact]
    public void Page_csv_escapes_quotes_in_every_text_cell_and_drops_the_verdict_rows_fabricated_threshold()
    {
        var r = Result();
        r.InstanceName = "SRV \"A\", east";
        r.CheckName = "Has \"quotes\", and a comma";
        r.ActualValue = 0;
        r.ExpectedValue = 0;
        var numeric = new CheckResult
        {
            CheckId = "SQLT-NUMERIC", CheckName = "n", InstanceName = "S", Passed = false, ActualValue = 4, ExpectedValue = 1,
        };
        var csv = ParseCsv(CsvResultWriter.BuildQuickCheckPageCsv(new[] { r, numeric }, null, null));
        Assert.All(csv, row => Assert.Equal(csv[0].Count, row.Count));
        Assert.Equal("SRV \"A\", east", Cell(csv, 1, "Instance"));
        Assert.Equal("Has \"quotes\", and a comma", Cell(csv, 1, "CheckName"));
        Assert.Equal("", Cell(csv, 1, "ActualValue"));     // verdict row, no count supplied (portal-r1-01)
        Assert.Equal("", Cell(csv, 1, "ExpectedValue"));   // verdict row: nothing was compared
        Assert.Equal("4", Cell(csv, 2, "ActualValue"));    // numeric contract unchanged
        Assert.Equal("1", Cell(csv, 2, "ExpectedValue"));
    }

    // ── BEHAVIOUR: CLI json (R-C3/R-C9) ────────────────────────────────────────────────────────────────────────────

    /// <summary>A result-store file exactly as QuickCheckResultStore.WriteRun writes it.</summary>
    internal static string StoreJson(params CheckResult[] results) => JsonSerializer.Serialize(
        new QuickCheckResultStore.RunPayload
        {
            ServerName = "SRV-A", WrittenAtUtc = new DateTime(2026, 10, 26, 1, 0, 0, DateTimeKind.Utc), Results = results.ToList(),
        },
        QuickCheckResultStore.StoreJsonOptions);

    [Fact]
    public void Cli_json_carries_every_projection_field_as_a_key_and_stays_a_superset_of_the_store_file()
    {
        var before = StoreJson(Result());
        var after = CliJsonEnricher.Enrich(before, new Full(), Lookup());

        var b = (JsonObject)JsonNode.Parse(before)!["Results"]![0]!;
        var a = (JsonObject)JsonNode.Parse(after)!["Results"]![0]!;
        foreach (var kv in b)
            Assert.True(JsonNode.DeepEquals(kv.Value, a[kv.Key]), $"the export changed the store's key {kv.Key}");
        foreach (var p in Fields())
            Assert.True(a.ContainsKey(p.Name), $"the json export lacks the key {p.Name}");

        Assert.Equal(Fix, (string?)a["FixText"]);
        Assert.Equal(Srcs, a["Sources"]!.AsArray().Select(n => (string?)n));
        Assert.Equal(OffenderLines.UnreadableNoteText, (string?)a["OffendersNote"]);
        Assert.Equal(Why, (string?)a["Description"]);
        Assert.Equal(Reason, (string?)a["CannotSeeReason"]);
    }

    [Fact]
    public void Cli_json_free_run_adds_the_notice_as_FixText_and_never_writes_into_RecommendedAction()
    {
        var free = Result();
        free.RecommendedAction = null;   // a Free run's store file carries none (CheckRepositoryService strips it)
        var after = CliJsonEnricher.Enrich(StoreJson(free), null, Lookup());
        var a = (JsonObject)JsonNode.Parse(after)!["Results"]![0]!;
        Assert.Equal(Notice, (string?)a["FixText"]);
        Assert.False(a.ContainsKey("RecommendedAction"));
        Assert.DoesNotContain(Fix, after);
    }

    [Fact]
    public void Cli_json_leaves_an_existing_key_of_the_same_name_untouched()
    {
        var node = JsonNode.Parse(StoreJson(Result()))!;
        node["Results"]![0]!["FixText"] = "already here";
        var after = CliJsonEnricher.Enrich(node.ToJsonString(), new Full(), Lookup());
        Assert.Equal("already here", (string?)JsonNode.Parse(after)!["Results"]![0]!["FixText"]);
    }

    [Fact]
    public void Cli_json_round_trips_through_import_without_the_notice_becoming_fix_text()
    {
        var free = Result();
        free.RecommendedAction = null;
        free.InstanceName = "ZZ-EXPORT-ROUNDTRIP";
        var enriched = CliJsonEnricher.Enrich(StoreJson(free).Replace("\"SRV-A\"", "\"ZZ-EXPORT-ROUNDTRIP\""), null, Lookup());
        Assert.Contains(Notice, enriched);

        var store = new QuickCheckResultStore(NullLogger<QuickCheckResultStore>.Instance, Path.Combine(_dir, "store"));
        var repo = new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance, configuration: null, bundle: null);
        var importer = new ImportResultsService(store, repo, NullLogger<ImportResultsService>.Instance);

        var outcome = importer.ImportFile("cli-free.json", enriched);
        Assert.True(outcome.Success, outcome.Error);
        var landed = Assert.Single(store.ReadLatestRun("ZZ-EXPORT-ROUNDTRIP")!);
        Assert.NotEqual(Notice, landed.RecommendedAction);
        Assert.Null(landed.RecommendedAction);
    }

    // ── R-G8 (fix round 1): a Full-run store file exported under a denying licence ──────────────────────────────────

    private static CheckResult FullRunResult()
    {
        var r = Result();
        r.RecommendedAction = Fix;
        r.Eli5Remediation = "Turn auto-shrink off on AppDb (eli5 fix).";
        r.ObjectFixUnavailable = new[] { "AppDb: no per-object fix composed" };
        return r;
    }

    private static CheckResult ThirdParty() => new()
    {
        CheckId = "VA2108", CheckName = "Third-party rule", InstanceName = "SRV-A", Passed = false,
        Message = "m", RecommendedAction = "Microsoft's own remediation text",
    };

    [Fact]
    public void Cli_json_under_a_denying_licence_drops_a_full_run_files_fix_keys()
    {
        var after = CliJsonEnricher.Enrich(StoreJson(FullRunResult(), ThirdParty()), null, Lookup());
        var ours = (JsonObject)JsonNode.Parse(after)!["Results"]![0]!;
        foreach (var key in CliJsonEnricher.FixKeys)
            Assert.False(ours.ContainsKey(key), $"a denying licence exported the Full-only key {key}");
        Assert.Equal(Notice, (string?)ours["FixText"]);
        Assert.DoesNotContain(Fix, after);
        Assert.DoesNotContain("eli5 fix", after);
        Assert.Equal(Why, (string?)ours["Description"]);   // every non-fix key is kept
        Assert.Equal(Reason, (string?)ours["CannotSeeReason"]);
        // third-party text is not ours and is never withheld (FixStepsPresenter.IsOurs)
        var theirs = (JsonObject)JsonNode.Parse(after)!["Results"]![1]!;
        Assert.Equal("Microsoft's own remediation text", (string?)theirs["RecommendedAction"]);
    }

    [Fact]
    public void Cli_json_under_a_full_licence_keeps_a_full_run_files_fix_keys()
    {
        var before = StoreJson(FullRunResult());
        var a = (JsonObject)JsonNode.Parse(CliJsonEnricher.Enrich(before, new Full(), Lookup()))!["Results"]![0]!;
        var b = (JsonObject)JsonNode.Parse(before)!["Results"]![0]!;
        foreach (var key in new[] { "RecommendedAction", "Eli5Remediation", "ObjectFixUnavailable" })
        {
            Assert.True(b.ContainsKey(key), $"fixture defect: the store file lacks {key}");
            Assert.True(JsonNode.DeepEquals(b[key], a[key]), $"a Full licence changed {key}");
        }
        Assert.Equal(Fix, (string?)a["FixText"]);
    }

    [Fact]
    public void The_enricher_removes_exactly_the_fix_keys_the_fix_text_census_names()
    {
        var getters = (IEnumerable<string>)typeof(FixTextCensusTests)
            .GetField("FixTextGetters", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var onResult = getters.Select(g => g.Substring("get_".Length))
            .Where(n => typeof(CheckResult).GetProperty(n) is not null)
            .OrderBy(n => n, StringComparer.Ordinal);
        Assert.Equal(onResult, CliJsonEnricher.FixKeys.OrderBy(n => n, StringComparer.Ordinal));
    }

    // ── the projection itself ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_projection_falls_back_to_the_catalogue_and_is_empty_where_nothing_is_known()
    {
        var bare = new CheckResult { CheckId = Id, Passed = true };
        var x = ExportFindingFields.For(bare, new Full(), Lookup());
        Assert.Equal(Why, x.Description);
        Assert.Equal(Fix, x.FixText);
        Assert.Equal("", x.CannotSee);
        Assert.Equal("", x.Offenders);
        Assert.Equal("", x.OffendersTotal);
        Assert.Equal("", x.OffendersNote);

        var none = ExportFindingFields.For(new CheckResult { CheckId = "OTHER-1" }, null, null);
        Assert.Equal("", none.Sources);
        Assert.Equal("", none.FixText);   // third-party with no text: genuinely absent, not the notice
    }
}
