/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT: a connection record's <see cref="ServerConnection.ServerNames"/> can hold a LIST of
/// servers, and no code hands it straight to a connection builder. It goes through
/// <see cref="ServerConnection.GetServerList"/> or <see cref="SelectedServerResolver"/> first, so each
/// connection string names exactly one server.
///
/// <para><b>Why it matters.</b> A two-server data source reaches no server (error 26 after about 2.6 s
/// it before lane sweep2-wp2b: Test Query, capacity, the panel editor's test and column detection, the
/// dashboard's required-database check, the Ola job check, and the three Extended Events deploys plus
/// their session list, which also took the FIRST record rather than the selected one. The Ola deploy
/// did it through a parameter, a shape this census cannot see (below).</para>
///
/// <para><b>How.</b> <see cref="ServerListConnectionAnalyzer"/> reads the compiled product assembly,
/// per profile: the community build checks the sites it compiles (the panel editor, capacity and the
/// dashboard); Alerts, ScheduledTasks and XEvents exist only in the full build. It pins ZERO offenders,
/// never a count, because an IL count differs by build configuration. What it cannot see is listed at
/// the analyser's declaration: parameters, values changed by any call, arrays, other sinks, code the
/// profile does not compile, reflection. The specimen controls below prove each direction it claims,
/// including two of the blind shapes, so the list of blind spots is measured rather than recited.</para>
///
/// <para>Pins no number: every assertion is a presence or an emptiness, which is why it sits on
/// a <see cref="PinsNoProductNumberAttribute"/> mark for <c>ProductCountGuardCensusTests</c> rather than calling the build-configuration
/// guard.</para>
/// </summary>
// Walks the product IL (on SessionSafetyAnalyzer's decoder) for connection builders handed the
// raw ServerConnection.ServerNames list (lane sweep2-wp2b). Every assertion is a presence or an
// emptiness: the four sinks resolve, the builder calls found are non-empty, a known-clean call is
// present, the offender list is empty, and each specimen is or is not flagged. The sink-call and
// method counts are printed, never asserted. Deliberately NOT under Gated\.
// Widened in lane sweep2-sec1 (the credential boundary): the same walk also finds a record picked
// with no predicate and paired with a server outside its own list, and a call census finds every
// re-target of a built connection string. Still presences, emptinesses and one set by identity.
[PinsNoProductNumber("pins no number: asserts that the sinks resolve, that the builder calls found are non-empty, "
    + "that known-clean calls are present, that both offender lists are empty, that the field "
    + "fixpoint converged, that the re-target set is the one known builder, plus specimen presence "
    + "checks. Counts are printed, never asserted. Nothing frozen, nothing to invalidate.")]
public sealed class ServerListConnectionCensusTests
{
    private readonly ITestOutputHelper _out;

    public ServerListConnectionCensusTests(ITestOutputHelper output) => _out = output;

    private static readonly string[] ExpectedSinks =
    {
        "ServerConnection.GetConnectionString(String)",
        "ServerConnection.GetConnectionString(String, String)",
        "ServerConnection.GetConnectionStringForDashboard(String)",
        "DatabaseAvailabilityService.DatabaseExistsOnServerAsync(String, String, CancellationToken)",
        "new ServerTarget(ServerConnection, String)",
        "new TaskTarget(ServerConnection, String)",
    };

