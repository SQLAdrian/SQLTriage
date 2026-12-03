/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// An UNARMED live test must SKIP, never PASS. STRUCTURAL census (reads the compiled test assembly's
/// IL, not characters), lane sweep2-wp1c, 2026-09-25.
///
/// <para><b>The invariant.</b> Every test method in this assembly (any attribute derived from
/// <see cref="FactAttribute"/>, which includes <see cref="TheoryAttribute"/>) that can REACH a call to
/// <c>System.Environment.GetEnvironmentVariable</c> is declared so the runner skips it when unarmed:
/// (a) its Fact-family attribute is a subclass whose constructor IL calls <c>FactAttribute.set_Skip</c>
/// (<see cref="LiveFactAttribute"/>, <c>Portal/ArmedLiveFactAttribute</c>, the nested copies); or
/// (b) it carries a constant non-empty <c>Skip = "..."</c>, read from <see cref="CustomAttributeData"/>
/// so an ARMED run does not change this census's answer; or (c) it is on
/// <see cref="NonArmingEnvironmentReads"/>, with the reason its read arms nothing.</para>
///
/// <para><b>Why the read and not the return.</b> A quiet pass is a test that returns normally, with no
/// assertion run, because an arming input is absent. This census does not look for the <c>return</c>;
/// it makes the arming READ itself require a skip gate. That is what makes it independent of the
/// distance between the read and the return, and of whether the read sits in a property, a static
/// field, a helper, a lambda or a constructor. The text walk it replaces
/// (<c>Portal/LiveHarnessArmingCensusTests</c> until 2026-09-25) needed the read and a bare
/// <c>return;</c> within six lines, and fifteen tests with the read hoisted into a property returned
/// green unarmed beside it.</para>
///
/// <para><b>Reach</b> = the test method; its compiler-generated async or iterator state machine; its
/// declaring class's instance constructors (xUnit constructs the class per test); every method of THIS
/// assembly it calls, creates or takes a delegate to (call, callvirt, newobj, ldftn, ldvirtftn),
/// transitively, each with its own state machine; and every STATIC field of this assembly it loads
/// (ldsfld, ldsflda) whose initializer segment in the type initializer (the instructions after the
/// previous <c>stsfld</c> up to that field's <c>stsfld</c>) reads the environment. That last clause
/// exists because <c>private static readonly string? X = Environment.GetEnvironmentVariable(..)</c>
/// compiles the read into the .cctor and the test does only <c>ldsfld</c>
/// (Private/PerformanceReportScopeLiveHarness.cs, Target and OutDir). Visited set, no depth cap.</para>
///
/// <para><b>Its limits, stated so nobody reads more into a green than it holds.</b>
/// It does not check that the variable named in <c>[LiveFact(...)]</c> is the one the body reads.
/// It does not follow reads made inside the PRODUCT assembly (those configure the product; they do not
/// arm a test). A skip-computing attribute whose predicate is not about the environment
/// (<c>Bip39WordlistFact</c>) satisfies it; <c>CorpusFact</c>'s predicate is about the environment
/// since 2026-10-16 (it skips when SQLTRIAGE_CORPUS_CHECKS is unset). A subclass of a skip-computing subclass
/// is recognised only if its OWN constructor calls <c>set_Skip</c>. A call through an interface or a
/// virtual slot reaches the declared method, not its overrides. A static field assigned outside its
/// type initializer is not traced. It does not see reads in <c>IAsyncLifetime.InitializeAsync</c>, in
/// class or collection fixture constructors, in <c>MemberData</c>/<c>ClassData</c> sources, or in the
/// constructor of a class that inherits its [Fact]s from a base (none existed at 7a6b71a). Inside a type
/// initializer a field is tainted only by a read in ITS OWN segment: a read stored in a local and assigned
/// to a LATER field is missed, and the field whose segment holds the read is flagged even if it never
/// receives the value (gate finding G3; no static constructor in Tests/ read the environment at 7a6b71a).
/// Only calls to <c>Environment.GetEnvironmentVariable</c> count as reads: an expression tree,
/// <c>GetEnvironmentVariables()[..]</c> and <c>ExpandEnvironmentVariables</c> are not seen (gate finding
/// G4; none was used in Tests/ at 7a6b71a). And a test
/// that IS armed but returns quietly when a fixture is missing is outside it (board item
/// NEW-wp1c-armed-quiet-returns).</para>
///
/// <para><b>It pins no number.</b> Every assertion is a presence, an emptiness or a boolean; counts are
/// printed, never asserted. Every IL token it could not resolve inside a reached method is printed
/// and fails the test (an unresolved edge is reported, never silently dropped). It reads the TEST
/// assembly only, on <see cref="I1ConfigStoreAnalyzer"/>'s decoder (one decoder, not two).</para>
///
/// <para>NON-Gated on purpose: it runs on community, full and full+private, and each profile's
/// census sees only what that profile compiles. Register keys whose class is not compiled in this
/// build (Portal\ in community, Private\ outside full+private) are not asserted on.</para>
/// </summary>
public class LiveHarnessArmingIlCensusTests
{
    private readonly ITestOutputHelper _out;

    public LiveHarnessArmingIlCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>
    /// Tests that reach an environment read that ARMS NOTHING, each with its reason. Keyed
    /// <c>OuterClass.Method</c> (the outermost declaring class; every overload of a name shares the
    /// key). An entry is a claim: the stale check below turns it RED when its class is compiled here
    /// and no unskipped test under that key reads the environment any more.
    /// </summary>
    private static readonly Dictionary<string, string> NonArmingEnvironmentReads = new(StringComparer.Ordinal)
    {
        ["ProfileValueExactGuardTests.The_guard_builds_only_an_exact_profile"] =
            "reads DOTNET_HOST_PATH only to choose which dotnet host starts the guard's msbuild run (falling back to "
            + "'dotnet' on PATH). Unset, every shape row still runs and asserts its exit code; nothing is skipped or armed "
            + "by it (lane bundle-community-public-download A2, dev gate F2).",

        ["FullAuditConfirmRenderTests.Writes_the_rendered_dialog_for_the_shipped_scripts"] =
            "reads FULLDIAG_DIALOG_TEXT_OUT only to choose a file to ALSO write the rendered dialog to (the builder's "
            + "dialog-text.txt for the wording review). Unset, the test renders the five shipped scripts and asserts the "
            + "same; nothing is skipped or armed by it (lane service-first-u8-stage2b).",

        ["FullAuditConfirmRenderTests.Renders_dialog_with_accessibility_and_focus_attributes"] =
            "reads FULLDIAG_EVIDENCE_DIR only to choose a folder to ALSO write the rendered dialog.html to (evidence for the "
            + "lane's REPORT). Unset, the test renders the dialog and asserts every accessibility attribute the same, and writes "
            + "nothing; nothing is skipped or armed by it (lane sqltriage-fulldiag-confirm-below-fold, round 2 D1; train 8 2026-10-20).",

        ["PlanCacheReaderSqlTests.Reader_sql_sha_is_pinned_for_the_corpus_cost_census"] =
            "reads SQLT_DUMP_READER_SQL only to choose a file to ALSO write the runtime PlanCacheReader.Sql to (the source of "
            + "the corpus cost-census reader copy, C2-09). Unset, the test hashes the batch and asserts the same pin, and writes "
            + "nothing; nothing is skipped or armed by it (lane bundle-our-own-footprint-on-the-client-s-server, 2026-11-25).",

        ["AppUserStateTypeInitRaceHarnessTests.TypeInitRace_DoesNotDeadlock_AcrossManyFreshProcessAttempts"] =
            "ResolvedIterations() reads SQLT_RACE_HARNESS_ITERATIONS, an iteration-count override. Unset, the "
            + "test runs its default 150 attempts and asserts; nothing is skipped or armed by it.",

        ["ShippedFileClientDenyCensusTests.No_shipped_file_carries_a_client_deny_term"] =
            "ShippedFiles() reads DOTNET_HOST_PATH only to choose which dotnet executable runs `msbuild -getItem`; unset, it "
            + "runs `dotnet` from PATH. The census runs and asserts either way; nothing is skipped or armed by it.",

        ["CodeHotspotsTreemapScriptTests.The_treemap_layout_script_passes_under_node"] =
            "FindOnPath() reads PATH only to locate node. node missing FAILS the test (\"node not found on PATH\"), never "
            + "skips it; nothing is armed by it (lane code-hotspots-treemap-overflows-the-stack-on-many-tiles, 2026-11-19).",

        ["QueryPlanV2LayoutScriptTests.The_plan_layout_script_passes_under_node"] =
            "CodeHotspotsTreemapScriptTests.FindOnPath() reads PATH only to locate node. node missing FAILS the test (\"node not "
            + "found on PATH\"), never skips it; nothing is armed by it (lane bundle-code-hotspots-and-plan-viewer, 2026-11-24).",

        ["MarkupEncodersScriptTests.The_markup_encoder_script_passes_under_node"] =
            "CodeHotspotsTreemapScriptTests.FindOnPath() reads PATH only to locate node. node missing FAILS the test (\"node not "
            + "found on PATH\"), never skips it; nothing is armed by it (lane bundle-code-hotspots-and-plan-viewer, 2026-11-24).",

        // UserSettingsPathSeamTests: WithVariable saves the settings-directory variable, sets the value the
        // test needs, runs the body and restores the saved value in a finally. The read is the SAVE half of a
        // save/restore around a seam the test drives; it decides nothing about whether the test runs.
        ["UserSettingsPathSeamTests.An_absent_variable_resolves_the_real_user_profile_path_exactly"] = SeamSaveRestore,
        ["UserSettingsPathSeamTests.An_absent_variable_still_refuses_the_real_profile_under_a_test_host"] = SeamSaveRestore,
        ["UserSettingsPathSeamTests.A_blank_variable_is_the_same_as_an_absent_one"] = SeamSaveRestore,
        ["UserSettingsPathSeamTests.A_named_directory_becomes_this_hosts_settings_file"] = SeamSaveRestore,
        ["UserSettingsPathSeamTests.Pointing_the_variable_at_the_real_profile_still_trips_the_guard"] = SeamSaveRestore,
        ["UserSettingsPathSeamTests.A_malformed_variable_falls_back_to_the_default"] = SeamSaveRestore,
        ["UserSettingsPathSeamTests.A_malformed_but_composable_variable_falls_back_to_the_default"] = SeamSaveRestore,
        ["UserSettingsPathSeamTests.A_variable_naming_an_existing_file_falls_back_to_the_default"] = SeamSaveRestore,
        ["UserSettingsPathSeamTests.A_directory_that_does_not_exist_yet_is_still_this_hosts_settings_file"] = SeamSaveRestore,
        ["UserSettingsPathSeamTests.Every_host_composition_root_binds_the_contained_settings_file"] = SeamSaveRestore,
        // HostRoleTests: the test saves the support-override variable (HostRole.OverrideVariable), sets each value
        // under test and restores the saved value in a finally. The read is the SAVE half of that save/restore; the
        // test runs and asserts whether or not the variable is set, so it arms nothing.
        ["HostRoleTests.TheSupportOverride_onlyEverForcesRun"] = SeamSaveRestore,

        // Portal/LiveHarnessArmingCensusTests (full profile only): the behavioural half of the arming rule.
        // These tests drive the arming predicate itself over variables no harness uses.
        ["LiveHarnessArmingCensusTests.An_unarmed_harness_carries_a_skip_reason_that_names_its_variable"] =
            "Reads a variable no process sets, to prove the premise that it is unset, then constructs "
            + "ArmedLiveFactAttribute over it. It measures the arming attribute; it is not armed by it.",
        ["LiveHarnessArmingCensusTests.An_armed_harness_carries_no_skip_at_all"] =
            "Constructs ArmedLiveFactAttribute and calls IsArmed over PATH and a probe variable it sets and "
            + "clears itself. It measures the arming predicate; it is not armed by it.",
        ["LiveHarnessArmingCensusTests.Only_the_exact_armed_value_arms_a_harness"] =
            "Calls ArmedLiveFactAttribute.IsArmed over a probe variable it sets to near-miss values and "
            + "clears. It measures the arming predicate; it is not armed by it.",
        ["LiveHarnessArmingCensusTests.The_outbox_live_smoke_is_declared_with_the_arming_attribute"] =
            "Calls ArmedLiveFactAttribute.IsArmed(\"SQLT_E2_LIVE_SMOKE\") to assert this is an ordinary, "
            + "unarmed run before it reads the compiled attribute. It asserts on the answer; it never returns quietly.",

        // Private/PerformanceReportScopeLiveHarness (full+private only). Both reach the static field OutDir
        // (PERFREPORT_LIVE_OUT) through CaptureAsync, AFTER their assertions: an absent OutDir means "write
        // no evidence copy", not "skip the test".
        ["PerformanceReportScopeLiveHarness.The_rendered_report_prints_an_absent_impact_as_words_and_never_as_a_blank"] =
            OptionalEvidenceDirectory,
        ["PerformanceReportScopeLiveHarness.The_rendered_report_names_the_ranking_read_it_lost"] =
            OptionalEvidenceDirectory,
    };

