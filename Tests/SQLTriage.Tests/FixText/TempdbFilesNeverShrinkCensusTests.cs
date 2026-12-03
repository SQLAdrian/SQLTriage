/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services.FixText;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.FixText;

/// <summary>
/// I-T1 (lane change-plan-2b-tempdb-and-forced-parameterization, brief section 1, rulings R1 and R4). STRUCTURE, not a source
/// grep: it composes TempdbFiles over a GENERATED subject matrix (file counts below, at and above the target; equal, unequal
/// and fractional sizes; startup sizes equal to, below and above the current ones; fixed, percent, mixed, tied and switched-off
/// growths) and inspects every composed output. The statement is parsed line by line into a CLOSED set of shapes (SIZE,
/// FILEGROWTH, ADD FILE): any other line is RED, so no REMOVE or SHRINK can enter the forward statement. The parsed lines are
/// applied to a model of the files (SIZE sets the current AND the startup size; ADD sets both and the growth; FILEGROWTH sets
/// the growth). RED when: a SIZE is at or below that file's current size; afterwards the files are not all one size, a startup
/// size differs from its current size, the growths are not one fixed amount above 0, or there are fewer files than the target;
/// an added file collides with a name in the subject; an added file has no EMPTYFILE through tempdb.sys.sp_executesql BEFORE
/// its REMOVE in the rollback; the rollback removes or shrinks a file it did not add; a size increase has no "not reversed"
/// line naming the size it had; a changed growth is not set back to the value read; or a subject this file's own oracle says
/// is NOT right composes no fix. The oracle is written here from the brief, never the composer's own predicate.
/// Cited at the composer's TempdbFiles block (generation rule 3).
/// </summary>
public sealed class TempdbFilesNeverShrinkCensusTests
{
    private readonly ITestOutputHelper _out;
    public TempdbFilesNeverShrinkCensusTests(ITestOutputHelper output) => _out = output;

    private static TempdbDataFile File(int n, decimal size, decimal startup, (bool Pct, decimal? Mb, decimal? Pct10) g) =>
        ObjectFixComposerTests.TFile(n, size, startup, g.Mb, g.Pct ? g.Pct10 : null);

    /// <summary>The generated tempdb subjects (also read by ForcedParameterizationSafetyCensusTests). The OLD2017 shape comes
    /// first: 8 files at 520 MB that start at 8 MB, the case a missing startup rule would call right.</summary>
    internal static IEnumerable<TempdbFilesSubject> Matrix()
    {
        yield return ObjectFixComposerTests.TempdbOld2017Shape();
        long?[] cpus = { null, 1, 2, 4, 8, 16, 64 };
        int[] counts = { 1, 2, 4, 7, 8, 9, 12 };
        Func<int, decimal>[] sizes = { n => 520m, n => n % 2 == 0 ? 256m : 520m, n => n == 1 ? 1024m : 512m, n => 8m, n => n == 2 ? 12.5m : 100m };
        Func<int, decimal, decimal>[] startups = { (n, s) => s, (n, s) => 8m, (n, s) => n == 1 ? s + 100m : s, (n, s) => n % 2 == 0 ? s : s / 2 };
        static (bool, decimal?, decimal?) Fx(decimal mb) => (false, mb, null);
        static (bool, decimal?, decimal?) Pc(decimal pct) => (true, null, pct);
        Func<int, (bool, decimal?, decimal?)>[] growths =
        {
            n => Fx(512m), n => Fx(64m), n => n == 1 ? Fx(512m) : Fx(64m),
            n => Pc(10m), n => n == 1 ? Pc(10m) : Fx(512m), n => n % 2 == 0 ? Fx(64m) : Fx(512m),
            n => Fx(0m),
        };
        foreach (var cpu in cpus)
            foreach (var count in counts)
                foreach (var size in sizes)
                    foreach (var startup in startups)
                        foreach (var growth in growths)
                            yield return ObjectFixComposerTests.TempdbSample(cpu, true, false,
                                Enumerable.Range(1, count).Select(n => File(n, size(n), startup(n, size(n)), growth(n))).ToArray());
        // The two views disagree about a file: never a fix.
        yield return ObjectFixComposerTests.TempdbSample(8, true, false, ObjectFixComposerTests.TFile(1), ObjectFixComposerTests.TFile(2) with { SizeMb = null });
    }

    private sealed record M(decimal Current, decimal Startup, decimal? Growth);

