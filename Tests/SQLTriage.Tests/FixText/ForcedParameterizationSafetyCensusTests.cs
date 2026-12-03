/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services.FixText;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.FixText;

/// <summary>
/// I-C4, the safety invariant of lane change-plan-2b-tempdb-and-forced-parameterization (brief section 1, rulings R3 and
/// R10, critic C3 and C13). STRUCTURE, not a source grep: the subjects are ObjectFixComposerTests.Branches() UNION a generated
/// ForcedParameterization matrix (Query Store state {null, OFF, READ_ONLY, READ_WRITE, ERROR} x history days {null, 0, 6.99,
/// 7.0, 400} x covered days {null, 0, 5, 6, 7} x already forced {null, false, true} x name {AppDb, a]b, a 129-character
/// name}) UNION TempdbFilesNeverShrinkCensusTests.Matrix(). Each goes through ObjectFixComposer.Compose AND
/// ObjectFixComposer.Summarize, and EVERY string the composer emits is scanned (Statement, Rollback, Verify, Cost, Why,
/// Summary, Target, EditionNote, each pre-check's Expected, the None sentence, and Summarize on its own) for the token
/// \bPARAMETERIZATION\s+FORCED\b, case-insensitive. RED when the token appears anywhere except in a fix with Risk High and a
/// QueryStoreBaseline pre-check, for a ForcedParameterization subject this file's own oracle says HAS a baseline and is not
/// forced yet. The oracle is written here from the brief (R10: READ_WRITE, at least 7 days, at least 6 of the last 7 days
/// covered), never the composer's own predicate. Liveness: at least one ForcedParameterization fix and one None, at least
/// one fix carrying the token, and every FixClass composed. Cited at the composer's ForcedParameterization block.
/// </summary>
public sealed class ForcedParameterizationSafetyCensusTests
{
    private readonly ITestOutputHelper _out;
    public ForcedParameterizationSafetyCensusTests(ITestOutputHelper output) => _out = output;

    private static readonly Regex Token = new(@"\bPARAMETERIZATION\s+FORCED\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The oracle (brief R10), pinned here on purpose: 7 days of history and 6 of the last 7 days covered.</summary>
    private static bool HasBaseline(ForcedParameterizationSubject s) =>
        string.Equals(s.QueryStoreState, "READ_WRITE", StringComparison.OrdinalIgnoreCase) && s.QsHistoryDays >= 7m && s.QsCoveredDays >= 6;

    internal static IEnumerable<ForcedParameterizationSubject> Matrix()
    {
        string?[] states = { null, "OFF", "READ_ONLY", "READ_WRITE", "ERROR" };
        decimal?[] days = { null, 0m, 6.99m, 7.0m, 400m };
        int?[] covered = { null, 0, 5, 6, 7 };
        bool?[] forced = { null, false, true };
        string[] names = { "AppDb", "a]b", new string('n', 129) };
        foreach (var st in states)
            foreach (var d in days)
                foreach (var c in covered)
                    foreach (var f in forced)
                        foreach (var n in names)
                            yield return new ForcedParameterizationSubject(n, f, st, d, c, 1800, 240.5m);
    }

    [Fact]
    public void The_forced_token_appears_only_in_a_high_risk_fix_with_the_baseline_pre_check()
    {
        var cases = new List<(string Name, FixSubject Subject, ServerTraits Traits)>();
        cases.AddRange(ObjectFixComposerTests.Branches().Select(b => (b.Name, b.Subject, b.Traits)));
        cases.AddRange(Matrix().Select((s, i) => ($"FP #{i} ({s.QueryStoreState ?? "null"}, {s.QsHistoryDays?.ToString() ?? "null"} days, {s.QsCoveredDays?.ToString() ?? "null"} covered, forced {s.IsForced?.ToString() ?? "null"}, {s.Database.Length} chars)",
            (FixSubject)s, ObjectFixComposerTests.Enterprise2022RgOff)));
        cases.AddRange(TempdbFilesNeverShrinkCensusTests.Matrix().Select((s, i) => ($"tempdb #{i}", (FixSubject)s, ObjectFixComposerTests.Enterprise2022RgOff)));

        var problems = new List<string>();
        var seen = new HashSet<FixClass>();
        int fpFix = 0, fpNone = 0, tokenFixes = 0;
        foreach (var (name, subject, traits) in cases)
        {
            seen.Add(subject.Class);
            var o = ObjectFixComposer.Compose(subject, traits);
            if (ObjectFixComposer.Summarize(subject) is { } summary && Token.IsMatch(summary))
                problems.Add($"{name}: Summarize carries the token: {summary}");
            if (o.Unavailable is { } none && Token.IsMatch(none)) problems.Add($"{name}: the None sentence carries the token: {none}");
            if (subject is ForcedParameterizationSubject) { if (o.Fix is null) fpNone++; else fpFix++; }
            if (o.Fix is not { } f) continue;

            var texts = new[] { f.Statement, f.Rollback, f.Verify, f.Cost, f.Why, f.Summary, f.Target, f.EditionNote }
                .Concat(f.Preconditions.Select(p => p.Expected));
            var carrying = texts.Where(t => t is not null && Token.IsMatch(t)).ToList();
            if (carrying.Count == 0) continue;
            tokenFixes++;
            if (f.Risk != FixRisk.High || !f.Preconditions.Any(p => p.Kind == FixPreconditionKind.QueryStoreBaseline))
                problems.Add($"{name}: the token in a fix with Risk {f.Risk} and pre-checks {string.Join(", ", f.Preconditions.Select(p => p.Kind))}: {carrying[0]}");
            if (subject is not ForcedParameterizationSubject fp)
                problems.Add($"{name}: the token in a {subject.Class} fix: {carrying[0]}");
            else if (!HasBaseline(fp) || fp.IsForced != false)
                problems.Add($"{name}: the token for a subject with no Query Store baseline, or already forced: {carrying[0]}");
        }
        foreach (var c in Enum.GetValues<FixClass>().Where(c => !seen.Contains(c))) problems.Add($"liveness: no subject of class {c} was composed");

        _out.WriteLine($"cases {cases.Count}; forced-parameterization fixes {fpFix}, none {fpNone}; fixes carrying the token {tokenFixes}; problems {problems.Count}");
        foreach (var p in problems.Take(40)) _out.WriteLine(p);
        Assert.True(fpFix > 0 && fpNone > 0, "liveness: the matrix no longer reaches both a forced-parameterization fix and a None");
        Assert.True(tokenFixes > 0, "liveness: no composed fix carries the token, so the scan sees nothing");
        Assert.True(problems.Count == 0, $"{problems.Count} I-C4 problems; first: " + string.Join(Environment.NewLine, problems.Take(10)));
    }
}