    private const string SeamSaveRestore =
        "WithVariable saves and restores the settings-directory variable around the seam under test; the "
        + "read arms nothing and the test asserts in every branch.";

    private const string OptionalEvidenceDirectory =
        "Reads the optional evidence directory PERFREPORT_LIVE_OUT through CaptureAsync after its assertions; "
        + "unset means no evidence copy is written, and the test has already asserted.";

    [Fact]
    public void Every_test_that_reaches_an_environment_read_is_declared_to_skip_when_unarmed()
    {
        var asm = typeof(LiveHarnessArmingIlCensusTests).Assembly;
        var census = ArmingCensus.Run(asm);

        var readers = census.Tests.Where(t => t.ReadsEnv).OrderBy(t => t.Key, StringComparer.Ordinal).ToList();
        foreach (var t in readers)
        {
            var verdict = t.Gate ?? (NonArmingEnvironmentReads.ContainsKey(t.Key) ? "REGISTERED" : "OFFENDER");
            _out.WriteLine($"{verdict,-40} {t.Key}  via {t.Witness}");
        }
        _out.WriteLine($"test methods walked: {census.Tests.Count}; reaching an environment read: {readers.Count}; "
                       + $"methods decoded: {census.MethodsDecoded}; static fields with an environment initializer: "
                       + string.Join(", ", census.EnvFields));

        // ── Haystack and specimen controls: a walk that sees nothing passes everything ──
        Assert.True(census.Tests.Count > 0, "The census found no test methods, so it is not reading this assembly.");
        AssertSpecimen(census, "IndexAnalysisLiveSmokeTests", "get_",
            "a read hoisted into a property getter (Target => Environment.GetEnvironmentVariable(..))");
        // The async-state-machine specimen must be compiled on BOTH profiles. It was RemediationSafetyLiveSmokeTests until
        // lane service-first-u5c (2026-10-09) removed that file from community; SeatRunGateLiveSmokeTests has the same
        // witness shape (test -> <..>d__N.MoveNext -> LiveFactAttribute.RequireArmed -> Environment.GetEnvironmentVariable).
        AssertSpecimen(census, "SeatRunGateLiveSmokeTests", "MoveNext",
            "a read made inside an async method's compiler-generated state machine");
        AssertSpecimen(census, "UserSettingsPathSeamTests", "WithVariable",
            "a read made by a helper the test hands a lambda to");

        // ── Compute every list and print it BEFORE any assertion, so one red run shows the whole picture ──
        var offenders = readers
            .Where(t => t.Gate == null && !NonArmingEnvironmentReads.ContainsKey(t.Key))
            .Select(t => $"  {t.Key}: reaches Environment.GetEnvironmentVariable via {t.Witness}")
            .ToList();
        var compiled = new HashSet<string>(census.OuterTypeNames, StringComparer.Ordinal);
        var stale = new List<string>();
        foreach (var key in NonArmingEnvironmentReads.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var cls = key.Substring(0, key.IndexOf('.'));
            if (!compiled.Contains(cls)) { _out.WriteLine($"REGISTER not compiled in this build: {key}"); continue; }
            if (readers.Any(t => t.Key == key && t.Gate == null)) _out.WriteLine("REGISTER used: " + key);
            else { stale.Add(key); _out.WriteLine("REGISTER STALE: " + key); }
        }
        foreach (var u in census.Unresolved) _out.WriteLine("UNRESOLVED " + u);
        foreach (var o in offenders) _out.WriteLine("OFFENDER " + o.Trim());

        // ── Unresolved tokens: an edge the walk could not follow is reported, never dropped ──
        Assert.True(census.Unresolved.Count == 0,
            "The census could not resolve these IL tokens inside methods the tests reach, so it cannot say what they "
            + "call or load. A green over a dropped edge would be a false green. Widening the resolver is a change to "
            + "a safety check: take it back to a brief.\n" + string.Join("\n", census.Unresolved));

        // ── The verdict ──
        Assert.True(offenders.Count == 0,
            "These tests can read an environment variable and are declared with a plain [Fact]/[Theory] and no Skip. "
            + "If the read ARMS the test (its absence means there is nothing to measure), an unarmed run reports it "
            + "PASSED for work it never did. For each one: declare [LiveFact(\"VAR\")] and call "
            + "LiveFactAttribute.RequireArmed(\"VAR\") first in the body; or, if the read does not arm anything, "
            + "register it in LiveHarnessArmingIlCensusTests.NonArmingEnvironmentReads with the reason.\n"
            + string.Join("\n", offenders));

        // ── Stale register entries: a claim that no longer describes anything ──
        Assert.True(stale.Count == 0,
            "These NonArmingEnvironmentReads entries name a class compiled in this build, but no unskipped test under "
            + "the key reads the environment any more (or the method is gone), so the reason recorded describes "
            + "nothing. Delete the entry, or find where the read moved.\n" + string.Join("\n", stale));
    }

