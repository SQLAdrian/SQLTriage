/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane framework-m5 census 2 (O6b): a page prints a clean claim ("All Clear", "up to date", "No active alerts", ...) only
/// through <see cref="CleanClaimGuard"/>, which prints it only with a proof that the read behind it happened. This is the
/// <c>refused-check-shows-success</c> defect class's census.
///
/// <para><b>What it reads: STRUCTURE, over IL.</b> Every <c>ldstr</c> operand in every method body of the BUILT product
/// assembly (razor markup compiles to <c>AddMarkupContent(..., "literal")</c>, so a page's literal is in its IL), folded
/// to the outermost declaring type. A literal containing a clean-claim phrase outside CleanClaimGuard is counted per (type,
/// phrase) and compared with the frozen baseline <c>clean-claim-baseline.tsv</c>: the sites this lane did NOT route (one
/// queue item, M6) are the baseline; any count above it is RED. The routed sites (AlertsNoc, Alerts, ScriptUpdatePanel)
/// are not in the baseline, so a clean claim re-added there goes red.</para>
///
/// <para><b>What it cannot see.</b> It is CONFIGURATION-SPECIFIC: it reads the assembly of the profile it runs in
/// (ScriptUpdatePanel exists only in full+private; community prunes the operations pages), so it must run on both axes,
/// and the baseline is the UNION of what each axis can see (a row absent from one axis is not a failure). It reads
/// literals, so a claim assembled at run time from parts, or read from a resource or a file, is invisible. The phrase list
/// is this census's own input, not a proof that every way of saying "clean" is covered. A phrase counts only as WHOLE
/// WORDS (the character either side is not a letter or a digit), so "unhealthy" is not "healthy": a phrase glued to other
/// letters or digits ("healthy2", "nothing today", "all goods") is invisible to it. An underscore, a space or punctuation is a
/// separator, so "is_healthy" still counts. It also counts text nobody prints: an argument bound to a
/// [CallerArgumentExpression] parameter (QuestPDF's <c>Element(x =&gt; ...)</c>) has its SOURCE TEXT stored as a literal
/// in the caller, so an expression naming HealthSeverity.Healthy inside such a lambda counts; hoist it into a local
/// (gate G3-2, AssessmentPdf's CIO heatmap chips).</para>
/// </summary>
public class CleanClaimIlCensusTests
{
    private readonly ITestOutputHelper _out;
    public CleanClaimIlCensusTests(ITestOutputHelper output) => _out = output;

    // Batch 3 (lane gemini-tables-build, Q3 (a), critic B3-C3): the multi-word phrases of the routed M6 claims. Bare words
    // ("passed", "found", "detected") would match hundreds of error and negation strings, so each phrase is the claim's own.
    internal static readonly string[] Phrases =
        { "all clear", "up to date", "no active alerts", "healthy", "no issues", "nothing to", "all good",
          "checks passed", "no tuning-headroom", "no changes detected", "match the baseline", "no anomalies detected",
          "no sql agent jobs found", "no agent jobs found", "no extended event sessions found", "no structural escalation path" };

    /// <summary>Batch 3's clean literals in CleanClaimGuard, verbatim (critic B3-C2). CleanClaimBatchThreeTests renders them.</summary>
    internal static readonly string[] BatchThreeCleanLiterals =
    {
        "No Extended Event sessions found on this server.",
        "All {0} checks passed across selected servers. No findings require action.",
        "No failed findings — all checks passed successfully.", // voice-lint:allow the guard's literal, quoted
        "No SQL Agent jobs found on {0}.",
        "No tuning-headroom signal detected across {0} connected server{1} — power plan healthy, no parallelism or index findings.", // voice-lint:allow the guard's literal, quoted
        "No open high-priority findings.",
        "No anomalies detected in the selected range at ≥{0}σ.",
        "No changes detected",
        "All sp_configure settings match the baseline.",
        "Compare complete — no changes.", // voice-lint:allow the guard's literal, quoted
    };

    private static string BaselinePath =>
        Path.Combine(RawPassedScan.RepoRoot().FullName, "Tests", "SQLTriage.Tests", "clean-claim-baseline.tsv");

    private static Dictionary<(string Type, string Phrase), int> Observed()
    {
        var g = U3IlGraph.Product();
        var counts = new Dictionary<(string, string), int>();
        foreach (var t in g.Types)
        {
            var root = U3IlGraph.Root(t);
            if (root == typeof(CleanClaimGuard)) continue;
            foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
            {
                var il = I1ConfigStoreAnalyzer.IlOf(m);
                if (il == null || il.Length == 0) continue;
                foreach (var ins in I1ConfigStoreAnalyzer.Decode(il))
                {
                    if (ins.Op.Value != OpCodes.Ldstr.Value) continue;
                    string? s;
                    try { s = m.Module.ResolveString(ins.Token); } catch (ArgumentException) { s = null; }
                    if (s == null) continue;
                    foreach (var p in Phrases)
                    {
                        var n = CountOf(s, p);
                        if (n == 0) continue;
                        var key = (root.FullName ?? root.Name, p);
                        counts[key] = counts.TryGetValue(key, out var c) ? c + n : n;
                    }
                }
            }
        }
        return counts;
    }

