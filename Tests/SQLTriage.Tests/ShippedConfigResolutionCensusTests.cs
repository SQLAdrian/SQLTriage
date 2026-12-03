/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The census behind <see cref="ShippedConfig"/>. It exists because the defect it guards was a SET
    /// completed as an INSTANCE: on 2026-09-10 commit <c>3ba2a2b</c> moved the operator-editable configs
    /// from the payload's <c>config\</c> to <c>config.default\</c>, that lane repaired ONE of the seven
    /// test helpers that resolved such a file by hand (<c>ServiceCatalogHonestyTests.cs:49</c>), and the
    /// other six went blind. MEASURED at base <c>c216df6</c> from <c>base.trx</c>, and the scope word
    /// matters in both directions: in a FULL-SUITE run 24 tests threw <c>FileNotFoundException</c> before
    /// reaching an assertion — <c>AlertCumulativeRateTests</c> 15, <c>AlertBaselineFenceDirectionTests</c>
    /// 6, <c>AlertSeverityCollapseTests</c> 3 — while <c>WaitSignalRatioAlertTests</c> was 16 passed / 1
    /// failed, because another class had already seeded a <c>config\</c> for it. Run that class IN
    /// ISOLATION and 16 of its 17 throw instead. The failing SET depends on run order; that is the
    /// defect, and a count quoted without its run shape is not a fact.
    ///
    /// <para>Three invariants, each enumerated FROM THE PAYLOAD OR FROM THE CODE rather than from a
    /// hand-kept list, so that a list going stale cannot make the census read green.</para>
    /// </summary>
    public class ShippedConfigResolutionCensusTests
    {
        private readonly ITestOutputHelper _out;
        public ShippedConfigResolutionCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>The test sources, enumerated off disk from the repo root. Never a hand-kept list.</summary>
        private static IReadOnlyList<string> TestSourceFiles()
        {
            var root = Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests");
            Directory.Exists(root).Should().BeTrue(
                "the census scans the test sources; without them it would pass over nothing");

            return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Where(p => !p.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar,
                                        StringComparison.OrdinalIgnoreCase)
                         && !p.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar,
                                        StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // ── (a) COMPLETENESS. Every file the payload ships as a default must be resolvable ──────────

        /// <summary>
        /// INVARIANT: every file this build places in <c>config.default\</c> is findable through the one
        /// resolver. The enumeration is the PAYLOAD's own directory listing — a consumer-derived oracle,
        /// not a parity check between two hand-kept lists, which is the pairing the house rule requires.
        /// </summary>
        [Fact]
        public void Every_file_the_payload_ships_as_a_default_resolves_through_the_one_resolver()
        {
            var shipped = ShippedConfig.EnumerateShippedDefaults();

            shipped.Should().NotBeEmpty(
                "this build must place the operator-editable defaults in "
                + ShippedConfig.DefaultsFolderName + "\\ beside the test assembly; an empty folder means "
                + "the census is scanning nothing and would pass over any defect at all");

            _out.WriteLine($"{ShippedConfig.DefaultsFolderName}\\ ships {shipped.Count} file(s): "
                           + string.Join(", ", shipped));

            // ⚠ HONEST LIMIT: this assertion is near-vacuous BY CONSTRUCTION and is not the guard here.
            // EnumerateShippedDefaults() lists config.default\ and TryPath() probes config.default\ FIRST,
            // so every name returned resolves unless the two calls race. The LIVE guard in this test is the
            // NotBeEmpty below it, which was mutation-proved RED on 2026-09-11 by hiding the payload folder.
            var unresolved = shipped.Where(n => ShippedConfig.TryPath(n) is null).ToList();
            unresolved.Should().BeEmpty(
                "a file the payload ships must be reachable by the resolver every test uses");
        }

        // ── (b) ONE RESOLVER, NOT SEVEN. No test may hand-roll a lookup that the split would blind ──

        /// <summary>
        /// INVARIANT: no test source resolves a file that ships in <c>config.default\</c> by naming a
        /// RUNTIME config folder itself. The runtime folder is created by
        /// <c>ConfigDefaultsSeeder</c> from <c>Program.Main</c>, which no test process runs, so such a
        /// lookup finds the file only in a tree whose <c>bin\</c> still holds a pre-split leftover.
        ///
        /// <para>Both offending shapes are checked, because the six twins used one and the seventh
        /// used the other: the hand-rolled two-folder array
        /// (<c>new[] { "config", "Config" }</c>) and a direct
        /// <c>Path.Combine(baseDir, "Config", "&lt;shipped file&gt;")</c>. The file names are read off
        /// the payload, so the census widens by itself when a new config joins the split.</para>
        /// </summary>
        [Fact]
        public void No_test_resolves_a_shipped_default_by_naming_a_runtime_config_folder_itself()
        {
            var shippedNames = ShippedConfig.EnumerateShippedDefaults();
            shippedNames.Should().NotBeEmpty("an empty payload listing would make this census vacuous");

            var sources = TestSourceFiles();
            sources.Count.Should().BeGreaterThan(50,
                "the whole test tree must be in scope; a near-empty enumeration is a broken census");

            var offences = new List<string>();

            foreach (var file in sources)
            {
                var name = Path.GetFileName(file);
                if (string.Equals(name, nameof(ShippedConfig) + ".cs", StringComparison.OrdinalIgnoreCase))
                    continue;   // the one resolver is allowed to name the folders; that is its job
                if (string.Equals(name, "ConfigDefaultsSeedingTests.cs", StringComparison.OrdinalIgnoreCase))
                    continue;   // it tests the seeder itself, so the folder names ARE its subject

                // HONEST LIMIT, PROVED 2026-09-11: this is a SINGLE-LINE string scan, so it is BLIND to
                // the same lookup wrapped across lines - a Path.Combine( / baseDir, / "config", ... ) or a
                // new[] / { "config", "Config" } planted deliberately kept all five censuses GREEN. A count
                // measures the pattern, not the code. What actually prevents recurrence is the shared
                // ShippedConfig resolver that all eight call sites use; this census is a tripwire for the
                // easy case, NOT the guarantee. Deriving it from a syntax tree would close the hole.
                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];

                    // A comment is not a lookup. Prose in this very file describes both offending
                    // shapes verbatim, and without this the census reports itself.
                    var trimmed = line.TrimStart();
                    if (trimmed.StartsWith("//", StringComparison.Ordinal)
                        || trimmed.StartsWith("*", StringComparison.Ordinal)) continue;

                    // Shape 1 — the hand-rolled probe array the six twins each carried a copy of.
                    if ((line.Contains("new[]", StringComparison.Ordinal)
                         || line.Contains("new string[]", StringComparison.Ordinal))
                        && line.Contains("\"config\"", StringComparison.Ordinal)
                        && line.Contains("\"Config\"", StringComparison.Ordinal))
                    {
                        offences.Add($"{name}:{i + 1}: hand-rolled runtime-folder probe — {line.Trim()}");
                        continue;
                    }

                    // Shape 2 — a direct Combine naming a runtime folder AND a file that ships as a
                    // default, anchored on the BUILD OUTPUT. A Combine anchored on the repo root is the
                    // correct way to read the authored file and is deliberately NOT an offence: the
                    // defect is reading the runtime folder, not naming it.
                    if (!line.Contains("Path.Combine", StringComparison.Ordinal)) continue;
                    if (line.Contains("RepoRoot", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!line.Contains("\"config\"", StringComparison.Ordinal)
                        && !line.Contains("\"Config\"", StringComparison.Ordinal)) continue;

                    var anchoredOnOutput =
                        line.Contains("BaseDirectory", StringComparison.Ordinal)
                        || line.Contains("baseDir", StringComparison.Ordinal)
                        // A walk UP from the base directory reaches bin\ before the repo, so the first
                        // hit is a build-output copy. ConfigStoreWriteGuardTests carried this shape.
                        || line.Contains("dir.FullName", StringComparison.Ordinal);
                    if (!anchoredOnOutput) continue;

                    var hit = shippedNames.FirstOrDefault(
                        n => line.Contains("\"" + n + "\"", StringComparison.OrdinalIgnoreCase));
                    if (hit != null)
                        offences.Add($"{name}:{i + 1}: resolves shipped default '{hit}' from the build "
                                     + $"output's runtime folder — {line.Trim()}");
                }
            }

            offences.Should().BeEmpty(
                "these must call " + nameof(ShippedConfig) + ".Path/ReadAllText instead. The runtime "
                + "config\\ folder does not exist in a test process — ConfigDefaultsSeeder creates it "
                + "from Program.Main — so a lookup that names it resolves only against a stale bin\\, "
                + "which is how these lookups resolved at all before 2026-09-10 and why they throw\n"
                + "now. A stale bin\\ is also why such a lookup can READ GREEN on a box that built\n"
                + "earlier. Counts here depend on run order - quote the run shape with the number.\n"
                + "Offences:\n"
                + string.Join("\n", offences));
        }

        // ── (e) THE PROBE ORDER IS THE WHOLE FIX. config.default\ is the payload; config\ is mutable ──
        //
        // On 2026-09-11 (PROVED then) ScriptConfigurationMigratorTests' loader test resolved through
        // ShippedConfig and wrote config.default\script-configurations.json in the build output. Since
        // 2026-09-22 (lane flaky-scriptconfig-migrator-test) it no longer does. It writes the LOADER'S
        // runtime path instead, which it gets from the loader's seam
        // (DiagnosticScriptRunner.ConfigPathCandidates), never by naming the folder. It restores that
        // path exactly in a finally (the same bytes, or absent if it was absent), and it no longer
        // touches config.default\. Writing config.default\ had been a bug, not just a blast radius: the
        // loader never reads that folder, so that test was red on a fresh bin and vacuous on a seeded one.
        // ⚠ So the failure text of the census above is not a safe instruction for a test that must write
        // the loader's input. ShippedConfig.Path is the wrong file for that; the loader's seam is the
        // right one.

        /// <summary>
        /// INVARIANT: a shipped default resolves out of <c>config.default\</c>, never out of the
        /// runtime <c>config\</c> — whenever this build ships a defaults folder at all.
        ///
        /// <para><b>This is the single property that makes the resolver correct, and it is here so that
        /// a later "tidy-up" reordering the probe list goes red with the reason attached.</b> The
        /// runtime <c>config\</c> beside a test assembly is NOT a read-only copy of the payload. It is
        /// written DURING the suite: <c>DashboardConfigService</c>'s disk-backed constructor resolves
        /// <c>&lt;baseDir&gt;\Config\dashboard-config.json</c>, and its <c>Load()</c> calls
        /// <c>Save()</c> when that file is absent — so the two tests that construct it
        /// (<c>CachedStatHonestyTests.cs:253</c>, <c>NoServerIdleTests.cs:116</c>) write
        /// <c>DefaultConfigGenerator</c>'s ~42-panel default over the path every other test reads.
        /// MEASURED 2026-09-11 in this build output: 100,274 bytes where the shipped file is 481,763.</para>
        ///
        /// <para>That is precisely why the brief for this lane named TWO failures with two unrelated
        /// messages. QUOTED FROM <c>base.trx</c> at <c>c216df6</c>, not paraphrased:
        /// <c>livewaits.signal_pct not found in dashboard-config.json</c>, and
        /// <c>the CREATE INDEX display panel must cache (the guard blanks string literals and does not
        /// block CREATE INDEX)</c>. Note what the second one is NOT: the <c>dropped N shipped quer(ies)</c>
        /// assertion above it PASSED, because the 42-panel stub is internally consistent and every panel
        /// it does contain caches. The failure landed on the named regression anchor instead — the panel
        /// was not dropped by a gate, it was absent from the file being read. A reader who quotes the
        /// drop-count message here is describing a failure this tree never produced. Before <c>3ba2a2b</c> the payload put the real file in <c>config\</c>,
        /// so <c>File.Exists</c> was true, <c>Save()</c> never fired and the collision was dormant.</para>
        ///
        /// <para>The readers are fixed by reading the artefact that ships. The WRITERS are untouched and
        /// out of this lane's scope — giving them a path seam changes a product constructor — so the
        /// build output will keep being mutated, and this census is what keeps that from mattering.</para>
        /// </summary>
        [Fact]
        public void A_shipped_default_resolves_out_of_the_payload_folder_not_the_mutable_runtime_folder()
        {
            var shipped = ShippedConfig.EnumerateShippedDefaults();
            shipped.Should().NotBeEmpty("an empty payload listing would make this census vacuous");

            var expectedFolder = Path.Combine(AppContext.BaseDirectory, ShippedConfig.DefaultsFolderName);
            var wrong = shipped
                .Select(n => new { n, resolved = ShippedConfig.TryPath(n) })
                .Where(x => x.resolved is null
                            || !string.Equals(Path.GetDirectoryName(x.resolved),
                                              expectedFolder.TrimEnd(Path.DirectorySeparatorChar),
                                              StringComparison.OrdinalIgnoreCase))
                .Select(x => $"{x.n} -> {x.resolved ?? "(unresolved)"}")
                .ToList();

            wrong.Should().BeEmpty(
                "the runtime config\\ folder is written by the suite itself while the suite runs, so a "
                + "resolver that prefers it reads whatever the last writer left. Probe "
                + ShippedConfig.DefaultsFolderName + "\\ first.\n" + string.Join("\n", wrong));
        }

        // ── (d) THE PAYLOAD IS THE REPO FILE. What ships is what a repo-reading guard asserts about ─

        /// <summary>
        /// INVARIANT: every file the payload places in <c>config.default\</c> is byte-identical to its
        /// source in the repo's <c>Config\</c>.
        ///
        /// <para>This is the half that makes a repo-reading guard mean something about the customer.
        /// <c>ExecSurfaceGuardTests.LoadPath_FullShippedConfig_CachesEveryShippedQuery_NoneDroppedByTheGate</c>
        /// asserts that the gate drops no SHIPPED query, but it reads the REPO file; without this pin,
        /// a <c>Content Update</c> retargeted at the wrong source, or a payload transform, would leave
        /// that test green while the file a customer receives said something else. Measured 2026-09-11:
        /// all seven files matched. Every name here has a <c>Config\</c> source by construction — the
        /// payload folder is produced by <c>TargetPath</c> rewrites in SQLTriage.csproj — so a file with
        /// NO repo source is itself the failure, not a skip.</para>
        /// </summary>
        [Fact]
        public void Every_shipped_default_is_byte_identical_to_its_repo_source()
        {
            var shipped = ShippedConfig.EnumerateShippedDefaults();
            shipped.Should().NotBeEmpty("an empty payload listing would make this census vacuous");

            var repoConfig = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config");
            var mismatches = new List<string>();

            foreach (var fileName in shipped)
            {
                var payload = ShippedConfig.TryPath(fileName);
                var source = Path.Combine(repoConfig, fileName);

                if (payload is null) { mismatches.Add($"{fileName}: not resolvable at all"); continue; }
                if (!File.Exists(source)) { mismatches.Add($"{fileName}: no repo source at {source}"); continue; }

                var a = File.ReadAllBytes(payload);
                var b = File.ReadAllBytes(source);
                if (!a.AsSpan().SequenceEqual(b))
                    mismatches.Add($"{fileName}: payload {a.Length} bytes != repo source {b.Length} bytes");
            }

            _out.WriteLine($"compared {shipped.Count} shipped default(s) against Config\\");
            mismatches.Should().BeEmpty(
                "a guard that reads the repo file only speaks about the customer while the payload "
                + "carries those same bytes.\n" + string.Join("\n", mismatches));
        }

        // ── (c) A REPO READ MUST ANCHOR ON THE REPO ROOT, never on the first hit walking up ─────────

        /// <summary>
        /// INVARIANT: a helper that reads a REPO SOURCE file anchors on the folder holding
        /// <c>SQLTriage.sln</c>. It must never return the first hit while walking UP from the test
        /// assembly, because <c>bin\&lt;cfg&gt;\&lt;tfm&gt;\&lt;rid&gt;\</c> sits between the assembly
        /// and the repo root and can hold a stale copy of the very file under guard.
        ///
        /// <para>PROVED 2026-09-11: planting a mutated <c>dashboard-config.json</c> in the test output
        /// made <c>ExecSurfaceGuardTests.ReadRepoFile("Config/dashboard-config.json")</c> read THAT
        /// file — the test failed naming the panel that had been mutated in the output copy, while the
        /// repo file it claims to read was untouched. Two of the eight <c>ReadRepoFile</c> helpers in
        /// this suite had that shape; six already anchored correctly.</para>
        ///
        /// <para>ENUMERATION, widened 2026-09-22 (sweep 2, items C9 and C8): by SHAPE, read from the IL
        /// of this compiled test assembly, not by helper NAME. Until then the census matched the text
        /// <c>string ReadRepoFile(</c>, so three helpers with the identical first-hit walk named
        /// <c>FindRepoFile</c> (SqlSafetyTests, AuditChainRestartAndKeyCustodyTests,
        /// AuditLogViewerGateTests) were invisible to it, and so were the other walks under other names.
        /// A SITE is every method whose IL steps UP a directory chain inside a loop
        /// (<c>DirectoryInfo.Parent</c>, <c>Directory.GetParent</c> or <c>Path.GetDirectoryName</c>)
        /// and that starts from the test binary (<c>AppContext</c>/<c>AppDomain</c> BaseDirectory or
        /// <c>Assembly.Location</c>). A site is ANCHORED when it loads the literal <c>SQLTriage.sln</c>
        /// (or <c>SQLTriage.csproj</c>, which sits beside it and which no build output carries) AND the
        /// FIRST disk probe inside its walk loop is <c>File.Exists(Path.Combine(dir, "SQLTriage.sln"))</c>,
        /// read as adjacent IL (ldstr, Path.Combine, the probe). A loop whose first probe looks for
        /// anything else can return a bin\ copy before it ever tests the anchor (the 2026-09-11 mutation
        /// shape: walk for the target, fall back to the anchor). A probe AFTER the anchor probe is fine when the anchor result alone decides the walk:
        /// DashboardCounterArithmeticTests.ConfigPath finds the sln first and only then looks for its file.
        /// Every other site is an offence unless <see cref="NotRepoSourceWalks"/> names it with a reason,
        /// and an entry there with no unanchored walk behind it is an offence too.</para>
        ///
        /// <para>WHAT IT CANNOT SEE: a walk that ORs the anchor probe with a target probe in one condition
        /// (<c>File.Exists(anchor) || File.Exists(target)</c>): the anchor is probed first in offset order, yet the
        /// walk can return a bin\ copy of the target (the WP1 gate's mutation, 2026-09-22, read ANCHORED and stayed
        /// green). Also a walk with no loop (a fixed <c>.Parent.Parent</c> chain), a walk by
        /// recursion, a <c>while</c> loop that probes the target in its CONDITION and the anchor in its
        /// body (the compiler lays the condition out after the body, so offset order is not execution
        /// order there), and a walk whose start is handed in by a caller (the method that loops never reads
        /// BaseDirectory itself). The last are printed as OTHER-ROOT so a reader can inspect them; they
        /// are not asserted on. The decoder is <see cref="I1ConfigStoreAnalyzer"/>'s, shared, not a copy.</para>
        /// </summary>
        [Fact]
        public void Every_ReadRepoFile_helper_anchors_on_the_repo_root()
        {
            var asm = typeof(ShippedConfigResolutionCensusTests).Assembly;
            var sites = WalkSites(asm);

            foreach (var s in sites.OrderBy(s => s.Key, StringComparer.Ordinal))
            {
                var verdict = !s.FromTestBinary ? "OTHER-ROOT"
                            : s.Anchored ? "ANCHORED"
                            : NotRepoSourceWalks.ContainsKey(s.Key) ? "REGISTERED"
                            : "OFFENCE";
                _out.WriteLine($"{verdict,-10} {s.Key}  anchorLiteral={s.LoadsAnchor} anchorProbedFirst={s.AnchorProbedFirst} probesInWalkLoop={s.ProbesInWalkLoop}");
            }
            _out.WriteLine($"walk-up sites censused: {sites.Count} ({sites.Count(s => s.FromTestBinary)} from the test binary, "
                           + $"{sites.Count(s => s.FromTestBinary && s.Anchored)} anchored)");

            // The haystack before the needle: the decoder must see walks at all, and must see the two shared
            // anchors AS anchored. Without these specimens a decoder that read nothing would report no offence.
            sites.Should().NotBeEmpty("the census must find the walks it guards; finding none would pass over everything");
            foreach (var specimen in new[] { "RawPassedScan.RepoRoot", "FrkContractTests.RepoRoot" })
                sites.Should().Contain(s => s.Key == specimen && s.FromTestBinary && s.Anchored,
                    $"{specimen} is the specimen of an anchored walk; if the census does not classify it so, its IL reading is broken");

            var offences = sites
                .Where(s => s.FromTestBinary && !s.Anchored && !NotRepoSourceWalks.ContainsKey(s.Key))
                .Select(s => $"{s.Key}: walks up from the test binary; anchor literal {(s.LoadsAnchor ? "present" : "ABSENT")}, "
                             + $"first probe in the walk loop {(s.AnchorProbedFirst ? "is" : "is NOT")} the anchor, "
                             + $"{s.ProbesInWalkLoop} disk probe(s) inside the loop")
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();

            var compiled = new HashSet<string>(I1ConfigStoreAnalyzer.TypesOf(asm).Select(t => t.Name), StringComparer.Ordinal);
            var stale = NotRepoSourceWalks.Keys
                .Where(k => compiled.Contains(k.Split('.')[0]))
                .Where(k => !sites.Any(s => s.Key == k && s.FromTestBinary && !s.Anchored))
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();

            offences.Should().BeEmpty(
                "each method below walks UP from the test binary and is not anchored on SQLTriage.sln. Check, "
                + "per method: which file it reads; whether a copy of that file under bin\\ can be reached before "
                + "the repo root; and whether RawPassedScan.RepoRoot() already gives it the anchor it needs.\n"
                + string.Join("\n", offences));
            stale.Should().BeEmpty(
                "these NotRepoSourceWalks entries name a compiled class, but no unanchored walk answers to the key, "
                + "so the reason recorded for it describes nothing. Check whether the method was renamed, anchored "
                + "or deleted.\n" + string.Join("\n", stale));
        }

        /// <summary>
        /// Walks up from the test binary that are NOT reads of a repo source file, each with its reason.
        /// Keyed <c>Class.Method</c> (the outermost declaring class; a lambda, local function or state
        /// machine counts as the method that declares it). A key whose class is not compiled into this
        /// build (Portal\ in community) is not asserted on.
        /// </summary>
        private static readonly Dictionary<string, string> NotRepoSourceWalks = new(StringComparer.Ordinal)
        {
            ["AppUserStateTypeInitRaceHarnessTests.FindHarnessExe"] =
                "Locates the BUILT race-harness executable under Tests/RaceHarness/bin on purpose: the thing it "
                + "wants is a build output, not a source file, and it throws when it finds none.",
            ["SqlSafetyValidatorClassifyTests.FindScriptsDir"] =
                "Prefers the vendored scripts COPIED beside the test binary on purpose (the bytes the product "
                + "ships), and walks up to the repo's scripts/ only when that copy is absent.",
        };

        internal sealed record WalkSite(string Key, bool FromTestBinary, bool LoadsAnchor, bool AnchorProbedFirst, int ProbesInWalkLoop)
        {
            public bool Anchored => AnchorProbedFirst;
        }

        /// <summary>Every method in <paramref name="asm"/> whose IL steps up a directory chain inside a loop.
        /// Several methods can share a key (a helper and its lambda); an unanchored one wins.</summary>
        internal static List<WalkSite> WalkSites(Assembly asm)
        {
            var byKey = new Dictionary<string, WalkSite>(StringComparer.Ordinal);
            foreach (var type in I1ConfigStoreAnalyzer.TypesOf(asm))
            foreach (var method in I1ConfigStoreAnalyzer.DeclaredMethods(type))
            {
                var il = I1ConfigStoreAnalyzer.IlOf(method);
                if (il is null || il.Length == 0) continue;
                var code = I1ConfigStoreAnalyzer.Decode(il);

                // A loop is a backward branch: [target, branch].
                var loops = code.SelectMany(i => i.Targets.Where(t => t <= i.Offset).Select(t => (Start: t, End: i.Offset))).ToList();
                if (loops.Count == 0) continue;

                bool fromBinary = false, anchor = false;
                var steps = new List<int>();
                var probes = new List<int>();
                var anchors = new HashSet<int>();
                var combines = new HashSet<int>();
                foreach (var i in code)
                {
                    if (i.Op.OperandType == OperandType.InlineString)
                    {
                        string s;
                        try { s = method.Module.ResolveString(i.Token); } catch { continue; }
                        if (s.Contains("SQLTriage.sln", StringComparison.OrdinalIgnoreCase)
                            || s.Equals("SQLTriage.csproj", StringComparison.OrdinalIgnoreCase))
                        {
                            anchor = true;
                            anchors.Add(i.Offset);
                        }
                        continue;
                    }
                    if (i.Op.OperandType != OperandType.InlineMethod) continue;
                    var callee = I1ConfigStoreAnalyzer.Resolve(method.Module, i.Token, method);
                    var owner = callee?.DeclaringType?.FullName;
                    if (owner is null) continue;
                    var name = callee!.Name;

                    if (((owner == "System.AppContext" || owner == "System.AppDomain") && name == "get_BaseDirectory")
                        || (owner == "System.Reflection.Assembly" && name == "get_Location"))
                        fromBinary = true;
                    else if ((owner == "System.IO.DirectoryInfo" && name == "get_Parent")
                             || (owner == "System.IO.Directory" && name == "GetParent")
                             || (owner == "System.IO.Path" && name == "GetDirectoryName"))
                        steps.Add(i.Offset);
                    else if (owner == "System.IO.Path" && name == "Combine")
                        combines.Add(i.Offset);
                    else if (((owner == "System.IO.File" || owner == "System.IO.Directory") && name == "Exists")
                             || (owner.StartsWith("System.IO.", StringComparison.Ordinal) && name == "get_Exists"))
                        probes.Add(i.Offset);
                }

                var walkLoops = loops.Where(l => steps.Any(o => o >= l.Start && o <= l.End)).ToList();
                if (walkLoops.Count == 0) continue;
                var inLoop = probes.Where(o => walkLoops.Any(l => o >= l.Start && o <= l.End)).OrderBy(o => o).ToList();
                var first = inLoop.Count == 0 ? -1 : code.FindIndex(x => x.Offset == inLoop[0]);
                var anchorFirst = first >= 2 && combines.Contains(code[first - 1].Offset) && anchors.Contains(code[first - 2].Offset);

                var site = new WalkSite(WalkKey(method), fromBinary, anchor, anchorFirst, inLoop.Count);
                if (!byKey.TryGetValue(site.Key, out var prior)
                    || (prior.Anchored || !prior.FromTestBinary) && site.FromTestBinary)
                    byKey[site.Key] = site;
            }
            return byKey.Values.ToList();
        }

        /// <summary><c>Class.Method</c> for the outermost declaring class; compiler-generated names
        /// (<c>&lt;M&gt;b__0</c>, <c>&lt;M&gt;g__Local|0_0</c>, a <c>&lt;M&gt;d__3</c> state machine) fold to <c>M</c>.</summary>
        private static string WalkKey(MethodBase m)
        {
            static string? Declared(string n) => n.StartsWith("<", StringComparison.Ordinal) && n.IndexOf('>') > 1
                ? n.Substring(1, n.IndexOf('>') - 1) : null;

            var owner = Declared(m.Name);
            var t = m.DeclaringType!;
            while (t.DeclaringType != null)
            {
                owner ??= Declared(t.Name);
                t = t.DeclaringType;
            }
            return t.Name + "." + (owner ?? m.Name);
        }
    }
}