    [Fact]
    public void The_skip_gate_recogniser_reads_the_constructor_IL()
    {
        // Recogniser specimens: the shared gate IS skip-computing; the base attributes are NOT.
        Assert.True(ArmingCensus.IsSkipComputing(typeof(LiveFactAttribute), out var u1),
            "LiveFactAttribute assigns Skip in its constructor; if the census does not see that, rule (a) is blind.");
        Assert.False(ArmingCensus.IsSkipComputing(typeof(FactAttribute), out var u2),
            "A plain [Fact] never skips on its own; recognising it as a gate would excuse every offender.");
        Assert.False(ArmingCensus.IsSkipComputing(typeof(TheoryAttribute), out var u3),
            "A plain [Theory] never skips on its own.");
        var unresolved = u1.Concat(u2).Concat(u3).ToList();
        Assert.True(unresolved.Count == 0, "Unresolved tokens in attribute constructors:\n" + string.Join("\n", unresolved));
    }

    private void AssertSpecimen(ArmingCensus.Result census, string cls, string hop, string what)
    {
        var hits = census.Tests.Where(t => t.OuterClass == cls && t.ReadsEnv).ToList();
        var shown = hits.FirstOrDefault(t => t.Witness.Contains(hop, StringComparison.Ordinal));
        _out.WriteLine($"SPECIMEN {cls}: {(shown != null ? "seen via " + shown.Witness : "NOT SEEN")}");
        Assert.True(shown != null,
            $"{cls} reaches an environment read through {what}, and the census did not see it (no witness path "
            + $"through '{hop}'). Its IL reading is broken, so its silence about offenders means nothing. "
            + $"Readers found in the class: {hits.Count}.");
    }