    private static int CountOf(string s, string phrase)
    {
        int n = 0, at = 0;
        // WHOLE WORDS only (a narrowing, lane framework-m5 R2, critic H2): the characters either side of the match must
        // not be a letter or a digit, so "unhealthy" (alert key ag_replica_unhealthy) is not "healthy".
        while ((at = s.IndexOf(phrase, at, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = at + phrase.Length;
            bool startOk = at == 0 || !char.IsLetterOrDigit(s[at - 1]);
            bool endOk = end == s.Length || !char.IsLetterOrDigit(s[end]);
            if (startOk && endOk) { n++; at = end; } else at++;
        }
        return n;
    }

    private static Dictionary<(string, string), int> Baseline()
    {
        var map = new Dictionary<(string, string), int>();
        if (!File.Exists(BaselinePath)) return map;
        foreach (var line in File.ReadAllLines(BaselinePath))
        {
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var f = line.Split('\t');
            map[(f[0], f[1])] = int.Parse(f[2], System.Globalization.CultureInfo.InvariantCulture);
        }
        return map;
    }

    [Fact]
    public void No_clean_claim_literal_outside_the_guard_beyond_the_frozen_baseline()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            typeof(SQLTriage.Data.Models.CheckResult).Assembly, _out, "the per-(type, phrase) ldstr counts frozen in clean-claim-baseline.tsv (Release, community and full+private)");
        var observed = Observed();
        // Leave the observation where a maintainer regenerating the baseline can find it (per axis).
        var axis = SQLTriage.Data.BuildModules.Community ? "community" : "full";
        try
        {
            File.WriteAllLines(Path.Combine(Path.GetTempPath(), $"clean-claim-observed-{axis}.tsv"),
                observed.OrderBy(k => k.Key.Item1, StringComparer.Ordinal).ThenBy(k => k.Key.Item2, StringComparer.Ordinal)
                    .Select(k => $"{k.Key.Item1}\t{k.Key.Item2}\t{k.Value}"));
        }
        catch (IOException) { }

        var baseline = Baseline();
        var over = observed.Where(k => k.Value > (baseline.TryGetValue(k.Key, out var b) ? b : 0))
            .Select(k => $"{k.Key.Item1} \"{k.Key.Item2}\" x{k.Value} (baseline {(baseline.TryGetValue(k.Key, out var b) ? b : 0)})")
            .ToList();
        Assert.True(over.Count == 0,
            $"A clean-claim phrase is printed outside CleanClaimGuard ({axis} axis). Route it through CleanClaimGuard.Render " +
            "with a proof that the read happened:\n  " + string.Join("\n  ", over));
    }

    /// <summary>Control: the reader must SEE the guard's own literals, or a broken IL walk would make the census vacuously green.</summary>
    [Fact]
    public void The_reader_sees_the_guards_literals()
    {
        ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(
            typeof(SQLTriage.Data.Models.CheckResult).Assembly, _out, "the presence of CleanClaimGuard's own clean-claim literals in its IL");
        var g = U3IlGraph.Product();
        var literals = I1ConfigStoreAnalyzer.DeclaredMethods(typeof(CleanClaimGuard))
            .SelectMany(m => I1ConfigStoreAnalyzer.Decode(I1ConfigStoreAnalyzer.IlOf(m) ?? Array.Empty<byte>())
                .Where(i => i.Op.Value == OpCodes.Ldstr.Value)
                .Select(i => m.Module.ResolveString(i.Token)))
            .ToList();
        Assert.Contains("All Clear", literals);
        Assert.Contains(literals, l => l.Contains("up to date", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(literals, l => l.Contains("No active alerts", StringComparison.OrdinalIgnoreCase));
        // Batch 3 (critic B3-C2): every new clean literal, whole, so a phrase split across a Razor @expression cannot make
        // the census vacuously green; and each guard literal is SEEN by the census's own counter.
        foreach (var clean in BatchThreeCleanLiterals)
            Assert.Contains(clean, literals);
        foreach (var phrase in new[] { "checks passed", "no tuning-headroom", "no changes detected", "match the baseline",
                                       "no anomalies detected", "no sql agent jobs found", "no extended event sessions found" })
            Assert.Contains(literals, l => CountOf(l, phrase) > 0);
        Assert.True(File.Exists(BaselinePath), "the frozen baseline is missing");
        Assert.NotNull(g);
    }
}