    [Fact]
    public void No_connection_builder_is_handed_a_raw_ServerNames_list()
    {
        var product = typeof(ServerConnection).Assembly;
        var sinks = ServerListConnectionAnalyzer.Sinks().Select(s => s.Name).ToList();
        var report = ServerListConnectionAnalyzer.Analyze(SessionSafetyAnalyzer.TypesOf(product));

        _out.WriteLine($"PRODUCT: {product.Location}");
        _out.WriteLine($"SINKS: {string.Join(" | ", sinks)}");
        _out.WriteLine($"WALK: methods with IL={report.MethodsWithIl} passes={report.Passes} (cap {ServerListConnectionAnalyzer.PassCap}) "
                     + $"converged={report.Converged} fields carrying ServerNames={report.CarryingFields} "
                     + $"fields carrying a pick={report.PickCarryingFields} sink calls={report.SinkCalls.Count}");
        foreach (var g in report.SinkCalls.GroupBy(c => c.Sink).OrderBy(g => g.Key, StringComparer.Ordinal))
            _out.WriteLine($"    {g.Key}: {g.Count()} call(s)");
        foreach (var c in report.SinkCalls.Where(c => c.Method.StartsWith("SQLTriage.Pages.", StringComparison.Ordinal)
                                                   || c.Method.StartsWith("SQLTriage.Components.", StringComparison.Ordinal)))
            _out.WriteLine("    PAGE/COMPONENT " + c);

        ServerListConnectionAnalyzer.Source().Should().NotBeNull(
            "the source is the ServerConnection.ServerNames getter. WHAT TO CHECK: whether the property "
            + "was renamed or moved, and what the analyser should now treat as the list.");
        foreach (var expected in ExpectedSinks)
            sinks.Should().Contain(expected,
                "every connection builder that takes a server name is a sink, matched by resolved token. "
                + "WHAT TO CHECK: whether " + expected + " was renamed, re-typed or lost its serverName "
                + "parameter, and whether the census still covers the builder that replaced it.");

        // The haystack, asserted before the needle: a census that finds no builder calls at all
        // reports no offenders.
        report.SinkCalls.Should().NotBeEmpty(
            "the walk found no call to any connection builder in the product assembly. WHAT TO CHECK: "
            + "SessionSafetyAnalyzer.Decode and Resolve against this build, and the sink list printed above.");
        report.SinkCalls.Should().Contain(
            c => c.Method == "SQLTriage.Components.Shared.PanelEditorModal.TestQuery" && !c.FromServerNames,
            "known-clean control: the panel editor's Test Query builds its connection from the resolved "
            + "server in BOTH profiles. WHAT TO CHECK: whether the method was renamed or moved, or the "
            + "analyser stopped reading Razor components.");

        var offenders = report.Offenders;
        foreach (var o in offenders) _out.WriteLine("OFFENDER " + o);

        offenders.Should().BeEmpty(
            "these calls hand a connection builder the value of ServerConnection.ServerNames, which can "
            + "hold a LIST of servers; a connection built from a list reaches no server, and splitting the "
            + "list somewhere else turns a DDL call that failed into one that runs: "
            + string.Join("; ", offenders) + ". WHAT TO CHECK, for each: which ONE server the caller means "
            + "(the page's selected server, see SelectedServerResolver, or each entry of GetServerList in "
            + "turn), whether a label beside it names that same server, and whether a confirm step names "
            + "it when the call runs DDL. Copying ServerNames into a parameter or through Trim() only hides "
            + "the call from this census; the list still reaches the server.");

        report.Converged.Should().BeTrue(
            "the field fixpoint stopped at the pass cap before it settled, so a field carrying ServerNames "
            + "or a pick may be missing and the offender lists may be short. WHAT TO CHECK: the passes "
            + "printed above against ServerListConnectionAnalyzer.PassCap, and which fields keep growing.");
    }

    /// <summary>
    /// THE CREDENTIAL BOUNDARY (lane sweep2-sec1, stated at <see cref="SelectedServerResolver"/>): no
    /// record picked with NO predicate is handed a server that did not come from its own list. The
    /// dashboard's three acts and the scheduler's unowned-pin branch did exactly that before this lane.
    /// </summary>
    [Fact]
    public void No_record_picked_with_no_predicate_is_sent_to_a_server_outside_its_own_list()
    {
        var product = typeof(ServerConnection).Assembly;
        var report = ServerListConnectionAnalyzer.Analyze(SessionSafetyAnalyzer.TypesOf(product));
        _out.WriteLine($"PRODUCT: {product.Location}");
        _out.WriteLine($"WALK: passes={report.Passes} converged={report.Converged} sink calls={report.SinkCalls.Count} "
                     + $"fields carrying a pick={report.PickCarryingFields}");
        foreach (var g in report.SinkCalls.GroupBy(c => c.Sink).OrderBy(g => g.Key, StringComparer.Ordinal))
            _out.WriteLine($"    {g.Key}: {g.Count()} call(s)");

        // The haystack: the pairing constructors are sinks, and both profiles construct a ServerTarget.
        report.SinkCalls.Any(c => c.Sink == "new ServerTarget(ServerConnection, String)").Should().BeTrue(
            "the walk found no ServerTarget construction, although SelectedServerResolver builds one in "
            + "every profile. WHAT TO CHECK: whether ServerListConnectionAnalyzer.Sinks still resolves the "
            + "pairing constructors, and whether the decoder still reads newobj.");
        // Known-clean controls are asserted SEEN here; that they are not flagged is covered by the
        // offender list below, which names the site when one is.
        foreach (var clean in new[]
        {
            "SQLTriage.Components.Shared.DynamicDashboard.ExecuteActionSqlAsync",
            "SQLTriage.Components.Shared.DynamicDashboard.RunAgentJobAsync",
            "SQLTriage.Components.Shared.DynamicDashboard.ShowJobDetails",
            "SQLTriage.Data.SqlServerConnectionFactory.GetCurrentConnectionString",
        })
            report.SinkCalls.Any(c => c.Method == clean).Should().BeTrue(
                "known-clean control: " + clean + " builds a connection string in BOTH profiles, and the "
                + "walk no longer sees it. WHAT TO CHECK: whether the method was renamed or moved, and "
                + "whether it still builds from a resolved target.");

        var offenders = report.PickOffenders;
        foreach (var o in offenders) _out.WriteLine("PICK OFFENDER " + o);
        offenders.Should().BeEmpty(
            "these calls hand a server to a saved connection record that was picked with no predicate (the "
            + "first enabled record, the first of a record list, or the default record), and the server did "
            + "not come from that same record's own GetServerList(): " + string.Join("; ", offenders) + ". The "
            + "connection string then carries that record's login, password and encryption settings to a "
            + "server the record does not list. WHAT TO CHECK, for each: which enabled record OWNS the server "
            + "(SelectedServerResolver.OwnerOf and TargetFor state the rule), what the caller does when no "
            + "record lists it (it must refuse and say why), and whether a label beside it names that same "
            + "server. A pick read back from a field has lost its identity and is flagged whatever it meets: "
            + "check where the field is written.");
    }