    /// <summary>The walk itself. Internal so the mutation controls can drive it; it asserts nothing.</summary>
    internal static class ArmingCensus
    {
        private const int EnvSink = 0;

        internal sealed record TestFinding(string Key, string OuterClass, bool ReadsEnv, string? Gate, string Witness);

        internal sealed record Result(
            List<TestFinding> Tests, List<string> Unresolved, List<string> OuterTypeNames, List<string> EnvFields, int MethodsDecoded);

        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                       | BindingFlags.Static | BindingFlags.DeclaredOnly;

        internal static Result Run(Assembly asm)
        {
            var mod = asm.ManifestModule;
            var types = I1ConfigStoreAnalyzer.TypesOf(asm);

            // Nodes are metadata tokens: MethodDef (0x06......) and FieldDef (0x04......) never collide.
            var names = new Dictionary<int, string>();
            var edges = new Dictionary<int, HashSet<int>>();          // from -> to ("from reaches to")
            var unresolvedAt = new Dictionary<int, List<string>>();     // node -> unresolved tokens inside it
            var cctorOf = new Dictionary<int, int>();                   // field node -> its type initializer node
            int decoded = 0;

            void Edge(int from, int to)
            {
                if (!edges.TryGetValue(from, out var set)) edges[from] = set = new HashSet<int>();
                set.Add(to);
            }
            void Unresolved(int node, string what)
            {
                if (!unresolvedAt.TryGetValue(node, out var list)) unresolvedAt[node] = list = new List<string>();
                list.Add(what);
            }

            var methods = new Dictionary<int, MethodBase>();
            foreach (var t in types)
            {
                foreach (var m in t.GetMethods(All).Cast<MethodBase>().Concat(t.GetConstructors(All)))
                    if (m.Module == mod) methods[m.MetadataToken] = m;
                if (t.TypeInitializer is { } ti && ti.Module == mod) methods[ti.MetadataToken] = ti;
            }

            foreach (var m in methods.Values)
            {
                int node = m.MetadataToken;
                names[node] = Name(m);

                // The compiler-generated state machine carries an async or iterator method's real body.
                if (m.GetCustomAttribute<StateMachineAttribute>(false) is { } sm)
                {
                    var moveNext = sm.StateMachineType.GetMethod("MoveNext", All);
                    if (moveNext == null) Unresolved(node, $"{Name(m)}: state machine {sm.StateMachineType.Name} has no MoveNext");
                    else Edge(node, moveNext.MetadataToken);
                }

                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il == null)
                {
                    bool bodiless = m.IsAbstract
                        || (m.MethodImplementationFlags & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)) != 0
                        || (m.Attributes & MethodAttributes.PinvokeImpl) != 0;
                    if (!bodiless) Unresolved(node, $"{Name(m)}: its IL body could not be read");
                    continue;
                }
                decoded++;