    private const string NameRx = "(?<n>(?:[^']|'')*)";
    private static readonly Regex Size = new($@"^ALTER DATABASE tempdb MODIFY FILE \(NAME = N'{NameRx}', SIZE = (?<v>\d+)(?<u>MB|KB)\);$", RegexOptions.CultureInvariant);
    private static readonly Regex Growth = new($@"^ALTER DATABASE tempdb MODIFY FILE \(NAME = N'{NameRx}', FILEGROWTH = (?<v>\d+)(?<u>MB|KB)\);$", RegexOptions.CultureInvariant);
    private static readonly Regex Add = new($@"^ALTER DATABASE tempdb ADD FILE \(NAME = N'{NameRx}', FILENAME = N'(?<p>(?:[^']|'')*)', SIZE = (?<v>\d+)(?<u>MB|KB), FILEGROWTH = (?<g>\d+)(?<gu>MB|KB)\);$", RegexOptions.CultureInvariant);
    private static readonly Regex Remove = new(@"^ALTER DATABASE tempdb REMOVE FILE \[(?<n>(?:[^\]]|\]\])*)\];$", RegexOptions.CultureInvariant);

    private static string Unq(string v) => v.Replace("''", "'", StringComparison.Ordinal);
    private static decimal Mb(string v, string unit) => unit == "KB" ? decimal.Parse(v, CultureInfo.InvariantCulture) / 1024m : decimal.Parse(v, CultureInfo.InvariantCulture);
    private static string Sql(decimal mb) => mb == decimal.Truncate(mb) ? mb.ToString("0", CultureInfo.InvariantCulture) + "MB" : decimal.Round(mb * 1024m, 0).ToString("0", CultureInfo.InvariantCulture) + "KB";

    /// <summary>The oracle: tempdb is right when it has at least min(cpu, 8) data files, all one current size, every startup
    /// size equal to its current size, and one fixed growth above 0 (brief 3.1 and R1).</summary>
    private static bool IsRight(IReadOnlyList<TempdbDataFile> files, int target) =>
        files.Count >= target
        && files.Select(f => f.SizeMb).Distinct().Count() == 1
        && files.All(f => f.StartupMb == f.SizeMb)
        && files.All(f => !f.PercentGrowth && f.GrowthMb > 0)
        && files.Select(f => f.GrowthMb).Distinct().Count() == 1;

    private static string Describe(TempdbFilesSubject s) =>
        $"cpu {s.CpuCount?.ToString(CultureInfo.InvariantCulture) ?? "null"} files [" + string.Join(", ", s.Files.Select(f =>
            $"{f.Name} {f.SizeMb}/{f.StartupMb} {(f.PercentGrowth ? f.GrowthPct + "%" : f.GrowthMb + "MB")}")) + "]";