    /// <summary>
    /// The two discovery probes send a SEED record's login to servers found from it, by design (Adrian,
    /// 2026-09-22). The census does not flag them because the seed is a parameter (blind spot 1). This
    /// pins that the walk still SEES them, so the exception stays a stated one.
    /// </summary>
    [Fact]
    public void Discovery_exception_sites_are_seen_and_not_flagged()
    {
        var report = ServerListConnectionAnalyzer.Analyze(SessionSafetyAnalyzer.TypesOf(typeof(ServerConnection).Assembly));
        foreach (var site in new[]
        {
            "SQLTriage.Data.Services.Discovery.SqlTopologyProbe.ProbeAsync",
            "SQLTriage.Data.Services.Discovery.ServerReachabilityCheck.ProbeAsync",
        })
        {
            var calls = report.SinkCalls.Where(c => c.Method == site).ToList();
            foreach (var c in calls) _out.WriteLine("DISCOVERY " + c);
            calls.Should().NotBeEmpty(
                site + " is a named discovery exception, and the walk no longer sees its connection build. "
                + "WHAT TO CHECK: whether it was renamed or moved (the exception comment at its declaration "
                + "moves with it), or whether it now builds its string some other way.");
            calls.Should().NotContain(c => c.PickedRecordElsewhere,
                site + " is flagged. It sends its seed record's login to servers found from that seed, which "
                + "is a stated exception. WHAT TO CHECK: whether it still only probes servers found FROM its "
                + "seed (the comment at its declaration says why), and whether the analyser has learned to "
                + "follow parameters, in which case this exception needs a method-identity exclusion and a "
                + "specimen proving the exclusion holds only here.");
        }
    }

    /// <summary>
    /// SHAPE 3, a re-target: a call that points an already-built connection string at a server. A
    /// re-target carries the old record's login to the new server, and the dataflow shapes cannot see it.
    /// The set of product methods that do it is checked by identity; one is expected.
    /// </summary>
    [Fact]
    public void The_only_product_method_that_points_a_connection_string_at_a_server_is_the_record_builder()
    {
        var calls = ServerListConnectionAnalyzer.RetargetCalls(SessionSafetyAnalyzer.TypesOf(typeof(ServerConnection).Assembly));
        foreach (var c in calls) _out.WriteLine("RETARGET " + c);

        const string Builder = "SQLTriage.Data.Models.ServerConnection.GetConnectionString";
        calls.Should().Contain(c => c.Method == Builder,
            "the walk no longer sees ServerConnection.GetConnectionString set DataSource. WHAT TO CHECK: "
            + "whether the builder still uses SqlConnectionStringBuilder, and whether RetargetCalls still "
            + "resolves the call; a census that sees nothing reports nothing.");

        var unexpected = calls.Where(c => c.Method != Builder).ToList();
        unexpected.Should().BeEmpty(
            "these methods point a connection string at a server outside ServerConnection.GetConnectionString: "
            + string.Join("; ", unexpected) + ". If the string they change was built from a saved record, it "
            + "carries that record's login, password and encryption settings to the new server. WHAT TO "
            + "CHECK, for each: where the string came from, whether it carries a record's credentials, and "
            + "whether the new server is in that record's own GetServerList().");
    }

    // ── Specimen controls: the analyser's claims, measured on code compiled into this assembly ───────