                var ins = I1ConfigStoreAnalyzer.Decode(il);
                // NOT m.IsConstructor: that is FALSE for a static constructor (MethodBase.IsConstructor excludes
                // the type initializer). Using it made every field segment invisible; the full+private run caught it.
                bool isCctor = m is ConstructorInfo && m.IsStatic;
                int segmentStart = 0;
                for (int i = 0; i < ins.Count; i++)
                {
                    var x = ins[i];
                    if (x.Op.OperandType == OperandType.InlineMethod)
                    {
                        var callee = I1ConfigStoreAnalyzer.Resolve(mod, x.Token, m);
                        if (callee == null) { Unresolved(node, $"{Name(m)} +0x{x.Offset:X4} {x.Op.Name} method token 0x{x.Token:X8}"); continue; }
                        if (IsEnvRead(callee)) Edge(node, EnvSink);
                        else if (callee.Module == mod) Edge(node, callee.MetadataToken);
                    }
                    else if (x.Op.OperandType == OperandType.InlineField)
                    {
                        var field = ResolveField(mod, x.Token, m);
                        if (field == null) { Unresolved(node, $"{Name(m)} +0x{x.Offset:X4} {x.Op.Name} field token 0x{x.Token:X8}"); continue; }
                        bool staticLoad = (x.Op == OpCodes.Ldsfld || x.Op == OpCodes.Ldsflda) && field.IsStatic && field.Module == mod;
                        if (staticLoad)
                        {
                            Edge(node, field.MetadataToken);
                            // The field's type initializer counts as reached, so a token it cannot resolve (or a
                            // body it cannot read) is reported instead of silently leaving the field with no edges.
                            if (field.DeclaringType?.TypeInitializer is { } fti && fti.Module == mod) cctorOf[field.MetadataToken] = fti.MetadataToken;
                        }

                        // A type initializer is cut into per-field segments: the instructions after the
                        // previous stsfld up to this one are what initialise THIS field, so loading an
                        // unrelated static field of the same class does not taint the test.
                        if (isCctor && x.Op == OpCodes.Stsfld && field.Module == mod)
                        {
                            int f = field.MetadataToken;
                            names[f] = field.DeclaringType?.Name + "." + field.Name + " (static field)";
                            cctorOf[f] = node;
                            for (int k = segmentStart; k < i; k++)
                            {
                                var y = ins[k];
                                if (y.Op.OperandType == OperandType.InlineMethod)
                                {
                                    var c = I1ConfigStoreAnalyzer.Resolve(mod, y.Token, m);
                                    if (c == null) continue;               // already recorded against the .cctor
                                    if (IsEnvRead(c)) Edge(f, EnvSink);
                                    else if (c.Module == mod) Edge(f, c.MetadataToken);
                                }
                                else if (y.Op.OperandType == OperandType.InlineField
                                         && (y.Op == OpCodes.Ldsfld || y.Op == OpCodes.Ldsflda))
                                {
                                    var g = ResolveField(mod, y.Token, m);
                                    if (g != null && g.IsStatic && g.Module == mod) Edge(f, g.MetadataToken);
                                }
                            }
                            segmentStart = i + 1;
                        }
                    }
                }
            }

