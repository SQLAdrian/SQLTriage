/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// THE INVARIANT (lane sp-configure-partial-name-class, meta
    /// resolve to sp_configure option X is X. sys.sp_configure takes @configname varchar(35) and picks the one
    /// visible option whose name is LIKE '%' + @configname + '%' (PROVED on NEW2022 and OLD2017, 2026-10-08),
    /// so `EXEC sp_configure 'cmdshell', 1` sets xp_cmdshell. Every app site keyed on an sp_configure option
    /// name either (a) refuses any name that is not exactly a known option name and uses the canonical
    /// spelling (SpConfigureOptionNames.TryExact), or (b) treats every name that could resolve to X as X,
    /// failing closed (SpConfigureOptionNames.CouldResolveTo).
    ///
    /// <para>Part 1 (STRUCTURE, from the product IL through I1ConfigStoreAnalyzer): every product method whose
    /// IL calls a get_ConfigName getter or RenderedConfigurationScan, or loads a string equal (ignoring case)
    /// to a known option name, must be classified by a <see cref="SpConfigureSiteAttribute"/> mark ON the site,
    /// read through <see cref="CensusMarkers"/> (reflection over custom attribute data, never a hand list); an
    /// Exact or Could mark's IL must call its gate. A FURTHER enumerator, a method loading a string that CONTAINS "sp_configure", is a CHARACTER
    /// test: a tripwire, not the guarantee (it is the only one that sees ServerConfigBaselineService's fixed
    /// 'show advanced options' statements). Part 2 drives each tier (guard, renderer, bounds, store) with every
    /// partial name. Part 3 checks the product predicate against this file's own dynamic-programming matcher.</para>
    /// </summary>
    // Lane sp-configure-partial-name-class (2026-10-08). Every product method that reads a ConfigName, parses rendered
    // sp_configure text or loads a known option name is classified by an [SpConfigureSite] mark on the site, and Exact/Could marks must call
    // their gate. Deliberately NOT under Gated\.
    [PinsNoProductNumber("pins no number: asserts that every enumerated sp_configure-name site is classified (offender list empty), "
        + "that each Exact or Could row's IL calls its gate and that no pinned row is a ghost. A classification and "
        + "presences, never a total. Nothing frozen, nothing to invalidate.")]
    public class SpConfigureNameCensusTests
    {
        private readonly ITestOutputHelper _out;
        public SpConfigureNameCensusTests(ITestOutputHelper output) => _out = output;

        private static readonly Assembly Product = typeof(DangerousExecGuard).Assembly;

        // The full profile compiles Pages/Remediation.razor (buildprofile.targets drops it from community).
        private static bool IsFullProfile => Product.GetType("SQLTriage.Pages.Remediation") is not null;

        /// <summary>One classification read from a mark: the census key it covers, and where the mark sits.</summary>
        private sealed record Row(string Key, SpConfigureSiteKind Kind, SpConfigureSiteProfile Profile, string Why, string? Gate, string Site);

        private const string Ns = "SQLTriage.";
        private const string Rem = "SQLTriage.Data.Services.Remediation.";
        private const string Svc = "SQLTriage.Data.Services.";

        private static readonly string[] ExactGates =
        {
            Ns + "Data.SpConfigureOptionNames.TryExact",
            Rem + "RemediationOpRenderer.TryCanonicalConfigName",
        };

        private static readonly string[] CouldGates =
        {
            Ns + "Data.SpConfigureOptionNames.CouldResolveTo",
            Rem + "RemediationRecommendedValues.IsCostThresholdSetting",
            Rem + "RemediationRecommendedValues.IsOptimizeForAdHocSetting",
            Rem + "RemediationValueBounds.IsMaxServerMemory",
        };

        // THE CLASSIFICATION lives on the sites: [SpConfigureSite(kind, profile, why)] on a method, constructor or
        // property, or on a class with Target = TypeInitializer (.cctor: static field initializers) or Markup (a Razor
        // page's BuildRenderTree, via @attribute in the .razor file). Keys are the declaring user type + method name
        // (UserKey: overloads, lambdas, local functions and async state machines fold into the user method that
        // declares them), so ONE overload carries the mark. SpConfigureSiteProfile.FullOnly marks every FIX-ENGINE site
        // (Data\Services\Remediation\** and RemediationTemplateStore, Compile-Removed from community by lane
        // service-first-u5c); a FullOnly site compiled out of a leg is absent with its mark. A Downstream mark names its
        // gate as a string key, which must be the key of another MARKED site (DOWNSTREAM-GATE).
        // Guard: CommunitySurfaceCensusTests.Fix_engine_absent_from_community.
        private static readonly Lazy<(List<Row> Rows, List<string> Failures, List<string> Unreadable)> Marks = new(ReadMarks);

        private static (List<Row> Rows, List<string> Failures, List<string> Unreadable) ReadMarks()
        {
            var rows = new List<Row>();
            var failures = new List<string>();
            var unreadable = new List<string>();
            foreach (var (site, data) in CensusMarkers.Find(Product, typeof(SpConfigureSiteAttribute).FullName!, unreadable))
            {
                var where = CensusMarkers.Describe(site);
                var kind = (SpConfigureSiteKind)(int)CensusMarkers.Arg(data, 0)!;
                var profile = (SpConfigureSiteProfile)(int)CensusMarkers.Arg(data, 1)!;
                var why = CensusMarkers.Arg(data, 2) as string ?? "";
                var gate = CensusMarkers.Named(data, nameof(SpConfigureSiteAttribute.Gate)) as string;
                var target = CensusMarkers.Named(data, nameof(SpConfigureSiteAttribute.Target)) is int t
                    ? (CensusMarkTarget)t : CensusMarkTarget.Members;
                if (string.IsNullOrWhiteSpace(why)) failures.Add($"MARK-WHY {where}: [SpConfigureSite] needs a reason");
                foreach (var key in KeysOf(site, target, where, failures))
                    rows.Add(new Row(key, kind, profile, why, gate, where));
            }

            foreach (var dup in rows.GroupBy(r => r.Key, StringComparer.Ordinal).Where(g => g.Count() > 1))
                failures.Add($"DUPLICATE-MARK {dup.Key}: marked on {string.Join(" and ", dup.Select(r => r.Site))}; overloads "
                           + "share one key, so mark ONE of them");
            return (rows, failures, unreadable);
        }

        /// <summary>The census keys a mark covers, through THIS census's own key function (<see cref="UserKey"/>).</summary>
        private static List<string> KeysOf(MemberInfo site, CensusMarkTarget target, string where, List<string> failures)
        {
            const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                        | BindingFlags.Static | BindingFlags.DeclaredOnly;
            var keys = new List<string>();
            switch (site)
            {
                case Type t when target == CensusMarkTarget.TypeInitializer:
                    keys.Add(t.TypeInitializer is { } cctor ? UserKey(cctor) : t.FullName + "..cctor");
                    break;
                case Type t when target == CensusMarkTarget.Markup:
                    var render = t.GetMethods(Declared).FirstOrDefault(m => m.Name == "BuildRenderTree");
                    keys.Add(render is not null ? UserKey(render) : t.FullName + ".BuildRenderTree");
                    break;
                case Type:
                    failures.Add($"MARK-TARGET {where}: a class mark needs Target = CensusMarkTarget.TypeInitializer "
                               + "(static field initializers) or CensusMarkTarget.Markup (Razor markup); mark a method on the method");
                    break;
                case MethodBase m:
                    if (target != CensusMarkTarget.Members)
                        failures.Add($"MARK-TARGET {where}: Target is for class marks only");
                    keys.Add(UserKey(m));
                    break;
                case PropertyInfo p:
                    foreach (var accessor in new[] { p.GetGetMethod(true), p.GetSetMethod(true) })
                        if (accessor is not null) keys.Add(UserKey(accessor));
                    break;
            }

            return keys;
        }

        /// <summary>The attribute line to paste for an unmarked site, by the shape of its key.</summary>
        private static string PasteLine(string key)
        {
            const string args = "SpConfigureSiteKind.<KIND>, SpConfigureSiteProfile.Both, \"<how it keeps the invariant>\"";
            if (key.EndsWith("..cctor", StringComparison.Ordinal))
                return $"on the class: [SpConfigureSite({args}, Target = CensusMarkTarget.TypeInitializer)]";
            if (key.EndsWith(".BuildRenderTree", StringComparison.Ordinal))
                return $"in the .razor file: @attribute [SQLTriage.Data.SpConfigureSite(SQLTriage.Data.{args.Replace("SpConfigureSiteProfile", "SQLTriage.Data.SpConfigureSiteProfile")}, "
                     + "Target = SQLTriage.Data.CensusMarkTarget.Markup)]";
            return $"on the member (ONE overload): [SpConfigureSite({args})]";
        }

        // ── Part 1: structure ───────────────────────────────────────────────────────────────────────

        private sealed class Site
        {
            public readonly SortedSet<string> Hits = new(StringComparer.Ordinal);
            public readonly HashSet<string> Callees = new(StringComparer.Ordinal);
            public readonly List<string> Strings = new();
        }

        /// <summary>The user method a compiler-generated method belongs to: async/iterator state machines,
        /// closures and local functions fold into the method named inside the angle brackets.</summary>
        private static string UserKey(MethodBase m)
        {
            var t = m.DeclaringType!;
            var name = m.Name;
            while (t.Name.StartsWith("<", StringComparison.Ordinal) && t.DeclaringType is not null)
            {
                // <Name>d__N, and <<Name>b__5_0>d (an async lambda's state machine), folded like ProductIl.Inner.
                var inner = SQLTriage.Tests.Editions.ProductIl.Inner(t.Name);
                if (inner.Length > 0) name = inner;
                t = t.DeclaringType;
            }
            if (name.StartsWith("<", StringComparison.Ordinal))
            {
                var inner = SQLTriage.Tests.Editions.ProductIl.Inner(name);   // <Name>b__0, <Name>g__Local|0
                if (inner.Length > 0) name = inner;
            }
            return t.FullName + "." + name;
        }

        private static (Dictionary<string, Site> Sites, HashSet<string> AllKeys) Walk()
        {
            var known = new HashSet<string>(SpConfigureOptionNames.Known, StringComparer.OrdinalIgnoreCase);
            var pinned = new HashSet<string>(Marks.Value.Rows.Select(r => r.Key), StringComparer.Ordinal);
            var sites = new Dictionary<string, Site>(StringComparer.Ordinal);
            var all = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in I1ConfigStoreAnalyzer.TypesOf(Product))
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var key = UserKey(m);
                all.Add(key);
                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il is null || il.Length == 0) continue;
                var hits = new List<string>();
                var callees = new List<string>();
                var strings = new List<string>();
                foreach (var ins in I1ConfigStoreAnalyzer.Decode(il))
                {
                    if (ins.Op == OpCodes.Ldstr)
                    {
                        var s = m.Module.ResolveString(ins.Token);
                        strings.Add(s);
                        if (known.Contains(s)) hits.Add("ldstr:" + s);
                        // TRIPWIRE, not the guarantee: a character test on a loaded string.
                        if (s.IndexOf("sp_configure", StringComparison.OrdinalIgnoreCase) >= 0) hits.Add("text:sp_configure");
                    }
                    else if (ins.Op.OperandType == OperandType.InlineMethod)
                    {
                        var c = I1ConfigStoreAnalyzer.Resolve(m.Module, ins.Token, m);
                        if (c is null) continue;
                        callees.Add((c.DeclaringType?.FullName ?? "?") + "." + c.Name);
                        if (c.Name == "get_ConfigName") hits.Add("call:get_ConfigName");
                        if (c.DeclaringType?.Name == "RenderedConfigurationScan") hits.Add("call:RenderedConfigurationScan." + c.Name);
                    }
                }
                if (hits.Count == 0 && !pinned.Contains(key)) continue;
                if (!sites.TryGetValue(key, out var site)) sites[key] = site = new Site();
                site.Hits.UnionWith(hits);
                site.Callees.UnionWith(callees);
                site.Strings.AddRange(strings);
            }
            return (sites, all);
        }

        private static readonly Regex SpConfigureStatementName =
            new(@"sp_configure\s+N?'([^']*)'", RegexOptions.IgnoreCase);

        [Fact]
        public void Part1_EveryEnumeratedSite_IsClassified_AndEveryGatedRowCallsItsGate()
        {
            var (sites, all) = Walk();
            var full = IsFullProfile;
            var (table, markFailures, unreadable) = Marks.Value;
            var byKey = new Dictionary<string, Row>(StringComparer.Ordinal);
            foreach (var r in table) byKey.TryAdd(r.Key, r);   // a duplicate is reported by ReadMarks (DUPLICATE-MARK)
            var failures = new List<string>(markFailures);
            foreach (var u in unreadable) _out.WriteLine("UNREADABLE (its marks, if any, were not read): " + u);
            foreach (var r in table.OrderBy(x => x.Key, StringComparer.Ordinal))
                _out.WriteLine($"MARK {r.Key} | {r.Kind} | {r.Profile} | {r.Gate ?? "-"} | {r.Why}");

            // Harness: the enumerators must see the sites this lane is about, or the census is blind.
            // The first two are FIX-ENGINE sites, Compile-Removed from the community assembly (lane service-first-u5c,
            // 2026-10-09), so they are required on the full profile only; the third ships in both and is always required.
            foreach (var must in (full ? new[] { Rem + "RemediationOpRenderer.TryRender", Svc + "RemediationTemplateStore.BuildTemplateFromCheck" } : Array.Empty<string>())
                         .Append(Svc + "ServerConfigBaselineService.FetchLiveConfigAsync"))
                Assert.True(sites.TryGetValue(must, out var s) && s.Hits.Count > 0, "HARNESS: the enumerators do not see " + must);

            foreach (var (key, site) in sites.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (site.Hits.Count > 0 && !byKey.ContainsKey(key))
                    failures.Add($"UNCLASSIFIED {key} [{string.Join(",", site.Hits)}]: mark the site with how it keeps the invariant, "
                               + PasteLine(key) + " (KIND: Exact, Could, Downstream with Gate = \"<gate key>\", FixedLiteral, "
                               + "EngineRead, Display or NameAgnostic; SpConfigureSiteProfile.FullOnly if community compiles the site out)");
            }

            var skipped = new List<string>();
            foreach (var row in table)
            {
                var present = all.Contains(row.Key);
                if (!present)
                {
                    if (row.Profile == SpConfigureSiteProfile.FullOnly && !full) { skipped.Add(row.Key); continue; }
                    failures.Add($"GHOST {row.Key}: marked (on {row.Site}) but no such key in the product assembly");
                    continue;
                }
                if (row.Profile == SpConfigureSiteProfile.FullOnly && !full)
                    failures.Add($"PROFILE {row.Key}: marked FullOnly but compiled in community");
                sites.TryGetValue(row.Key, out var site);
                var callees = site?.Callees ?? new HashSet<string>();
                switch (row.Kind)
                {
                    case SpConfigureSiteKind.Exact:
                        if (!ExactGates.Contains(row.Key) && !ExactGates.Any(callees.Contains))
                            failures.Add($"EXACT-WITHOUT-GATE {row.Key}: its IL calls none of {string.Join(", ", ExactGates)}");
                        break;
                    case SpConfigureSiteKind.Could:
                        if (!CouldGates.Contains(row.Key) && !CouldGates.Any(callees.Contains))
                            failures.Add($"COULD-WITHOUT-GATE {row.Key}: its IL calls none of {string.Join(", ", CouldGates)}");
                        break;
                    case SpConfigureSiteKind.Downstream:
                        if (row.Gate is null || !byKey.ContainsKey(row.Gate))
                            failures.Add($"DOWNSTREAM-GATE {row.Key}: names gate '{row.Gate}', which is not the key of a marked site");
                        break;
                    case SpConfigureSiteKind.FixedLiteral:
                        var strings = site?.Strings ?? new List<string>();
                        if (!strings.Any(s => SpConfigureOptionNames.Known.Contains(s, StringComparer.Ordinal)))
                            failures.Add($"FIXED-LITERAL {row.Key}: loads no canonical known option name");
                        foreach (var s in strings)
                        foreach (Match m in SpConfigureStatementName.Matches(s))
                            if (!SpConfigureOptionNames.Known.Contains(m.Groups[1].Value, StringComparer.Ordinal))
                                failures.Add($"FIXED-LITERAL {row.Key}: its statement names '{m.Groups[1].Value}', not a canonical known option name");
                        break;
                }
            }

            _out.WriteLine($"profile={(full ? "full" : "community")} enumerated={sites.Count(s => s.Value.Hits.Count > 0)} marks={table.Count} skipped-FullOnly={skipped.Count}");
            foreach (var k in skipped) _out.WriteLine("  skipped (FullOnly, not compiled here): " + k);
            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }

        /// <summary>S14: every compiler shape of an async method, an async lambda and an async local function folds into
        /// the user method that declares it (the <c>&lt;&lt;Run&gt;b__0_0&gt;d</c> state machine once read as <c>Type.&lt;Run</c>).</summary>
        [Fact]
        public void UserKey_folds_every_compiler_shape_into_the_user_method()
        {
            var expected = typeof(UserKeySpecimen).FullName + "." + nameof(UserKeySpecimen.Run);
            var bodies = new List<MethodBase>();
            void CollectBodies(Type t)
            {
                foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                               | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    if (m.Name == "MoveNext" || m.Name.StartsWith("<", StringComparison.Ordinal) || m.Name == nameof(UserKeySpecimen.Run))
                        bodies.Add(m);
                foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) CollectBodies(n);
            }
            CollectBodies(typeof(UserKeySpecimen));

            // The shapes are really there: an async lambda's state machine is nested as <<Run>b__...>d.
            Assert.Contains(bodies, m => m.DeclaringType!.Name.StartsWith("<<Run>b__", StringComparison.Ordinal));
            Assert.Contains(bodies, m => m.DeclaringType!.Name.StartsWith("<<Run>g__Local", StringComparison.Ordinal));
            foreach (var m in bodies) _out.WriteLine($"{m.DeclaringType!.Name}.{m.Name} -> {UserKey(m)}");
            Assert.All(bodies, m => Assert.Equal(expected, UserKey(m)));
        }

        private static class UserKeySpecimen
        {
            public static async System.Threading.Tasks.Task Run()
            {
                Func<System.Threading.Tasks.Task> lambda = async () => await System.Threading.Tasks.Task.Yield();
                await lambda();
                await Local();

                static async System.Threading.Tasks.Task Local() => await System.Threading.Tasks.Task.Yield();
            }
        }

        // ── the census's own matcher (Part 3 compares it with the product's) ─────────────────────────

        /// <summary>The census's OWN spelling of "could resolve to": cut to 35, trim spaces, empty is false,
        /// outside U+0020..U+007E or '[' is TRUE, else '%' + name + '%' LIKE the option, case-insensitive, by a
        /// dynamic program (never a regex), so it cannot share a defect with the product's regex.</summary>
        internal static bool Could(string? name, string option)
        {
            if (name is null) return false;
            var cut = (name.Length > 35 ? name.Substring(0, 35) : name).Trim(' ');
            if (cut.Length == 0) return false;
            foreach (var c in cut)
                if (c < ' ' || c > '~' || c == '[') return true;
            return Like("%" + cut + "%", option);
        }

        private static bool Like(string pattern, string subject)
        {
            var prev = new bool[subject.Length + 1];
            var cur = new bool[subject.Length + 1];
            prev[0] = true;
            foreach (var p in pattern)
            {
                cur[0] = p == '%' && prev[0];
                for (var j = 1; j <= subject.Length; j++)
                    cur[j] = p switch
                    {
                        '%' => prev[j] || cur[j - 1],
                        '_' => prev[j - 1],
                        _ => prev[j - 1] && char.ToLowerInvariant(p) == char.ToLowerInvariant(subject[j - 1]),
                    };
                (prev, cur) = (cur, prev);
            }
            return prev[subject.Length];
        }

        internal static IEnumerable<string> Substrings(string s)
        {
            for (var i = 0; i < s.Length; i++)
            for (var len = 1; i + len <= s.Length; len++)
            {
                var sub = s.Substring(i, len);
                if (sub.Trim().Length > 0) yield return sub;
            }
        }

        internal static string[] DangerousOptions()
        {
            var f = typeof(DangerousExecGuard).GetField("DangerousConfigOptions", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.True(f is not null, "HARNESS: DangerousExecGuard.DangerousConfigOptions not found");
            var v = (string[])f!.GetValue(null)!;
            Assert.NotEmpty(v);
            return v;
        }

        /// <summary>Every partial form of every dangerous option: each non-blank substring, each with one
        /// character replaced by '_', '%'-wrapped, NUL-suffixed and with a non-ASCII letter.</summary>
        private static List<string> T4Battery()
        {
            var list = new List<string>();
            foreach (var option in DangerousOptions())
            foreach (var s in Substrings(option).Distinct(StringComparer.Ordinal))
            {
                list.Add(s);
                for (var i = 0; i < s.Length; i++)
                    list.Add(s.Substring(0, i) + "_" + s.Substring(i + 1));
                list.Add("%" + s + "%");
                list.Add(s + "\0");
                list.Add(s + "é");
            }
            return list;
        }

        // ── Part 2: T4, the free-SQL guard ──────────────────────────────────────────────────────────

        [Fact]
        public void Part2_T4_EveryPartialFormOfEveryDangerousOption_Blocks()
        {
            var options = DangerousOptions();
            var failures = new List<string>();
            var battery = T4Battery().Where(c => c.Trim(' ').Length > 0 && c.IndexOf('\'') < 0).Distinct(StringComparer.Ordinal).ToList();
            foreach (var c in battery)
            {
                var sql = "EXEC sp_configure '" + c + "', 1;";
                var v = DangerousExecGuard.Inspect(sql);
                if (v.IsAllowed) { failures.Add(Show(sql)); continue; }
                var expected = options.First(o => Could(c, o));
                if (v.Reason != "sp_configure toggling '" + expected + "' is not permitted on this surface")
                    failures.Add(Show(sql) + " -> reason '" + v.Reason + "', expected the one naming '" + expected + "'");
            }
            _out.WriteLine($"T4 battery: {battery.Count} names");
            Assert.True(failures.Count == 0, failures.Count + " not blocked as expected:\n" + string.Join("\n", failures.Take(25)));
        }

        public static IEnumerable<object[]> T4Blocks() => new[]
        {
            "EXEC sp_configure 'cmdshell', 1", "EXEC sp_configure 'xp_cmd', 1", "EXEC sp_configure 'ole auto', 1",
            "EXEC sp_configure 'clr en', 1", "EXEC sp_configure 'strict sec', 1", "EXEC sp_configure 'CMDSHELL', 1",
            "EXEC sp_configure N'cmdshell', 1", "EXEC sp_configure '%cmdshell%', 1", "EXEC sp_configure 'xp[_]cmdshell', 1",
            "EXEC sp_configure 'cmd\0shell', 1", "EXEC sp_configure 'cmdshéll', 1", "EXEC sp_configure '%', 1",
            "EXEC sp_configure 'xp_cmdshell', 1", "EXEC sp_configure 'Ole Automation Procedures', 1",
            "EXEC sp_configure 'clr enabled', 1", "EXEC sp_configure 'clr strict security', 0",
            "EXEC sp_configure 'xp_cmdshell'",
            "sp_configure 'cmdshell', 1", "EXEC master.sys.sp_configure 'cmdshell', 1",
            "EXEC sp_configure @configname = 'cmdshell', @configvalue = 1",
            "EXEC sp_configure @configvalue = 1, @configname = 'cmdshell'",
            "EXEC sp_configure @configvalue = '1', @configname = 'cmdshell'",
            "DECLARE @n varchar(35) = 'xp_cmdshell'; EXEC sp_configure @n, 1;",
            "EXEC sp_configure @configvalue = 1, @configname = @n",
            // (C1) the numbered-procedure suffix
            "EXEC sp_configure;1 'cmdshell', 1", "EXEC sp_configure ;1 'xp_cmdshell', 1",
            "EXEC master.sys.sp_configure;1 N'clr en', 1", "EXEC sp_configure;1 @n, 1",
            // (C2) a name that is not a single-quoted literal
            "EXEC sp_configure cmdshell, 1", "EXEC sp_configure [clr enabled], 1", "EXEC sp_configure [clr en], 1",
            "EXEC sp_configure \"Ole Automation Procedures\", 1", "EXEC sp_configure \"ole auto\", 1",
            "EXEC sp_configure @CONFIGNAME=cmdshell,@configvalue=1",
            "EXEC sp_configure @configvalue = 1, @configname = [clr strict security]",
            "EXEC sp_configure @configname=@n,@configvalue=1", "EXECUTE [sp_configure] 'cmdshell', 1",
            // comments never hide a call
            "EXEC sp_configure /* x */ 'cmdshell', 1", "EXEC sp_configure -- x\n 'cmdshell', 1",
        }.Select(s => new object[] { s });

        [Theory]
        [MemberData(nameof(T4Blocks))]
        public void Part2_T4_TheBriefBattery_Blocks(string sql)
            => Assert.False(DangerousExecGuard.Inspect(sql).IsAllowed, Show(sql) + " passed the guard");

        [Theory]
        [InlineData("EXEC sp_configure 'show advanced options', 1")]
        [InlineData("EXEC sp_configure 'max degree of parallelism', 8")]
        [InlineData("EXEC sp_configure 'cost threshold for parallelism', 50")]
        [InlineData("EXEC sp_configure 'max server memory (MB)', 4096")]
        [InlineData("EXEC sp_configure")]
        [InlineData("EXEC sp_configure;")]
        [InlineData("EXEC sp_configure @n")]
        [InlineData("EXEC sp_configure [clr enabled]")]
        [InlineData("SELECT * FROM sys.configurations WHERE name LIKE '%cmdshell%'")]
        [InlineData("SELECT 'EXEC sp_configure ''cmdshell'', 1' AS sample")]
        [InlineData("EXEC sp_configure 'show advanced options', 1; RECONFIGURE; EXEC sp_configure 'max degree of parallelism', 4; RECONFIGURE;")]
        public void Part2_T4_MaintenanceAndDisplayCalls_Pass(string sql)
        {
            var v = DangerousExecGuard.Inspect(sql);
            Assert.True(v.IsAllowed, Show(sql) + " was blocked: " + v.Reason);
        }

        [Fact]
        public void Part2_T4_EveryKnownNameThatCannotResolveToADangerousOption_Passes_AndTheRestBlock()
        {
            var options = DangerousOptions();
            var failures = new List<string>();
            int pass = 0, block = 0;
            foreach (var k in SpConfigureOptionNames.Known)
            {
                var sql = "EXEC sp_configure '" + k + "', 1;";
                var shouldBlock = options.Any(o => Could(k, o));
                if (shouldBlock) block++; else pass++;
                if (DangerousExecGuard.Inspect(sql).IsAllowed == shouldBlock)
                    failures.Add(Show(sql) + (shouldBlock ? " passed" : " was blocked"));
            }
            _out.WriteLine($"known names: {pass} computed PASS, {block} computed BLOCK");
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }

        [Fact]
        public void Part2_T4_TheShippedDashboardPanelsThatMentionSpConfigure_Pass()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "dashboard-config.json");
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var texts = new List<string>();
            Collect(doc.RootElement, texts);
            Assert.True(texts.Count > 0, "HARNESS: no shipped dashboard text mentions sp_configure any more; re-aim this test");
            foreach (var t in texts)
            {
                var v = DangerousExecGuard.Inspect(t);
                Assert.True(v.IsAllowed, "a shipped dashboard query is blocked: " + v.Reason + " :: " + t.Substring(0, Math.Min(120, t.Length)));
            }
        }

        private static void Collect(JsonElement e, List<string> into)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object: foreach (var p in e.EnumerateObject()) Collect(p.Value, into); break;
                case JsonValueKind.Array: foreach (var x in e.EnumerateArray()) Collect(x, into); break;
                case JsonValueKind.String:
                    var s = e.GetString() ?? string.Empty;
                    if (s.IndexOf("sp_configure", StringComparison.OrdinalIgnoreCase) >= 0) into.Add(s);
                    break;
            }
        }

        // ── Part 3: agreement ──────────────────────────────────────────────────────────────────────

        [Fact]
        public void Part3_ProductCouldResolveTo_AgreesWithTheCensusMatcher_OverTheT4Battery()
        {
            var failures = new List<string>();
            var n = 0;
            foreach (var c in T4Battery().Concat(SpConfigureOptionNames.Known).Distinct(StringComparer.Ordinal))
            foreach (var o in DangerousOptions())
            {
                n++;
                if (SpConfigureOptionNames.CouldResolveTo(c, o) != Could(c, o)) failures.Add($"'{Show(c)}' vs '{o}'");
            }
            // The T2 battery (the keys of RemediationValueBounds.SaneRanges, a fix-engine type) moved to
            // SpConfigureNameCensusTestsPremium.Part3_ProductCouldResolveTo_AgreesWithTheCensusMatcher_OverTheT2Battery
            // (lane service-first-u5c, 2026-10-09): that table is not in the community assembly.
            Assert.False(SpConfigureOptionNames.CouldResolveTo(null, "xp_cmdshell"));
            Assert.False(SpConfigureOptionNames.CouldResolveTo("   ", "xp_cmdshell"));
            Assert.True(SpConfigureOptionNames.TryExact("MAX SERVER MEMORY (MB)", out var canon) && canon == "max server memory (MB)");
            Assert.False(SpConfigureOptionNames.TryExact("max server memory", out _));
            _out.WriteLine($"agreement: {n} pairs");
            Assert.True(failures.Count == 0, failures.Count + " disagreements:\n" + string.Join("\n", failures.Take(25)));
        }

        internal static string Show(string s) => s.Replace("\0", "\\0");
    }
}