    [Fact]
    public void Specimens_the_analyser_must_flag_are_flagged()
    {
        var report = ServerListConnectionAnalyzer.Analyze(SpecimenTypes());
        foreach (var c in report.SinkCalls) _out.WriteLine("SPECIMEN " + c);

        foreach (var name in new[]
        {
            nameof(Specimens.Offender_direct),
            nameof(Specimens.Offender_single_argument_overload),
            nameof(Specimens.Offender_dashboard_overload),
            nameof(Specimens.Offender_database_exists_check),
            // The via-local case goes RED: locals and arguments are tracked, so a copy into a local
            // before the call is still the list.
            nameof(Specimens.Offender_via_local),
            // Site 11's shape: a null-conditional read coalesced to "", merged across both branches.
            nameof(Specimens.Offender_null_conditional_coalesced),
            nameof(Specimens.Offender_ternary),
            // Hoisted across an await into a state-machine field, and captured into a closure field.
            nameof(Specimens.Offender_hoisted_across_await),
            nameof(Specimens.Offender_captured_by_lambda),
        })
            report.SinkCalls.Should().Contain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal) && c.FromServerNames,
                $"specimen {name} passes ServerNames to a connection builder and the analyser must flag it. "
                + "WHAT TO CHECK: the transfer rule for the shape this specimen uses in ServerListConnectionAnalyzer.Walk.");
    }

    [Fact]
    public void Specimens_the_analyser_must_pass_are_seen_and_passed_including_its_two_measured_blind_spots()
    {
        var report = ServerListConnectionAnalyzer.Analyze(SpecimenTypes());
        foreach (var c in report.SinkCalls) _out.WriteLine("SPECIMEN " + c);

        foreach (var name in new[]
        {
            nameof(Specimens.Clean_first_of_server_list),
            nameof(Specimens.Clean_each_of_server_list),
            nameof(Specimens.Clean_resolved_target),
            // BLIND SPOT 1, measured: the list arrives as a PARAMETER. This was the Ola deploy's shape.
            nameof(Specimens.Blind_parameter_callee),
            // BLIND SPOT 2, measured: the list passes through a call (Trim) on the way.
            nameof(Specimens.Blind_trimmed),
        })
        {
            report.SinkCalls.Should().Contain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal),
                $"specimen {name} calls a connection builder, so the walk must SEE the call before its "
                + "silence about it means anything. WHAT TO CHECK: the decoder and the sink list.");
            report.SinkCalls.Should().NotContain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal) && c.FromServerNames,
                $"specimen {name} must not be flagged. If it is a Blind_ specimen and it is now flagged, the "
                + "analyser has learned to see that shape: WHAT TO CHECK is the blind-spot list at "
                + "ServerListConnectionAnalyzer's declaration and in this class's summary, which would then be stale.");
        }
    }

    [Fact]
    public void Pick_specimens_the_analyser_must_flag_are_flagged()
    {
        var report = ServerListConnectionAnalyzer.Analyze(SpecimenTypes());
        foreach (var c in report.SinkCalls.Where(c => c.Method.Contains(".Pick_", StringComparison.Ordinal)))
            _out.WriteLine("SPECIMEN " + c);

        foreach (var name in new[]
        {
            nameof(Specimens.Pick_offender_first_enabled_to_selected),
            nameof(Specimens.Pick_offender_indexed_first_record),
            nameof(Specimens.Pick_offender_default_record),
            // The dashboard acts' shape before lane sweep2-sec1.
            nameof(Specimens.Pick_offender_old_dashboard_act),
            // The scheduler's unowned-pin branch before lane sweep2-sec1.
            nameof(Specimens.Pick_offender_scheduler_fallback),
            nameof(Specimens.Pick_offender_first_record_as_target),
            nameof(Specimens.Pick_offender_first_record_as_tuple),
            // AND-join: the record's own server on one path, another on the other.
            nameof(Specimens.Pick_offender_own_server_on_one_path_only),
            // Read back from a state-machine field: identity lost, so flagged.
            nameof(Specimens.Pick_offender_hoisted_across_await),
        })
            report.SinkCalls.Should().Contain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal) && c.PickedRecordElsewhere,
                $"specimen {name} hands a server to a record picked with no predicate, and the server is not "
                + "from that record's own list, so the analyser must flag it. WHAT TO CHECK: the pick, list and "
                + "element rules in ServerListConnectionAnalyzer.Result and the sink check in Walk.");
    }

    [Fact]
    public void Pick_specimens_the_analyser_must_pass_are_seen_and_passed_including_its_measured_blind_spots()
    {
        var report = ServerListConnectionAnalyzer.Analyze(SpecimenTypes());
        foreach (var c in report.SinkCalls.Where(c => c.Method.Contains(".Pick_", StringComparison.Ordinal)))
            _out.WriteLine("SPECIMEN " + c);

        foreach (var name in new[]
        {
            // The connection factory's tail before lane sweep2-sec1: enabled[0] twice is ONE pick.
            nameof(Specimens.Pick_clean_factory_tail),
            nameof(Specimens.Pick_clean_factory_tail_through_a_null_conditional_field),
            nameof(Specimens.Pick_clean_each_of_the_first_records_servers),
            nameof(Specimens.Pick_clean_first_via_linq),
            nameof(Specimens.Pick_clean_owner_lookup),
            // A pick WITH a predicate is an owner lookup, not a pick.
            nameof(Specimens.Pick_clean_predicate_lookup),
            nameof(Specimens.Pick_clean_first_record_own_server_as_target),
            // BLIND, measured: the record list passes through a call before the pick.
            nameof(Specimens.Pick_blind_list_through_a_call),
            // BLIND, measured: the record is a PARAMETER (the discovery probes' shape).
            nameof(Specimens.Pick_blind_record_parameter),
            // BLIND, measured: one record taken by Last(), blind spot (8).
            nameof(Specimens.Pick_blind_last_record),
            // BLIND, measured: CurrentServer, a record with no list in sight, blind spot (8).
            nameof(Specimens.Pick_blind_current_server),
        })
        {
            report.SinkCalls.Should().Contain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal),
                $"specimen {name} builds a connection string or pairs a record with a server, so the walk "
                + "must SEE it before its silence means anything. WHAT TO CHECK: the decoder and the sink list.");
            report.SinkCalls.Should().NotContain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal) && c.PickedRecordElsewhere,
                $"specimen {name} must not be flagged. If it is a Pick_blind_ specimen and it is now flagged, the "
                + "analyser has learned to see that shape: WHAT TO CHECK is the blind-spot list at "
                + "ServerListConnectionAnalyzer's declaration, which would then be stale.");
        }
    }

    /// <summary>
    /// SHAPE 4 (lane gemini-tables-build batch 2, item multi-server-record-acts-on-first-server, finding
    /// C3-M1). INVARIANT: code that resolves a server from a multi-server connection record acts on the
    /// server it was asked for, or refuses with a sentence; it never silently takes the first. No record
    /// found by a SERVER-NAME predicate is handed a positional element (its first server) of its own list.
    /// Before the fix this was the remediation executor's two ResolveConnectionString overloads and the
    /// id fallback of MissingIndexService and ServerSizingService; all now go through ServerRecordResolver.
    /// Run on BOTH profiles (IL is per profile).
    /// </summary>
    [Fact]
    public void No_record_found_by_a_server_name_is_sent_to_its_first_server()
    {
        var product = typeof(ServerConnection).Assembly;
        var report = ServerListConnectionAnalyzer.Analyze(SessionSafetyAnalyzer.TypesOf(product));
        _out.WriteLine($"PRODUCT: {product.Location}");
        _out.WriteLine($"WALK: passes={report.Passes} converged={report.Converged} sink calls={report.SinkCalls.Count}");

        // The haystack: the shared resolver builds a connection string in every profile.
        report.SinkCalls.Any(c => c.Method == "SQLTriage.Data.ServerRecordResolver.ConnectionString").Should().BeTrue(
            "known-clean control: ServerRecordResolver.ConnectionString builds the connection string for the "
            + "server it resolved, in BOTH profiles. WHAT TO CHECK: whether it was renamed or moved, and the decoder.");

        var offenders = report.OwnerOffenders;
        foreach (var o in offenders) _out.WriteLine("OWNER OFFENDER " + o);
        offenders.Should().BeEmpty(
            "these calls find a connection record by a SERVER NAME and then connect to a positional element of "
            + "that record's own GetServerList() (its first server), so a request for the second server of a "
            + "multi-server record runs on the first: " + string.Join("; ", offenders) + ". WHAT TO CHECK, for "
            + "each: resolve through ServerRecordResolver (the requested server in the record's spelling, or a "
            + "refusal naming the record), or SelectedServerResolver when the page's selector is the input.");
    }

    [Fact]
    public void Owner_specimens_the_analyser_must_flag_are_flagged()
    {
        var report = ServerListConnectionAnalyzer.Analyze(SpecimenTypes());
        foreach (var c in report.SinkCalls.Where(c => c.Method.Contains(".Owner_", StringComparison.Ordinal)))
            _out.WriteLine("SPECIMEN " + c);

        foreach (var name in new[]
        {
            // The remediation executor's ResolveConnectionString before 2026-11-04.
            nameof(Specimens.Owner_offender_found_by_name_then_first_server),
            // MissingIndexService / ServerSizingService: the match, else the first (the id path).
            nameof(Specimens.Owner_offender_match_else_first),
            nameof(Specimens.Owner_offender_first_or_default_predicate_then_First),
            // Read back from a state-machine field: identity lost, so flagged.
            nameof(Specimens.Owner_offender_hoisted_across_await),
            nameof(Specimens.Owner_offender_first_server_as_target),
        })
            report.SinkCalls.Should().Contain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal) && c.OwnerSentToPosition,
                $"specimen {name} finds a record by a server name and connects to its first server, so the analyser "
                + "must flag it. WHAT TO CHECK: IsOwnerLookup, TargetReadsServerList and the positional rules in "
                + "ServerListConnectionAnalyzer.Result, and the shape-4 sink check in Walk.");
    }

    [Fact]
    public void Owner_specimens_the_analyser_must_pass_are_seen_and_passed_including_its_measured_blind_spots()
    {
        var report = ServerListConnectionAnalyzer.Analyze(SpecimenTypes());
        foreach (var c in report.SinkCalls.Where(c => c.Method.Contains(".Owner_", StringComparison.Ordinal)
                                                   || c.Method.EndsWith(".Pick_clean_predicate_lookup", StringComparison.Ordinal)))
            _out.WriteLine("SPECIMEN " + c);

        foreach (var name in new[]
        {
            nameof(Specimens.Owner_clean_matched_server),
            nameof(Specimens.Owner_clean_each_server),
            // The requested name itself (shape 2's clean owner lookup).
            nameof(Specimens.Pick_clean_predicate_lookup),
            // A lookup by id (QueryPlanModal's shape): the predicate does not read GetServerList.
            nameof(Specimens.Owner_clean_lookup_by_id_predicate_then_first),
            nameof(Specimens.Owner_clean_shared_resolver),
            // BLIND, measured: a record found by GetConnection(id), blind spot (9).
            nameof(Specimens.Owner_blind_id_lookup),
            // BLIND, measured: the first server taken through a helper, blind spot (9).
            nameof(Specimens.Owner_blind_first_through_a_helper),
        })
        {
            report.SinkCalls.Should().Contain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal),
                $"specimen {name} builds a connection string or pairs a record with a server, so the walk "
                + "must SEE it before its silence means anything. WHAT TO CHECK: the decoder and the sink list.");
            report.SinkCalls.Should().NotContain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal) && c.OwnerSentToPosition,
                $"specimen {name} must not be flagged. If it is an Owner_blind_ specimen and it is now flagged, the "
                + "analyser has learned to see that shape: WHAT TO CHECK is blind spot (9) at "
                + "ServerListConnectionAnalyzer's declaration, which would then be stale.");
        }
    }

    [Fact]
    public void Retarget_specimens_are_found_and_clean_ones_are_not()
    {
        var calls = ServerListConnectionAnalyzer.RetargetCalls(SpecimenTypes());
        foreach (var c in calls) _out.WriteLine("SPECIMEN " + c);

        foreach (var name in new[]
        {
            nameof(Specimens.Retarget_offender_data_source),
            nameof(Specimens.Retarget_offender_indexer),
            nameof(Specimens.Retarget_offender_replace),
        })
            calls.Should().Contain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal),
                $"specimen {name} points a built connection string at another server and the call census must "
                + "find it. WHAT TO CHECK: the matching rules in ServerListConnectionAnalyzer.RetargetCalls.");

        foreach (var name in new[]
        {
            nameof(Specimens.Retarget_clean_initial_catalog),
            nameof(Specimens.Retarget_clean_dictionary_server_key),
            nameof(Specimens.Retarget_clean_unrelated_replace),
        })
            calls.Should().NotContain(c => c.Method.EndsWith("." + name, StringComparison.Ordinal),
                $"specimen {name} does not change which server a connection string names, and the call census "
                + "must not report it. WHAT TO CHECK: the declaring-type and literal rules in RetargetCalls.");
    }

    private static IEnumerable<Type> SpecimenTypes()
    {
        var all = new List<Type>();
        void Add(Type t)
        {
            all.Add(t);
            foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) Add(n);
        }
        Add(typeof(Specimens));
        return all;
    }

    /// <summary>Compiled, never run. Each method is one shape the analyser claims to classify.</summary>
    private static class Specimens
    {
        public static string Offender_direct(ServerConnection c) => c.GetConnectionString(c.ServerNames, "master");

        public static string Offender_single_argument_overload(ServerConnection c) => c.GetConnectionString(c.ServerNames);

        public static string Offender_dashboard_overload(ServerConnection c) => c.GetConnectionStringForDashboard(c.ServerNames);

        public static Task<bool> Offender_database_exists_check(ServerConnection c, DatabaseAvailabilityService svc) =>
            svc.DatabaseExistsOnServerAsync(c.ServerNames, "SQLWATCH");

        public static string Offender_via_local(ServerConnection c)
        {
            var names = c.ServerNames;
            var database = c.Database;
            return c.GetConnectionString(names, database);
        }

        public static Task<bool> Offender_null_conditional_coalesced(ServerConnection? c, DatabaseAvailabilityService svc)
        {
            var serverName = c?.ServerNames ?? "";
            return svc.DatabaseExistsOnServerAsync(serverName, "SQLWATCH");
        }

        public static string Offender_ternary(ServerConnection c, bool pickList, string other) =>
            c.GetConnectionString(pickList ? c.ServerNames : other, "master");

        public static async Task<string> Offender_hoisted_across_await(ServerConnection c)
        {
            var names = c.ServerNames;
            await Task.Yield();
            return c.GetConnectionString(names, "master");
        }

        public static Func<string> Offender_captured_by_lambda(ServerConnection c)
        {
            var names = c.ServerNames;
            return () => c.GetConnectionString(names, "master");
        }

        public static string Clean_first_of_server_list(ServerConnection c) =>
            c.GetConnectionString(c.GetServerList().First(), "master");

        public static List<string> Clean_each_of_server_list(ServerConnection c)
        {
            var built = new List<string>();
            foreach (var name in c.GetServerList()) built.Add(c.GetConnectionString(name, "master"));
            return built;
        }

        public static string? Clean_resolved_target(ServerConnection c, string? selected)
        {
            var target = SelectedServerResolver.Resolve(c, selected);
            return target == null ? null : target.Record.GetConnectionString(target.Server, "master");
        }

        public static string Blind_parameter(ServerConnection c) => Blind_parameter_callee(c, c.ServerNames);

        public static string Blind_parameter_callee(ServerConnection c, string serverName) =>
            c.GetConnectionString(serverName, "master");

        public static string Blind_trimmed(ServerConnection c) => c.GetConnectionString(c.ServerNames.Trim(), "master");

        // ── Shape 2: a record picked with no predicate, and the server it is handed ──────────────────

        public static string Pick_offender_first_enabled_to_selected(ServerConnectionManager m, string selected) =>
            m.GetEnabledConnections().FirstOrDefault()!.GetConnectionString(selected, "master");

        public static string Pick_offender_indexed_first_record(ServerConnectionManager m, string selected) =>
            m.GetEnabledConnections()[0].GetConnectionString(selected);

        public static string? Pick_offender_default_record(IServerConnectionManager m, string selected) =>
            m.GetDefaultConnection()?.GetConnectionStringForDashboard(selected);

        public static string Pick_offender_old_dashboard_act(ServerConnectionManager m, string selected)
        {
            var conn = m.GetEnabledConnections().FirstOrDefault();
            if (conn == null) return "";
            var serverName = selected;
            if (string.IsNullOrEmpty(serverName))
                serverName = conn.GetServerList().FirstOrDefault() ?? "";
            return conn.GetConnectionString(serverName, "master");
        }

        public static object Pick_offender_scheduler_fallback(IReadOnlyList<ServerConnection> enabled, string pinned) =>
            new ScheduledTaskEngine.TaskTarget(enabled[0], pinned);

        public static ServerTarget Pick_offender_first_record_as_target(List<ServerConnection> enabled, string selected) =>
            new(enabled.First(), selected);

        public static (ServerConnection, string) Pick_offender_first_record_as_tuple(IEnumerable<ServerConnection> enabled, string selected) =>
            (enabled.First(), selected);

        public static string Pick_offender_own_server_on_one_path_only(ServerConnectionManager m, bool own, string selected)
        {
            var conn = m.GetEnabledConnections()[0];
            var server = own ? conn.GetServerList()[0] : selected;
            return conn.GetConnectionString(server);
        }

        public static async Task<string> Pick_offender_hoisted_across_await(ServerConnectionManager m, string selected)
        {
            var conn = m.GetEnabledConnections().First();
            await Task.Yield();
            return conn.GetConnectionString(selected);
        }

        public static string? Pick_clean_factory_tail(ServerConnectionManager m)
        {
            var enabled = m.GetEnabledConnections();
            if (enabled != null && enabled.Count > 0)
            {
                var serverList = enabled[0].GetServerList();
                if (serverList.Count > 0)
                    return enabled[0].GetConnectionStringForDashboard(serverList[0]);
            }
            return null;
        }

        private static readonly ServerConnectionManager? _manager = null;

        // The same tail with the list read through a null-conditional on a field, exactly as the
        // factory wrote it. The list reaches the pick site through a join; the single-phase walk
        // flagged this (measured 2026-09-22 on the product), which is why the walk has two phases.
        public static string? Pick_clean_factory_tail_through_a_null_conditional_field()
        {
            var enabled = _manager?.GetEnabledConnections();
            if (enabled != null && enabled.Count > 0)
            {
                var serverList = enabled[0].GetServerList();
                if (serverList.Count > 0)
                    return enabled[0].GetConnectionStringForDashboard(serverList[0]);
            }
            return null;
        }

        public static List<string> Pick_clean_each_of_the_first_records_servers(ServerConnectionManager m)
        {
            var conn = m.GetEnabledConnections().First();
            var built = new List<string>();
            foreach (var s in conn.GetServerList()) built.Add(conn.GetConnectionString(s, "master"));
            return built;
        }

        public static string Pick_clean_first_via_linq(IReadOnlyList<ServerConnection> enabled)
        {
            var c = enabled.First();
            return c.GetConnectionString(c.GetServerList().First(), "master");
        }

        public static string? Pick_clean_owner_lookup(ServerConnectionManager m, string selected)
        {
            var t = SelectedServerResolver.TargetFor(m.GetEnabledConnections(), selected);
            return t == null ? null : t.Record.GetConnectionString(t.Server, "master");
        }

        public static string? Pick_clean_predicate_lookup(ServerConnectionManager m, string selected) =>
            m.GetEnabledConnections().FirstOrDefault(c => c.GetServerList().Contains(selected))?.GetConnectionString(selected);

        public static ServerTarget Pick_clean_first_record_own_server_as_target(IReadOnlyList<ServerConnection> enabled) =>
            new(enabled[0], enabled[0].GetServerList()[0]);

        public static string Pick_blind_list_through_a_call(ServerConnectionManager m, string selected) =>
            m.GetEnabledConnections().ToList()[0].GetConnectionString(selected);

        public static string Pick_blind_record_parameter(ServerConnection seed, string found) =>
            seed.GetConnectionString(found, "master");

        // BLIND, measured (fix round 1, 2026-09-23): Last() is not one of the pick shapes the analyser
        // reads, so one record taken this way and paired with another server is not flagged. If this
        // specimen is ever FLAGGED, the analyser has learned the shape and blind spot (8) at
        // ServerListConnectionAnalyzer's declaration is stale.
        public static string Pick_blind_last_record(ServerConnectionManager m, string selected) =>
            m.GetEnabledConnections().Last().GetConnectionString(selected, "master");

        // BLIND, measured (fix round 1, 2026-09-23): CurrentServer hands back ONE record with no record
        // list in sight, so pairing it with a server outside its own list is not flagged. Same staleness
        // rule as the specimen above.
        public static string? Pick_blind_current_server(ServerConnectionManager m, string selected) =>
            m.CurrentServer?.GetConnectionString(selected, "master");

        // ── Shape 4: a record found by a server name, sent to its first server ───────────────────────

        public static string? Owner_offender_found_by_name_then_first_server(ServerConnectionManager m, string asked)
        {
            var conn = m.GetConnection(asked)
                       ?? m.GetConnections().Find(c => c.GetServerList().Exists(s =>
                            string.Equals(s, asked, StringComparison.OrdinalIgnoreCase)));
            if (conn == null) return null;
            var servers = conn.GetServerList();
            var server = servers.Count > 0 ? servers[0] : asked;
            return conn.GetConnectionString(server, "master");
        }

        public static string? Owner_offender_match_else_first(ServerConnectionManager m, string asked)
        {
            var conn = m.GetConnections().Find(c => c.GetServerList().Exists(s =>
                string.Equals(s, asked, StringComparison.OrdinalIgnoreCase)));
            if (conn == null) return null;
            var servers = conn.GetServerList();
            var server = servers.FirstOrDefault(s => string.Equals(s, asked, StringComparison.OrdinalIgnoreCase))
                         ?? (servers.Count > 0 ? servers[0] : asked);
            return conn.GetConnectionString(server, "master");
        }

        public static string? Owner_offender_first_or_default_predicate_then_First(IServerConnectionManager m, string asked)
        {
            var conn = m.GetEnabledConnections().FirstOrDefault(c => c.GetServerList().Contains(asked));
            return conn?.GetConnectionString(conn.GetServerList().First());
        }

        public static async Task<string?> Owner_offender_hoisted_across_await(ServerConnectionManager m, string asked)
        {
            var conn = m.GetConnections().Find(c => c.GetServerList().Contains(asked));
            var servers = conn!.GetServerList();
            await Task.Yield();
            return conn.GetConnectionString(servers[0], "master");
        }

        public static ServerTarget? Owner_offender_first_server_as_target(ServerConnectionManager m, string asked)
        {
            var conn = m.GetConnections().Find(c => c.GetServerList().Contains(asked));
            return conn == null ? null : new ServerTarget(conn, conn.GetServerList()[0]);
        }

        public static string? Owner_clean_matched_server(ServerConnectionManager m, string asked)
        {
            var conn = m.GetConnections().Find(c => c.GetServerList().Contains(asked));
            var match = conn?.GetServerList().FirstOrDefault(s => string.Equals(s, asked, StringComparison.OrdinalIgnoreCase));
            return match == null ? null : conn!.GetConnectionString(match, "master");
        }

        public static List<string> Owner_clean_each_server(ServerConnectionManager m, string asked)
        {
            var built = new List<string>();
            var conn = m.GetConnections().Find(c => c.GetServerList().Contains(asked));
            if (conn == null) return built;
            foreach (var s in conn.GetServerList()) built.Add(conn.GetConnectionString(s, "master"));
            return built;
        }

        public static string? Owner_clean_lookup_by_id_predicate_then_first(ServerConnectionManager m, string id)
        {
            var conn = m.GetEnabledConnections().FirstOrDefault(c => c.Id == id);
            return conn?.GetConnectionString(conn.GetServerList().FirstOrDefault() ?? "", "master");
        }

        public static string? Owner_clean_shared_resolver(ServerConnectionManager m, string asked)
        {
            var r = ServerRecordResolver.Resolve(m, asked);
            return r.Target?.Record.GetConnectionString(r.Target.Server, "master");
        }

        public static string? Owner_blind_id_lookup(ServerConnectionManager m, string id)
        {
            var conn = m.GetConnection(id);
            return conn?.GetConnectionString(conn.GetServerList()[0], "master");
        }

        public static string? Owner_blind_first_through_a_helper(ServerConnectionManager m, string asked)
        {
            var conn = m.GetConnections().Find(c => c.GetServerList().Contains(asked));
            return conn?.GetConnectionString(FirstOf(conn.GetServerList()), "master");
        }

        private static string FirstOf(List<string> servers) => servers[0];

        // ── Shape 3: a re-target of a built connection string ────────────────────────────────────────

        public static string Retarget_offender_data_source(string built, string other) =>
            new SqlConnectionStringBuilder(built) { DataSource = other }.ConnectionString;

        public static string Retarget_offender_indexer(string built, string other)
        {
            var b = new SqlConnectionStringBuilder(built);
            b["Data Source"] = other;
            return b.ConnectionString;
        }

        public static string Retarget_offender_replace(string built, string other) =>
            built.Replace("Server=old-host", "Server=" + other);

        public static string Retarget_clean_initial_catalog(string built) =>
            new SqlConnectionStringBuilder(built) { InitialCatalog = "msdb" }.ConnectionString;

        public static void Retarget_clean_dictionary_server_key(Dictionary<string, string> audit, string server) =>
            audit["Server"] = server;

        public static string Retarget_clean_unrelated_replace(string text) => text.Replace("a", "b");
    }
}