            // Reverse reachability from the sink: next[n] is the hop through which n reaches the read.
            var reverse = new Dictionary<int, List<int>>();
            foreach (var (from, tos) in edges)
                foreach (var to in tos)
                {
                    if (!reverse.TryGetValue(to, out var l)) reverse[to] = l = new List<int>();
                    l.Add(from);
                }
            var next = new Dictionary<int, int> { [EnvSink] = EnvSink };
            var queue = new Queue<int>();
            queue.Enqueue(EnvSink);
            while (queue.Count > 0)
            {
                var n = queue.Dequeue();
                if (!reverse.TryGetValue(n, out var froms)) continue;
                foreach (var f in froms)
                    if (next.TryAdd(f, n)) queue.Enqueue(f);
            }

            string Witness(int start)
            {
                var hops = new List<string>();
                int cur = start;
                while (cur != EnvSink && hops.Count < 40)
                {
                    hops.Add(names.TryGetValue(cur, out var nm) ? nm : $"0x{cur:X8}");
                    cur = next[cur];
                }
                hops.Add("Environment.GetEnvironmentVariable");
                return string.Join(" -> ", hops);
            }

            var findings = new List<TestFinding>();
            var roots = new List<int>();
            foreach (var m in methods.Values.OfType<MethodInfo>())
            {
                var facts = m.GetCustomAttributesData()
                    .Where(a => typeof(FactAttribute).IsAssignableFrom(a.AttributeType)).ToList();
                if (facts.Count == 0) continue;

                var outer = m.DeclaringType!;
                while (outer.DeclaringType != null) outer = outer.DeclaringType;
                var key = outer.Name + "." + m.Name;

                // Reach: the method itself (and, through its edges, its state machine) plus the declaring
                // class's instance constructors, because xUnit constructs the class for every test.
                var reach = new List<int> { m.MetadataToken };
                reach.AddRange(m.DeclaringType!.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic
                                                                | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                                .Select(c => c.MetadataToken));
                roots.AddRange(reach);
                var hit = reach.FirstOrDefault(r => next.ContainsKey(r));
                bool reads = reach.Any(r => next.ContainsKey(r));

                string? gate = null;
                foreach (var a in facts)
                {
                    if (a.NamedArguments.Any(na => na.MemberName == nameof(FactAttribute.Skip)
                                                   && na.TypedValue.Value is string s && !string.IsNullOrWhiteSpace(s)))
                    { gate = $"[{a.AttributeType.Name}(Skip = const)]"; break; }
                    if (IsSkipComputing(a.AttributeType, out var attrUnresolved))
                    { gate = $"[{a.AttributeType.Name}] computes Skip"; break; }
                    foreach (var u in attrUnresolved) Unresolved(m.MetadataToken, u);
                }

                findings.Add(new TestFinding(key, outer.Name, reads, gate, reads ? Witness(hit) : ""));
            }

