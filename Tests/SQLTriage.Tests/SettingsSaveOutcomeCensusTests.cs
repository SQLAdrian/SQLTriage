/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT (K7a, lane antigravity-waves-1-7-land): a save that failed is never shown as saved. Every page or
    /// component method that calls a product method which writes a file or a store, and THEN shows success (a
    /// success or info toast, a message that says "saved") or writes an audit row, reads the save's outcome first.
    /// The outcome is the existing <see cref="StoreWriteOutcome"/> (or a bool, or any value the save returns).
    ///
    /// <para><b>HOW THE SET IS FOUND: FROM THE IL, with no pinned count</b> (<see cref="U3IlGraph"/>; brief S3-07).
    /// A WRITER is a product method, outside Pages and Components, whose body (with its state machine and its
    /// lambdas) reaches a write sink within <see cref="WriterDepth"/> calls: <c>System.IO.File.Write*</c>,
    /// <c>AtomicFileMover</c>, <c>DurableFileReplace</c>, <c>ConfigFileHelper.Save</c>. The audit log's own types are
    /// a wall: writing an audit row is not a save. A SITE is a call of a writer in a page or component body whose
    /// result is not read: the writer returns void or a plain Task, or its value is dropped (the next instruction
    /// is <c>pop</c>). A site is RED when, later in the same body, the page calls
    /// <c>ToastService.ShowSuccess</c>/<c>ShowInfo</c>, calls an <c>AuditLogService.Log*</c> method, or loads a
    /// string that holds "saved". Rows in <see cref="Exempt"/> are keyed <c>page member -> writer</c> (never an
    /// ordinal), with the reason, for a writer that throws to the page's own catch.</para>
    ///
    /// <para><b>A DISCARDED OUTCOME (A1-G02).</b> A second fact needs no success message at all: a page or component
    /// body that calls a method whose return type is <see cref="StoreWriteOutcome"/> and DROPS the value (the next
    /// instruction is <c>pop</c>) is red (<see cref="DiscardedOutcomes"/>), because the page changed its own model,
    /// saved, and cannot know the save failed (Alerts.razor OnSeverityChanged, W6-02). A value that is stored,
    /// compared, returned or passed on is green. Rows in <see cref="ExemptDiscards"/> are keyed
    /// <c>page member -> callee</c>.</para>
    ///
    /// <para><b>WHAT IT CANNOT SEE, stated plainly.</b> "Later" is IL order inside ONE compiled body, not control
    /// flow: a save in one lambda and its toast in another are not paired, and a success message on a branch the
    /// save cannot reach still counts (the safe direction). A value that is stored and never tested counts as read.
    /// An awaited <c>Task&lt;T&gt;</c> counts as read. A writer reached only through an interface or a delegate
    /// has no body to follow. A writer deeper than <see cref="WriterDepth"/> calls from the sink is not a writer
    /// here. It reads Release IL (the shared build-configuration guard refuses anything else).</para>
    /// </summary>
    public sealed class SettingsSaveOutcomeCensusTests
    {
        /// <summary>How many calls a writer may be from the sink: setter, save, store helper, sink.</summary>
        private const int WriterDepth = 4;

        private readonly ITestOutputHelper _out;

        public SettingsSaveOutcomeCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>
        /// Page sites where the save's result is not read and success is still honest, keyed
        /// <c>page member -> writer</c>, with the reason (for example: the writer throws on failure and the page's
        /// catch shows it). A row the census no longer finds is stale.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, string> Exempt = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SQLTriage.Pages.Alerts.RunNow -> SQLTriage.Data.Services.AlertEvaluationService.EvaluateAllAsync"] =
                "RunNow runs one evaluation cycle and its toast says the evaluation completed, which is what happened; it claims no save, "
                + "and EvaluateAllAsync returns a plain Task, so there is no save outcome for the page to read",
        };

        /// <summary>
        /// A1-G02: page sites that drop a <see cref="StoreWriteOutcome"/> and are still honest, keyed
        /// <c>page member -> callee</c>, with the reason. A row the census no longer finds is stale. Its own table,
        /// not <see cref="Exempt"/>: the two facts find different sets, and a shared table would hold rows that are
        /// stale under one of them.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, string> ExemptDiscards = new Dictionary<string, string>(StringComparer.Ordinal);

        // ── THE CENSUS ───────────────────────────────────────────────────────────────────────────────

        private static readonly HashSet<string> AuditWall = new(StringComparer.Ordinal)
        {
            "SQLTriage.Data.AuditLogService",
            "SQLTriage.Data.AuditChainWitness",
        };

        private static bool IsPageType(Type? root)
        {
            var ns = root?.Namespace;
            if (ns == null) return false;
            return ns == "SQLTriage.Pages" || ns.StartsWith("SQLTriage.Pages.", StringComparison.Ordinal)
                || ns == "SQLTriage.Components" || ns.StartsWith("SQLTriage.Components.", StringComparison.Ordinal);
        }

        private static Type? RootOf(MethodBase m) => m.DeclaringType == null ? null : U3IlGraph.Root(m.DeclaringType);

        private static bool IsWriteSink(MethodBase m)
        {
            var type = m.DeclaringType?.FullName;
            if (type == "System.IO.File") return m.Name.StartsWith("Write", StringComparison.Ordinal);
            if (type == "SQLTriage.Data.AtomicFileMover" || type == "SQLTriage.Data.DurableFileReplace") return true;
            if (type == "SQLTriage.Data.ConfigFileHelper")
                return m.Name == "Save" || m.Name == "MoveOverTarget" || m.Name == "ReplaceOverTarget";
            return false;
        }

        private static MethodBase Normalize(MethodBase m) =>
            m is MethodInfo mi && mi.IsGenericMethod && !mi.IsGenericMethodDefinition ? mi.GetGenericMethodDefinition() : m;

        /// <summary>Every product method outside Pages, Components and the audit wall that reaches a write sink
        /// within <see cref="WriterDepth"/> calls. Level by level, so the depth is a real bound.</summary>
        internal static HashSet<MethodBase> Writers(U3IlGraph g)
        {
            var candidates = new List<MethodBase>();
            foreach (var t in g.Types)
                foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var root = RootOf(m);
                    if (root == null || IsPageType(root) || AuditWall.Contains(root.FullName ?? "")) continue;
                    if (IsWriteSink(m)) continue;   // the sinks themselves are not "saves": they throw to their caller
                    candidates.Add(m);
                }

            var writers = new HashSet<MethodBase>(candidates.Where(m => g.BodyCalls(m).Any(c => IsWriteSink(c.Callee))));
            for (var level = 1; level < WriterDepth; level++)
            {
                var next = candidates
                    .Where(m => !writers.Contains(m) && g.BodyCalls(m).Any(c => writers.Contains(Normalize(c.Callee))))
                    .ToList();
                if (next.Count == 0) break;
                writers.UnionWith(next);
            }
            return writers;
        }

        private static bool IsSuccessCall(MethodBase callee)
        {
            var type = callee.DeclaringType?.FullName;
            if (type == "SQLTriage.Data.ToastService") return callee.Name == "ShowSuccess" || callee.Name == "ShowInfo";
            if (type == "SQLTriage.Data.AuditLogService") return callee.Name.StartsWith("Log", StringComparison.Ordinal);
            return false;
        }

        /// <summary>True when the call's value reaches the code that follows: the writer returns a value (not void,
        /// not a plain Task) and the next instruction does not drop it.</summary>
        private static bool OutcomeIsRead(U3IlGraph.Call call, IReadOnlyDictionary<int, I1ConfigStoreAnalyzer.Instr> byOffset)
        {
            if (call.Callee is not MethodInfo mi) return false;
            var ret = mi.ReturnType;
            if (ret == typeof(void) || ret == typeof(Task) || ret == typeof(ValueTask)) return false;
            if (!byOffset.TryGetValue(call.Offset, out var ins)) return true;
            return !(byOffset.TryGetValue(ins.Next, out var next) && next.Op == OpCodes.Pop);
        }

        internal sealed record Site(string Key, string Marker, bool Read);

        /// <summary>Every call of a writer from a page or component body, with whether its outcome is read and, when
        /// it is not, the first success marker that follows it in the same body (empty when none does).</summary>
        internal static List<Site> FindSites(U3IlGraph g)
        {
            var writers = Writers(g);
            var sites = new List<Site>();

            foreach (var t in g.Types)
                foreach (var raw in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var owner = g.OwnerOf(raw);
                    if (!IsPageType(RootOf(owner))) continue;

                    var saves = g.CallsOf(raw).Where(c => writers.Contains(Normalize(c.Callee))).ToList();
                    if (saves.Count == 0) continue;

                    var il = I1ConfigStoreAnalyzer.IlOf(raw);
                    if (il == null) continue;
                    var instructions = I1ConfigStoreAnalyzer.Decode(il);
                    var byOffset = instructions.ToDictionary(i => i.Offset);

                    // Success markers of this body, in IL order.
                    var markers = new List<(int Offset, string What)>();
                    foreach (var c in g.CallsOf(raw))
                        if (IsSuccessCall(c.Callee))
                            markers.Add((c.Offset, c.Callee.DeclaringType!.Name + "." + c.Callee.Name));
                    foreach (var ins in instructions)
                    {
                        if (ins.Op != OpCodes.Ldstr) continue;
                        string? text;
                        try { text = raw.Module.ResolveString(ins.Token); }
                        catch (Exception) { text = null; /* a token that does not resolve is not a message */ }
                        if (text != null && text.IndexOf("saved", StringComparison.OrdinalIgnoreCase) >= 0)
                            markers.Add((ins.Offset, "\"" + (text.Length > 40 ? text.Substring(0, 40) + "..." : text) + "\""));
                    }
                    markers.Sort((a, b) => a.Offset.CompareTo(b.Offset));

                    foreach (var save in saves)
                    {
                        var key = U3IlGraph.Name(owner) + " -> " + U3IlGraph.Name(save.Callee);
                        if (OutcomeIsRead(save, byOffset))
                        {
                            sites.Add(new Site(key, "", true));
                            continue;
                        }
                        var after = markers.Where(m => m.Offset > save.Offset).Select(m => m.What).FirstOrDefault() ?? "";
                        sites.Add(new Site(key, after, false));
                    }
                }
            return sites;
        }

        /// <summary>
        /// A1-G02: the calls in ONE compiled body whose callee returns <see cref="StoreWriteOutcome"/>, each with
        /// whether the value is dropped (the instruction after the call is <c>pop</c>). Read from the body's own IL,
        /// so it works on any method, a specimen included.
        /// </summary>
        internal static List<(string Callee, bool Discarded)> OutcomeCalls(MethodBase body)
        {
            var found = new List<(string Callee, bool Discarded)>();
            var il = I1ConfigStoreAnalyzer.IlOf(body);
            if (il == null || il.Length == 0) return found;

            var instructions = I1ConfigStoreAnalyzer.Decode(il);
            var byOffset = instructions.ToDictionary(i => i.Offset);
            foreach (var ins in instructions)
            {
                if (ins.Op != OpCodes.Call && ins.Op != OpCodes.Callvirt) continue;
                if (I1ConfigStoreAnalyzer.Resolve(body.Module, ins.Token, body) is not MethodInfo callee) continue;
                if (callee.ReturnType != typeof(StoreWriteOutcome)) continue;
                found.Add((U3IlGraph.Name(callee), byOffset.TryGetValue(ins.Next, out var next) && next.Op == OpCodes.Pop));
            }
            return found;
        }

        /// <summary>The callees of <see cref="OutcomeCalls"/> whose value the body drops.</summary>
        internal static List<string> DiscardedOutcomes(MethodBase body) =>
            OutcomeCalls(body).Where(c => c.Discarded).Select(c => c.Callee).ToList();

        [Fact]
        public void No_page_method_discards_a_StoreWriteOutcome()
        {
            var product = typeof(UserSettingsService).Assembly;
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
                product, _out, "the instruction after each call that returns a StoreWriteOutcome (a dropped result is a pop)");

            var g = U3IlGraph.For(product);
            var read = 0;
            var dropped = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var t in g.Types)
                foreach (var raw in I1ConfigStoreAnalyzer.DeclaredMethods(t))
                {
                    var owner = g.OwnerOf(raw);
                    if (!IsPageType(RootOf(owner))) continue;
                    foreach (var (callee, discarded) in OutcomeCalls(raw))
                    {
                        if (discarded) dropped.Add(U3IlGraph.Name(owner) + " -> " + callee);
                        else read++;
                    }
                }
            foreach (var key in dropped) _out.WriteLine((ExemptDiscards.ContainsKey(key) ? "EXEMPT    " : "DISCARDED ") + key);
            _out.WriteLine($"page calls that return a StoreWriteOutcome: {read} read, {dropped.Count} site(s) dropped");

            // Liveness: a page that reads an outcome exists (Alerts.razor's threshold handlers), so "read" is a shape
            // the walk can see and an empty dropped set would mean something.
            Assert.True(read > 0, "liveness: no page or component body reads a StoreWriteOutcome; the walk sees no such call");

            var problems = new List<string>();
            problems.AddRange(dropped.Where(k => !ExemptDiscards.ContainsKey(k))
                .Select(k => $"OUTCOME DISCARDED: {k}. The page saves and throws the StoreWriteOutcome away, so a failed save looks "
                           + "like a saved one. Keep the previous value, read the outcome, and on a failure restore the value and "
                           + "show \"could not save\" (the pattern of Alerts.razor OnWarningThresholdChanged)."));
            // Round A3-6 (ruling A36C-8): the same excuse as Exempt below, through THE ONE RULE, community leg only.
            problems.AddRange(ExemptDiscards.Keys
                .Where(k => !dropped.Contains(k)
                    && !(BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(k.Substring(0, k.IndexOf(" -> ", StringComparison.Ordinal)), _out)))
                .OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => $"STALE ROW {k}: the census no longer finds this site dropping an outcome. Remove the row."));
            problems.AddRange(ExemptDiscards.Where(kv => kv.Value.Trim().Length < 20).Select(kv => $"ROW {kv.Key}: say why dropping the outcome is honest there"));

            Assert.True(problems.Count == 0, "Discarded save outcome census (K7a, A1-G02):\n" + string.Join("\n", problems));
        }

        [Fact]
        public void Every_page_method_that_saves_and_then_shows_success_reads_the_outcome_first()
        {
            var product = typeof(UserSettingsService).Assembly;
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
                product, _out, "the instruction after each save call (a dropped result is a pop) and the IL order of save and success");

            var g = U3IlGraph.For(product);
            var sites = FindSites(g);
            foreach (var s in sites.OrderBy(s => s.Key, StringComparer.Ordinal))
                _out.WriteLine($"{(s.Read ? "READ   " : s.Marker.Length > 0 ? "DROPPED" : "silent ")} {s.Key}{(s.Marker.Length > 0 ? "  then " + s.Marker : "")}");

            // Liveness: the walk knows the settings setter and the weight store as writers, and finds a page that
            // reads an outcome (so "read" is a shape it can see, not a vacuous empty set).
            var writers = Writers(g).Select(U3IlGraph.Name).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("SQLTriage.Data.UserSettingsService.SetUpdateProxyUrl", writers);
            Assert.Contains("SQLTriage.Data.Services.RemediationWeightStore.SetOverride", writers);
            Assert.Contains("SQLTriage.Data.Services.AlertDefinitionService.UpdateAlert", writers);
            // Round A3-4 (row A3-4-R3): the two one-field writers the alert pages save through since then.
            Assert.Contains("SQLTriage.Data.Services.AlertDefinitionService.UpdateAlertField", writers);
            Assert.Contains("SQLTriage.Data.Services.AlertDefinitionService.UpdateGlobalDefaultsField", writers);
            Assert.DoesNotContain(writers, w => w.StartsWith("SQLTriage.Data.AuditLogService.", StringComparison.Ordinal));
            Assert.Contains(sites, s => s.Read);

            var red = sites.Where(s => !s.Read && s.Marker.Length > 0).ToList();
            var redKeys = red.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);

            var problems = new List<string>();
            problems.AddRange(red.Where(s => !Exempt.ContainsKey(s.Key))
                .GroupBy(s => s.Key, StringComparer.Ordinal).OrderBy(grp => grp.Key, StringComparer.Ordinal)
                .Select(grp => $"SAVE NOT CHECKED: {grp.Key}, then {grp.First().Marker}. The page shows success (or audits) after a save "
                             + "whose result it never read. Read the StoreWriteOutcome (or the bool) and show \"could not save\" "
                             + "BEFORE the toast and the audit row; a writer that throws to the page's own catch gets a row in Exempt."));
            // Round A3-6 (ruling A36C-8): a row not found is excused ONLY on the community leg and only when THE ONE
            // RULE (CommunityCompiledOut) proves the community build compiles out the page member left of " -> "
            // (Pages/Alerts.razor, operations). It is still stale on full and full+private, and on community when the
            // page is kept, deleted or renamed.
            problems.AddRange(Exempt.Keys
                .Where(k => !redKeys.Contains(k))
                .Where(k => !(BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(k.Substring(0, k.IndexOf(" -> ", StringComparison.Ordinal)), _out)))
                .OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => $"STALE ROW {k}: the census no longer finds this site (it reads the outcome now, or it moved). Remove the row."));
            problems.AddRange(Exempt.Where(kv => kv.Value.Trim().Length < 20).Select(kv => $"ROW {kv.Key}: say why success is honest there"));

            Assert.True(problems.Count == 0, "Settings-save outcome census (K7a):\n" + string.Join("\n", problems));
        }
    }

    /// <summary>
    /// A1-G02 (lane antigravity-waves-1-7-land), the K7a census's arm for a DISCARDED outcome
    /// (<see cref="SettingsSaveOutcomeCensusTests.DiscardedOutcomes"/>), on specimen bodies in this assembly: one
    /// fact per brief row. The product sites are reported by
    /// <see cref="SettingsSaveOutcomeCensusTests.No_page_method_discards_a_StoreWriteOutcome"/>.
    /// </summary>
    [PinsNoProductNumber("pins no number: asserts a PRESENCE (a specimen body that drops a StoreWriteOutcome is found) and "
        + "EMPTINESSES (a body that reads it is not); the IL it decodes is of specimen methods in THIS test assembly, never the product's")]
    public sealed class DiscardedSaveOutcomeTests
    {
        private static class Specimens
        {
            private static int _saves;

            internal static StoreWriteOutcome Save() => ++_saves > 0 ? StoreWriteOutcome.WriteFailed : StoreWriteOutcome.Saved;

            internal static void Discards() { Save(); }

            internal static void DiscardsOnPurpose() { _ = Save(); }

            internal static string AssignsAndTests()
            {
                var outcome = Save();
                if (outcome == StoreWriteOutcome.WriteFailed) return "could not save";
                return "saved";
            }

            internal static StoreWriteOutcome HandsItOn() => Save();

            internal static void CallsNothingThatSaves() { _saves = 0; }
        }

        private static List<string> Discarded(string specimen) => SettingsSaveOutcomeCensusTests.DiscardedOutcomes(
            typeof(Specimens).GetMethod(specimen, BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("no specimen " + specimen));

        /// <summary>Row 1: a method that calls a method returning StoreWriteOutcome and discards the result -> RED.</summary>
        [Theory]
        [InlineData("Discards")]
        [InlineData("DiscardsOnPurpose")]
        public void A_body_that_drops_a_StoreWriteOutcome_is_found(string specimen)
        {
            // A presence and a set, no count (ProductCountGuardCensusTests: this class reads IL and pins no number).
            var dropped = Discarded(specimen);
            Assert.NotEmpty(dropped);
            Assert.All(dropped, callee => Assert.EndsWith(".Save", callee, StringComparison.Ordinal));
        }

        /// <summary>Row 2: assigns and tests it -> GREEN (and so is handing it to the caller, and calling nothing).</summary>
        [Theory]
        [InlineData("AssignsAndTests")]
        [InlineData("HandsItOn")]
        [InlineData("CallsNothingThatSaves")]
        public void A_body_that_reads_the_StoreWriteOutcome_is_not_found(string specimen)
        {
            Assert.Empty(Discarded(specimen));
        }
    }

    /// <summary>
    /// BEHAVIOUR of the K7a shared things (lane antigravity-waves-1-7-land): <c>SaveSettingsChecked</c>, the
    /// setters that return the outcome, <c>RemediationWeightStore.SetOverride</c>,
    /// <c>BPScriptService.UpdateScriptChecked</c> on a copy, and the audit script store. Each on files it makes under
    /// its own temp folder. New members are reached by reflection so this file builds on a tree that does not have
    /// them yet (there every test fails on "is not declared" or on a void return). The census of the page callers
    /// is <see cref="SettingsSaveOutcomeCensusTests"/>.
    /// </summary>
    public sealed class SettingsSaveOutcomeTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "sqlt-save-outcome-" + Guid.NewGuid().ToString("N"));

        public SettingsSaveOutcomeTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            try
            {
                if (!Directory.Exists(_root)) return;
                foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_root, recursive: true);
            }
            catch { /* test cleanup */ }
        }

        // ── BEHAVIOUR: the shared things (new members reached by reflection so the base builds) ─────────

        private string NewDir(string tag)
        {
            var dir = Path.Combine(_root, tag + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static MethodInfo Declared(Type type, string name)
        {
            var method = type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public);
            Assert.True(method != null, $"{type.Name}.{name} is not declared as a public instance method (K7a)");
            return method!;
        }

        /// <summary>K7a shape rows: file writable -> Saved; read-only file -> WriteFailed. RED on the base: there
        /// is no SaveSettingsChecked.</summary>
        [Fact]
        public void SaveSettingsChecked_says_Saved_when_the_file_was_written_and_WriteFailed_when_it_is_read_only()
        {
            var path = Path.Combine(NewDir("settings"), "user-settings.json");
            var svc = new UserSettingsService(path);
            var save = Declared(typeof(UserSettingsService), "SaveSettingsChecked");

            Assert.Equal(StoreWriteOutcome.Saved, save.Invoke(svc, null));
            Assert.True(File.Exists(path));

            var before = File.ReadAllText(path);
            File.SetAttributes(path, FileAttributes.ReadOnly);
            try
            {
                Assert.Equal(StoreWriteOutcome.WriteFailed, save.Invoke(svc, null));
                Assert.Equal(before, File.ReadAllText(path));

                // The void form still refuses nothing new and throws nothing: a caller that shows nothing is unchanged.
                svc.SaveSettings();
            }
            finally { File.SetAttributes(path, FileAttributes.Normal); }
        }

        /// <summary>K7a shape row: the store did not load -> refused, and the file is untouched.</summary>
        [Fact]
        public void SaveSettingsChecked_says_RefusedStoreUnreadable_when_the_settings_file_did_not_load()
        {
            var path = Path.Combine(NewDir("damaged"), "user-settings.json");
            File.WriteAllText(path, "{ this is not json");
            var svc = new UserSettingsService(path);
            var save = Declared(typeof(UserSettingsService), "SaveSettingsChecked");

            Assert.True(svc.IsStoreDamaged);
            Assert.Equal(StoreWriteOutcome.RefusedStoreUnreadable, save.Invoke(svc, null));
            Assert.Equal("{ this is not json", File.ReadAllText(path));
        }

        /// <summary>The setters whose page callers show success or audit return the outcome of THEIR OWN save (per
        /// call, never a shared last value). RED on the base: each returns void.</summary>
        [Theory]
        [InlineData("SetUpdateProxyUrl")]
        [InlineData("SetThresholdsEnabled")]
        [InlineData("SetThresholdCpuMs")]
        [InlineData("SetThresholdWaitTimeMs")]
        [InlineData("SetThresholdMemoryMb")]
        [InlineData("SetThresholdReadsKb")]
        [InlineData("SetThresholdWritesKb")]
        [InlineData("SetThresholdDurationMs")]
        [InlineData("SetSodPreferredBaselinePath")]
        [InlineData("SetMaxHeavyConcurrent")]
        [InlineData("SetMaxLightConcurrent")]
        [InlineData("SetAuditMaxConcurrentPerInstance")]
        [InlineData("SetFastAppLoad")]
        [InlineData("SetNoPantsMode")]
        [InlineData("SetNoPantsDisclaimerAccepted")]
        [InlineData("ResetToDefaults")]
        public void A_setter_whose_caller_shows_success_returns_the_outcome(string setter)
        {
            Assert.True(typeof(StoreWriteOutcome) == Declared(typeof(UserSettingsService), setter).ReturnType,
                $"UserSettingsService.{setter} must return StoreWriteOutcome: its page caller shows success or audits");
        }

        [Fact]
        public void SetUpdateProxyUrl_returns_WriteFailed_when_the_settings_file_is_read_only()
        {
            var path = Path.Combine(NewDir("proxy"), "user-settings.json");
            var svc = new UserSettingsService(path);
            svc.SaveSettings();
            var set = Declared(typeof(UserSettingsService), "SetUpdateProxyUrl");

            Assert.Equal(StoreWriteOutcome.Saved, set.Invoke(svc, new object?[] { "http://proxy.example:8080" }));

            File.SetAttributes(path, FileAttributes.ReadOnly);
            try
            {
                Assert.Equal(StoreWriteOutcome.WriteFailed, set.Invoke(svc, new object?[] { "http://other.example:8080" }));
            }
            finally { File.SetAttributes(path, FileAttributes.Normal); }
        }

        /// <summary>RemediationWeightStore.SetOverride returns the outcome, and a failed save puts the override in
        /// memory back to what is on disk. RED on the base: no path seam, and a void SetOverride.</summary>
        [Fact]
        public void RemediationWeightStore_SetOverride_returns_the_outcome_and_rolls_memory_back_on_a_failed_save()
        {
            var path = Path.Combine(NewDir("weights"), "sql-check-weights-override.json");
            var ctor = typeof(RemediationWeightStore).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
                new[] { typeof(ILogger<RemediationWeightStore>), typeof(string) }, null);
            Assert.True(ctor != null, "RemediationWeightStore has no (logger, overridePath) constructor: the test seam of K7a");
            var store = (RemediationWeightStore)ctor!.Invoke(new object?[] { NullLogger<RemediationWeightStore>.Instance, path });
            var set = Declared(typeof(RemediationWeightStore), "SetOverride");

            Assert.Equal(StoreWriteOutcome.Saved, set.Invoke(store, new object?[] { "CHK-1", 4.0 }));
            Assert.Equal(4.0, store.GetOverride("CHK-1"));
            Assert.Equal(StoreWriteOutcome.NothingToWrite, set.Invoke(store, new object?[] { " ", 1.0 }));

            File.SetAttributes(path, FileAttributes.ReadOnly);
            try
            {
                Assert.Equal(StoreWriteOutcome.WriteFailed, set.Invoke(store, new object?[] { "CHK-1", 9.0 }));
                Assert.Equal(4.0, store.GetOverride("CHK-1"));
                Assert.Equal(StoreWriteOutcome.WriteFailed, set.Invoke(store, new object?[] { "CHK-2", 1.0 }));
                Assert.Null(store.GetOverride("CHK-2"));
            }
            finally { File.SetAttributes(path, FileAttributes.Normal); }
        }

        /// <summary>K7a, W6-03: the service stores a COPY, an editor works on a copy, and a failed save leaves the
        /// live script unchanged. RED on the base: there is no UpdateScriptChecked.</summary>
        [Fact]
        public void BPScriptService_a_failed_update_leaves_the_live_script_unchanged()
        {
            var dir = NewDir("bp");
            var scriptsDir = Path.Combine(dir, "scripts");
            var cfgPath = Path.Combine(dir, "bp-scripts.json");
            var svc = new BPScriptService(NullLogger<BPScriptService>.Instance, scriptsDir, cfgPath);
            var update = Declared(typeof(BPScriptService), "UpdateScriptChecked");
            var forEdit = Declared(typeof(BPScriptService), "GetScriptForEdit");

            var script = new BPScript { Id = "s1", FileName = "one.sql", DisplayName = "One" };
            Assert.Equal(StoreWriteOutcome.Saved, update.Invoke(svc, new object?[] { script }));

            // The stored script is a copy: a later change to the caller's object does not reach the live list.
            script.DisplayName = "changed after the save";
            Assert.Equal("One", svc.GetConfig().Scripts.First(s => s.Id == "s1").DisplayName);

            // An editor's working copy is not the live object either.
            var editing = (BPScript?)forEdit.Invoke(svc, new object?[] { "s1" });
            Assert.NotNull(editing);
            Assert.NotSame(svc.GetConfig().Scripts.First(s => s.Id == "s1"), editing);
            editing!.DisplayName = "Edited";
            editing.Parameters.Add(new BPScriptParameter { Name = "@p1" });

            File.SetAttributes(cfgPath, FileAttributes.ReadOnly);
            try
            {
                Assert.Equal(StoreWriteOutcome.WriteFailed, update.Invoke(svc, new object?[] { editing }));
                var live = svc.GetConfig().Scripts.First(s => s.Id == "s1");
                Assert.Equal("One", live.DisplayName);
                Assert.Empty(live.Parameters);
                Assert.False(svc.UpdateScript(editing));
            }
            finally { File.SetAttributes(cfgPath, FileAttributes.Normal); }

            Assert.Equal(StoreWriteOutcome.Saved, update.Invoke(svc, new object?[] { editing }));
            Assert.Equal("Edited", svc.GetConfig().Scripts.First(s => s.Id == "s1").DisplayName);
            Assert.Null(forEdit.Invoke(svc, new object?[] { "no-such-id" }));
        }

        /// <summary>The audit script store and the bulk weight update return the outcome too. RED on the base: void.</summary>
        [Fact]
        public void The_other_store_saves_a_page_reports_on_return_the_outcome()
        {
            Assert.True(typeof(StoreWriteOutcome) == Declared(typeof(DiagnosticScriptRunner), "SaveScriptConfigurations").ReturnType,
                "DiagnosticScriptRunner.SaveScriptConfigurations must return StoreWriteOutcome");
            Assert.True(typeof(StoreWriteOutcome) == Declared(typeof(RemediationWeightStore), "SetOverrides").ReturnType,
                "RemediationWeightStore.SetOverrides must return StoreWriteOutcome");
        }
    }
}