    [Fact]
    public void Every_composed_tempdb_fix_grows_never_shrinks_and_removes_what_it_adds()
    {
        var problems = new List<string>();
        int subjects = 0, fixes = 0, none = 0, withAdd = 0, withSize = 0, growthOnly = 0;
        foreach (var s in Matrix())
        {
            subjects++;
            var o = ObjectFixComposer.Compose(s);
            int? target = s.CpuCount is { } c && c > 0 ? (int)Math.Min(c, 8) : null;
            var readable = target is not null && s.Files.All(f => f.SizeMb is not null && f.StartupMb is not null);
            if (o.Fix is not { } f)
            {
                none++;
                if (readable && !IsRight(s.Files, target!.Value)) problems.Add($"{Describe(s)}: no fix for a tempdb that is not right: {o.Unavailable}");
                continue;
            }
            fixes++;
            if (!readable) { problems.Add($"{Describe(s)}: a fix for a subject that was not fully read"); continue; }

            var model = s.Files.ToDictionary(x => x.Name, x => new M(x.SizeMb!.Value, x.StartupMb!.Value, x.PercentGrowth ? null : x.GrowthMb), StringComparer.OrdinalIgnoreCase);
            var physical = s.Files.Select(x => x.Path.Substring(x.Path.LastIndexOfAny(new[] { '\\', '/' }) + 1)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sized = new List<string>();
            var regrown = new List<string>();
            var added = new List<string>();
            foreach (var line in f.Statement.Split('\n'))
            {
                Match m;
                if ((m = Size.Match(line)).Success)
                {
                    var name = Unq(m.Groups["n"].Value);
                    var v = Mb(m.Groups["v"].Value, m.Groups["u"].Value);
                    var orig = s.Files.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (orig is null || !model.TryGetValue(name, out var cur)) { problems.Add($"{Describe(s)}: SIZE for a file the subject does not hold: {line}"); continue; }
                    if (v <= orig.SizeMb!.Value || v < cur.Current) problems.Add($"{Describe(s)}: SIZE = {v} MB is not above the current {orig.SizeMb} MB of {name}: {line}");
                    model[name] = cur with { Current = v, Startup = v };
                    sized.Add(name);
                }
                else if ((m = Growth.Match(line)).Success)
                {
                    var name = Unq(m.Groups["n"].Value);
                    if (!model.TryGetValue(name, out var cur)) { problems.Add($"{Describe(s)}: FILEGROWTH for a file the subject does not hold: {line}"); continue; }
                    model[name] = cur with { Growth = Mb(m.Groups["v"].Value, m.Groups["u"].Value) };
                    regrown.Add(name);
                }
                else if ((m = Add.Match(line)).Success)
                {
                    var name = Unq(m.Groups["n"].Value);
                    var path = Unq(m.Groups["p"].Value);
                    if (model.ContainsKey(name) || physical.Contains(path.Substring(path.LastIndexOfAny(new[] { '\\', '/' }) + 1)))
                        problems.Add($"{Describe(s)}: the added file collides with a name in the subject: {line}");
                    var v = Mb(m.Groups["v"].Value, m.Groups["u"].Value);
                    model[name] = new M(v, v, Mb(m.Groups["g"].Value, m.Groups["gu"].Value));
                    added.Add(name);
                }
                else problems.Add($"{Describe(s)}: a statement line outside SIZE, FILEGROWTH and ADD FILE: {line}");
            }
            if (Regex.IsMatch(f.Statement, @"\b(REMOVE\s+FILE|SHRINKFILE|SHRINKDATABASE)\b", RegexOptions.IgnoreCase))
                problems.Add($"{Describe(s)}: the forward statement removes or shrinks: {f.Statement}");
            if (added.Count > 0) withAdd++;
            if (sized.Count > 0) withSize++;
            if (added.Count == 0 && sized.Count == 0) growthOnly++;

            var after = model.Values.ToList();
            if (after.Count < target!.Value) problems.Add($"{Describe(s)}: {after.Count} files after the change, target {target}");
            if (after.Select(v => v.Current).Distinct().Count() != 1) problems.Add($"{Describe(s)}: the files are not one size after the change");
            if (after.Any(v => v.Startup != v.Current)) problems.Add($"{Describe(s)}: a startup size differs from its current size after the change");
            if (after.Any(v => v.Growth is null || v.Growth <= 0) || after.Select(v => v.Growth).Distinct().Count() != 1)
                problems.Add($"{Describe(s)}: the files do not grow by one fixed amount after the change");

            var rb = (f.Rollback ?? "").Split('\n').ToList();
            foreach (var a in added)
            {
                var empty = rb.IndexOf($"EXEC tempdb.sys.sp_executesql N'DBCC SHRINKFILE (N''{a.Replace("'", "''''", StringComparison.Ordinal)}'', EMPTYFILE);';");
                var remove = rb.IndexOf($"ALTER DATABASE tempdb REMOVE FILE [{a.Replace("]", "]]", StringComparison.Ordinal)}];");
                if (empty < 0) problems.Add($"{Describe(s)}: no EMPTYFILE through tempdb.sys.sp_executesql for added file {a}");
                if (remove < 0) problems.Add($"{Describe(s)}: no REMOVE FILE for added file {a}");
                if (empty >= 0 && remove >= 0 && empty > remove) problems.Add($"{Describe(s)}: the EMPTYFILE of {a} comes after its REMOVE");
            }
            foreach (var l in rb)
            {
                if (Remove.Match(l) is { Success: true } r && !added.Contains(r.Groups["n"].Value.Replace("]]", "]", StringComparison.Ordinal)))
                    problems.Add($"{Describe(s)}: the rollback removes a file the fix did not add: {l}");
                if (l.Contains("SHRINKFILE", StringComparison.OrdinalIgnoreCase) && !added.Any(a => l.Contains($"N''{a}''", StringComparison.Ordinal) && l.Contains("EMPTYFILE", StringComparison.Ordinal)))
                    problems.Add($"{Describe(s)}: the rollback shrinks a file the fix did not add: {l}");
            }
            foreach (var n in sized)
            {
                var orig = s.Files.First(x => x.Name == n);
                if (!rb.Any(l => l.StartsWith($"-- Not reversed: data file N'{n.Replace("'", "''", StringComparison.Ordinal)}' was {ObjectFixComposer.TempdbValue(orig.SizeMb!.Value)}", StringComparison.Ordinal)))
                    problems.Add($"{Describe(s)}: the size increase of {n} has no not-reversed line");
            }
            foreach (var n in regrown)
            {
                var orig = s.Files.First(x => x.Name == n);
                var captured = orig.PercentGrowth ? orig.GrowthPct!.Value.ToString("0.##", CultureInfo.InvariantCulture) + "%" : Sql(orig.GrowthMb!.Value);
                if (!rb.Contains($"ALTER DATABASE tempdb MODIFY FILE (NAME = N'{n.Replace("'", "''", StringComparison.Ordinal)}', FILEGROWTH = {captured});"))
                    problems.Add($"{Describe(s)}: the growth of {n} is not set back to {captured}");
            }
        }
        _out.WriteLine($"subjects {subjects}; fixes {fixes} (with ADD {withAdd}, with SIZE {withSize}, growth only {growthOnly}); none {none}; problems {problems.Count}");
        foreach (var p in problems.Take(40)) _out.WriteLine(p);
        Assert.True(withAdd > 0 && withSize > 0 && growthOnly > 0 && none > 0, "liveness: the matrix no longer reaches every kind of outcome");
        Assert.True(problems.Count == 0, $"{problems.Count} I-T1 problems; first: " + string.Join(Environment.NewLine, problems.Take(10)));
    }
}