            // Forward reach from every test root: only tokens inside REACHED code can drop an edge that matters.
            var seen = new HashSet<int>();
            var stack = new Stack<int>(roots);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (n == EnvSink || !seen.Add(n)) continue;
                if (cctorOf.TryGetValue(n, out var cc)) stack.Push(cc);
                if (edges.TryGetValue(n, out var tos)) foreach (var t in tos) stack.Push(t);
            }
            var unresolved = unresolvedAt.Where(kv => seen.Contains(kv.Key))
                .SelectMany(kv => kv.Value).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();

            var envFields = names.Where(kv => (kv.Key >> 24) == 0x04 && next.ContainsKey(kv.Key))
                .Select(kv => kv.Value).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var outerNames = types.Where(t => t.DeclaringType == null).Select(t => t.Name).Distinct().ToList();
            return new Result(findings, unresolved, outerNames, envFields, decoded);
        }

        /// <summary>
        /// Rule (a): a Fact-family attribute OTHER than the two base types whose own constructor IL calls
        /// <c>FactAttribute.set_Skip</c> (call or callvirt: the xunit 2.5.3 setter is virtual).
        /// </summary>
        internal static bool IsSkipComputing(Type attribute, out List<string> unresolved)
        {
            unresolved = new List<string>();
            if (attribute == typeof(FactAttribute) || attribute == typeof(TheoryAttribute)) return false;
            if (!typeof(FactAttribute).IsAssignableFrom(attribute)) return false;
            foreach (var ctor in attribute.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic
                                                           | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var il = I1ConfigStoreAnalyzer.IlOf(ctor);
                if (il == null) { unresolved.Add($"{Name(ctor)}: its IL body could not be read"); continue; }
                foreach (var x in I1ConfigStoreAnalyzer.Decode(il))
                {
                    if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt) continue;
                    var callee = I1ConfigStoreAnalyzer.Resolve(ctor.Module, x.Token, ctor);
                    if (callee == null) { unresolved.Add($"{Name(ctor)} +0x{x.Offset:X4} {x.Op.Name} method token 0x{x.Token:X8}"); continue; }
                    if (callee.DeclaringType == typeof(FactAttribute) && callee.Name == "set_Skip") return true;
                }
            }
            return false;
        }

        private static bool IsEnvRead(MethodBase m) =>
            m.DeclaringType == typeof(Environment) && m.Name == nameof(Environment.GetEnvironmentVariable);

        /// <summary>
        /// <see cref="I1ConfigStoreAnalyzer.Resolve"/> resolves METHOD tokens only; a field token needs
        /// <see cref="Module.ResolveField(int, Type[], Type[])"/>. Same generic context rule. A null return is
        /// recorded by the caller as an unresolved token, never dropped.
        /// </summary>
        private static FieldInfo? ResolveField(Module mod, int token, MethodBase ctx)
        {
            try
            {
                Type[]? ta = null, ma = null;
                if (ctx.DeclaringType?.IsGenericType == true) ta = ctx.DeclaringType.GetGenericArguments();
                if (ctx.IsGenericMethodDefinition) ma = ctx.GetGenericArguments();
                return mod.ResolveField(token, ta, ma);
            }
            catch (Exception) { return null; }   // the caller records the token as UNRESOLVED and the test fails
        }

        private static string Name(MethodBase m) => (m.DeclaringType?.Name ?? "?") + "." + m.Name;
    }
}
