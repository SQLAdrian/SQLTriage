/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INVARIANT (lane bundle-next-client-kit-what-s-new-and-publisher-gates, I3): <b>every dev path that can upload a
/// paid-profile build refuses with a pointer to the meta kit route (meta tools/release/New-ReleaseKit.ps1, sent by
/// tools/release/Publish-ReleaseKit.ps1 or tools/portal/Publish-PortalKit.ps1), or is hard-wired to the community
/// profile.</b>
///
/// <para>WHAT IT GUARDS, by row of the lane's shape table. P1-P5 RUN each publisher: the script is copied into a
/// fresh sandbox beside a stub <c>tools\release-scrub.ps1</c> that ends the process with code 42, so a run that
/// passes the refusal stops at its first dot-source and no real build, scrub, signing or gh call happens. A refusal
/// exits neither 0 nor 42 and names RETIRED and the meta route. P1: <c>publish-release.ps1</c> with any -Profile,
/// community included since 2026-12-02 (lane bundle-community-public-download A6: P2, the community pass, is gone; its
/// refusal names <c>New-ReleaseKit.ps1 -Flavour community</c>). P3: <c>publish-full-private.ps1 -DryRun</c> passes. P4:
/// <c>publish-full-private.ps1</c> without -DryRun refuses. P5: <c>Publish-RemoteInstall.ps1</c> always refuses.
/// (The stub uses <c>[Environment]::Exit(42)</c>, not <c>exit 42</c>: measured 2026-11-13, a dot-sourced
/// <c>exit</c> ends only the dot-sourced file and the caller runs on.)</para>
///
/// <para>P6-P7 are a CENSUS that reads STRUCTURE: one powershell.exe runs
/// <c>[System.Management.Automation.Language.Parser]::ParseFile</c> over every tracked <c>*.ps1</c>
/// (<c>git ls-files</c>) and reports each upload sink: (a) a <c>gh</c>/<c>gh.exe</c> command with the constants
/// <c>release</c> and <c>create</c>/<c>upload</c>; (b) a call, with those constants, to a same-file function whose
/// body runs <c>gh</c> with a splatted variable; (c) an invocation (<c>&amp;</c>, <c>.</c>, a script path, or
/// powershell/pwsh) naming a sink script, to a fixpoint. Every sink must be a row of <see cref="Sinks"/> whose
/// verdict its syntax tree holds; a sink not in the table, a row that matches no sink, and a file that does not
/// parse are all RED. P8 is a TRIPWIRE, NOT a structural guarantee: it reads <c>.github/workflows/release.yml</c> as
/// TEXT and checks that the "Signing guard (CI cannot sign)" step still ends in an unconditional <c>exit 1</c>
/// before "Create GitHub Release". A reworded step name or a re-indented script defeats it.</para>
///
/// <para>Each guarded script's header names this class in its INVARIANT line.</para>
/// </summary>
public sealed class PaidPublisherCensusTests
{
    private readonly ITestOutputHelper _out;
    public PaidPublisherCensusTests(ITestOutputHelper output) => _out = output;

    private const string RetiredTop = "retired-top";
    private const string DryRunOnly = "dryrun-only";
    private const string CommunityLiteral = "community-literal";

    /// <summary>The hand table: every upload sink the syntax tree finds, its kind (a/b/c, see the class comment)
    /// and its verdict. retired-top: the script's first statement throws RETIRED (alone or under an if).
    /// dryrun-only: that first statement is <c>if (-not $DryRun) { throw "RETIRED..." }</c>. community-literal: no
    /// parameter named *Profile*, and every SQLTriageProfile build argument is the constant <c>community</c>.</summary>
    internal static readonly IReadOnlyDictionary<string, (string Kind, string Verdict)> Sinks =
        new Dictionary<string, (string Kind, string Verdict)>(StringComparer.OrdinalIgnoreCase)
        {
            // Retired for EVERY profile: community too since 2026-12-02 (lane bundle-community-public-download A6,
            // twin 2; the Community binary comes only from meta New-ReleaseKit.ps1 -Flavour community).
            ["publish-release.ps1"] = ("a", RetiredTop),
            ["Publish-RemoteInstall.ps1"] = ("b", RetiredTop),
            ["publish-full-private.ps1"] = ("c", DryRunOnly),
            // No row for publish-public.ps1 or scripts/selftest-gating.ps1 (A6, 2026-12-02): publish-public's release
            // steps 7-8 were deleted, so it uploads nothing, and the selftest (which curates through scripts/curate-public-tree.ps1
            // since A5) is no (c) sink either. A
            // release call put back into publish-public is an unlisted sink: P7 goes red. P6 still holds its build.
        };

    private static readonly string[] RouteNeedles =
    {
        "RETIRED",
        "tools/release/New-ReleaseKit.ps1",
        "tools/release/Publish-ReleaseKit.ps1",
        "tools/portal/Publish-PortalKit.ps1",
    };

    private const int PassedTheGuard = 42;

    // ── P1, P4, P5: the paid paths refuse at the top ─────────────────────────────────────────────

    [Theory]
    [InlineData("P1", "publish-release.ps1", "")]
    [InlineData("P1", "publish-release.ps1", "-Profile full")]
    [InlineData("P1", "publish-release.ps1", "-Profile full -DryRun")]
    [InlineData("P1", "publish-release.ps1", "-DryRun")]
    [InlineData("P1", "publish-release.ps1", "-Profile community")]
    [InlineData("P1", "publish-release.ps1", "-Profile community -DryRun")]
    [InlineData("P4", "publish-full-private.ps1", "")]
    [InlineData("P4", "publish-full-private.ps1", "-DevBridge")]
    [InlineData("P4", "publish-full-private.ps1", "-Draft")]
    [InlineData("P5", "Publish-RemoteInstall.ps1", "")]
    [InlineData("P5", "Publish-RemoteInstall.ps1", "-ZipPath x.zip")]
    [InlineData("P5", "Publish-RemoteInstall.ps1", "-Repo SQLAdrian/SQLTriage-dev -Draft")]
    public void A_paid_publish_path_refuses_at_the_top_and_names_the_meta_route(string row, string script, string args)
    {
        var run = RunInSandbox(script, args);
        Assert.True(run.ExitCode != 0 && run.ExitCode != PassedTheGuard,
            $"{row}: {script} {args} exited {run.ExitCode}; a refusal at the top exits neither 0 nor {PassedTheGuard} "
            + $"({PassedTheGuard} = it passed the guard and reached the stub scrub):\n{run.Output}");
        var flat = Regex.Replace(run.Output, @"\s+", "");
        var missing = RouteNeedles.Where(n => !flat.Contains(n, StringComparison.Ordinal)).ToList();
        Assert.True(missing.Count == 0, $"{row}: {script} {args} refusal does not name: {string.Join(", ", missing)}\n{run.Output}");
    }

    // ── A6-P3: the community refusal names the one community producer ────────────────────────────

    [Theory]
    [InlineData("-Profile community")]
    [InlineData("-Profile community -DryRun")]
    public void Publish_release_community_refuses_and_names_the_community_kit_route(string args)
    {
        var run = RunInSandbox("publish-release.ps1", args);
        Assert.True(run.ExitCode != 0 && run.ExitCode != PassedTheGuard,
            $"publish-release.ps1 {args} exited {run.ExitCode}: the community path is retired too (A6 twin 2):\n{run.Output}");
        var flat = Regex.Replace(run.Output, @"\s+", "");
        Assert.True(flat.Contains("tools/release/New-ReleaseKit.ps1-Flavourcommunity", StringComparison.Ordinal),
            $"publish-release.ps1 {args} refusal does not point at meta tools/release/New-ReleaseKit.ps1 -Flavour community:\n{run.Output}");
    }

    // ── P3: the dry-run path passes the guard (P2, the community path, was retired by A6) ────────

    [Theory]
    [InlineData("P3", "publish-full-private.ps1", "-DryRun")]
    [InlineData("P3", "publish-full-private.ps1", "-DryRun -DevBridge")]
    public void A_dry_run_path_passes_the_guard(string row, string script, string args)
    {
        var run = RunInSandbox(script, args);
        Assert.True(run.ExitCode == PassedTheGuard,
            $"{row}: {script} {args} exited {run.ExitCode}, expected {PassedTheGuard} (passed the guard, stopped at the stub scrub):\n{run.Output}");
        Assert.DoesNotContain("RETIRED", run.Output, StringComparison.Ordinal);
    }

    // ── A6 twin 2 class (gate F4): no operator hint names the retired community command line ──────

    /// <summary>TRIPWIRE ON TEXT, not a structural guarantee (lane bundle-community-public-download gate F4,
    /// 2026-12-02): no tracked file except publish-release.ps1 (its own former-usage header line) tells an operator to
    /// run the retired community command line of publish-release.ps1; each hint names meta
    /// tools/release/New-ReleaseKit.ps1 -Flavour community instead. The file list is <c>git ls-files</c> (binary
    /// files skipped); the check is a line-by-line ordinal match, so a hint split across two lines, or worded another
    /// way, stays green. The needle is built by concatenation, so this file never matches it.</summary>
    [Fact]
    public void No_tracked_file_but_publish_release_names_its_retired_community_command_line()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var needle = "publish-release.ps1" + " -Profile community";
        var scanned = 0;
        var hits = new List<string>();
        foreach (var relative in BuildProfileTargetsLineCiteTripwireTests.TrackedFiles(root))
        {
            if (string.Equals(relative, "publish-release.ps1", StringComparison.Ordinal)) continue;
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path) || BuildProfileTargetsLineCiteTripwireTests.IsBinary(path)) continue;
            scanned++;
            var number = 0;
            foreach (var line in File.ReadLines(path))
            {
                number++;
                if (line.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    hits.Add($"{relative}:{number}: {line.Trim()}");
            }
        }

        Assert.True(scanned > 0, "The tripwire read no file, so it proves nothing.");
        Assert.True(hits.Count == 0,
            "publish-release.ps1 is retired for every profile; name meta tools/release/New-ReleaseKit.ps1 -Flavour community:"
            + Environment.NewLine + string.Join(Environment.NewLine, hits));
    }

    // ── A6 twin 3 (gate N1): the guide does not promise a signed update no tool can make ────────────

    /// <summary>TRIPWIRE ON TEXT, not a structural guarantee (lane bundle-community-public-download gate N1,
    /// 2026-12-02). The update zip's detached signature was made by <c>New-DetachedSignature</c>, defined only in the
    /// retired publish-release.ps1. While no other tracked <c>*.ps1</c> defines it, DEPLOYMENT_GUIDE.md must state
    /// the gap (its "Gap: signed updates have no producer today" line) and must not tell the operator to "Cut and
    /// sign" the kit for signed updates. When another file defines it, the gap line goes RED so the guide is
    /// updated. A producer under another function name, or a reworded guide, defeats it.</summary>
    [Fact]
    public void The_deployment_guide_states_the_signed_update_gap_while_only_the_retired_script_signs_update_zips()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var definition = new Regex(@"^\s*function\s+New-" + "DetachedSignature\\b", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        var producers = BuildProfileTargetsLineCiteTripwireTests.TrackedFiles(root)
            .Where(r => r.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(r, "publish-release.ps1", StringComparison.Ordinal))
            .Where(r =>
            {
                var p = Path.Combine(root, r.Replace('/', Path.DirectorySeparatorChar));
                return File.Exists(p) && definition.IsMatch(File.ReadAllText(p));
            })
            .ToList();
        var guidePath = Path.Combine(root, "DEPLOYMENT_GUIDE.md");
        Assert.True(File.Exists(guidePath), "DEPLOYMENT_GUIDE.md is missing, so the tripwire proves nothing.");
        var guide = File.ReadAllText(guidePath);
        var statesGap = guide.Contains("Gap: signed updates have no producer today", StringComparison.Ordinal);
        if (producers.Count == 0)
        {
            Assert.True(statesGap, "No live tool signs update zips; DEPLOYMENT_GUIDE.md must state the gap.");
            Assert.False(guide.Contains("Cut and sign", StringComparison.OrdinalIgnoreCase),
                "DEPLOYMENT_GUIDE.md tells the operator to sign the kit for signed updates; the kit route signs Authenticode only.");
        }
        else
        {
            Assert.False(statesGap, "An update-zip signer is back (" + string.Join(", ", producers)
                + "); DEPLOYMENT_GUIDE.md still says signed updates have no producer.");
        }
    }

    // ── P6: publish-public.ps1 is community by literal ───────────────────────────────────────────

    [Fact]
    public void Publish_public_passes_only_the_community_profile_literally_and_takes_no_profile_parameter()
    {
        var scan = Scan.Value;
        var entry = scan.Files.SingleOrDefault(f => string.Equals(f.File, "publish-public.ps1", StringComparison.OrdinalIgnoreCase));
        Assert.True(entry != null, "the census found no SQLTriageProfile argument and no sink in publish-public.ps1");
        Assert.True(entry!.ProfileParams.Count == 0, "publish-public.ps1 declares a profile parameter: " + string.Join(", ", entry.ProfileParams));
        var buildArgs = BuildArgs(entry);
        // One build since A6 (2026-12-02): the step-7 release publish was deleted; step 4b's rebuild proof remains.
        Assert.True(buildArgs.Count >= 1, $"publish-public.ps1 has {buildArgs.Count} SQLTriageProfile build arguments; its step 4b build must pass one");
        var bad = buildArgs.Where(a => !IsCommunityLiteral(a)).Select(a => $"line {a.Line}: {a.Text}").ToList();
        Assert.True(bad.Count == 0, "publish-public.ps1 passes a SQLTriageProfile that is not the literal community:\n" + string.Join("\n", bad));
    }

    // ── P7: every upload sink is in the hand table, with a verdict its syntax tree holds ─────────

    [Fact]
    public void Every_upload_sink_is_in_the_hand_table_with_a_verdict_its_syntax_tree_holds()
    {
        var scan = Scan.Value;
        Assert.True(scan.Scanned > 0, "liveness: the census parsed no *.ps1 file, so it proves nothing");
        var problems = new List<string>();
        problems.AddRange(scan.ParseErrors.Select(e => "does not parse, so it cannot be censused: " + e));

        var found = scan.Files.Where(f => f.Kinds.Count > 0).ToList();
        foreach (var f in found)
        {
            if (!Sinks.TryGetValue(f.File, out var row))
            {
                problems.Add($"{f.File}: an upload sink ({string.Join(",", f.Kinds)}) that is not in the hand table PaidPublisherCensusTests.Sinks. "
                    + "Make it refuse at the top with a pointer to meta tools/release/New-ReleaseKit.ps1, or wire it to the community profile, then add its row.");
                continue;
            }
            if (!(f.Kinds.Count == 1 && f.Kinds[0] == row.Kind))
                problems.Add($"{f.File}: the table says kind {row.Kind}, the syntax tree says {string.Join(",", f.Kinds)}");
            var why = VerdictProblem(f, row.Verdict);
            if (why != null) problems.Add($"{f.File}: verdict {row.Verdict} does not hold: {why}");
        }
        foreach (var name in Sinks.Keys)
        {
            if (!found.Any(f => string.Equals(f.File, name, StringComparison.OrdinalIgnoreCase)))
                problems.Add($"{name}: a hand-table row that matches no sink any more (liveness: the census must find every row)");
        }

        _out.WriteLine($"scanned {scan.Scanned} files; sinks: " + string.Join("; ", found.Select(f => $"{f.File} ({string.Join(",", f.Kinds)})")));
        Assert.True(problems.Count == 0, "paid publisher census:\n" + string.Join("\n", problems));
    }

    // ── P8 (TRIPWIRE on text): CI cannot create a release ────────────────────────────────────────

    /// <summary>TRIPWIRE, NOT the guarantee (see the class comment): reads release.yml as text.</summary>
    [Fact]
    public void The_release_workflow_signing_guard_ends_in_an_unconditional_exit_1_before_the_release_is_created()
    {
        var lines = File.ReadAllLines(Path.Combine(RawPassedScan.RepoRoot().FullName, ".github", "workflows", "release.yml"));
        var stepStart = new Regex(@"^\s*- name:\s*(?<n>.+?)\s*$");
        var guard = Array.FindIndex(lines, l => stepStart.Match(l) is { Success: true } m && m.Groups["n"].Value == "Signing guard (CI cannot sign)");
        var create = Array.FindIndex(lines, l => stepStart.Match(l) is { Success: true } m && m.Groups["n"].Value == "Create GitHub Release");
        Assert.True(guard >= 0, "release.yml has no step named 'Signing guard (CI cannot sign)'");
        Assert.True(create >= 0, "release.yml has no step named 'Create GitHub Release'");
        Assert.True(guard < create, "the signing guard step must come before 'Create GitHub Release'");

        var next = Array.FindIndex(lines, guard + 1, l => stepStart.IsMatch(l));
        var body = lines.Skip(guard + 1).Take((next < 0 ? lines.Length : next) - guard - 1).ToList();
        while (body.Count > 0 && (body[^1].Trim().Length == 0 || body[^1].TrimStart().StartsWith("#", StringComparison.Ordinal)))
            body.RemoveAt(body.Count - 1);

        Assert.DoesNotContain(body, l => Regex.IsMatch(l, @"^\s*(if|continue-on-error)\s*:"));
        var run = body.FindIndex(l => Regex.IsMatch(l, @"^\s*run:\s*\|\s*$"));
        Assert.True(run >= 0 && run + 1 < body.Count, "the signing guard step has no 'run: |' block");
        var indent = body[run + 1].Length - body[run + 1].TrimStart().Length;
        var last = body[^1];
        Assert.True(last.Trim() == "exit 1" && last.Length - last.TrimStart().Length == indent,
            $"the signing guard step must end in an unconditional 'exit 1' at the run block's own indentation; it ends: '{last}'");
    }

    // ── harness ──────────────────────────────────────────────────────────────────────────────────

    private FinishedRun RunInSandbox(string script, string args)
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var sb = ShipArtifactTests.NewSandboxRootFor("sqlt-paidpub-");
        try
        {
            Directory.CreateDirectory(Path.Combine(sb, "tools"));
            File.Copy(Path.Combine(root, script), Path.Combine(sb, script));
            // [Environment]::Exit, not exit: a dot-sourced exit ends only the stub and the caller runs on.
            File.WriteAllText(Path.Combine(sb, "tools", "release-scrub.ps1"), "[Environment]::Exit(" + PassedTheGuard + ")\r\n");
            var psi = new ProcessStartInfo("powershell.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = sb,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(Path.Combine(sb, script));
            foreach (var a in args.Split(' ', StringSplitOptions.RemoveEmptyEntries)) psi.ArgumentList.Add(a);
            var run = BoundedProcess.RunOrFail(psi, TimeSpan.FromSeconds(120), script + " " + args);
            _out.WriteLine($"{script} {args} -> exit {run.ExitCode}");
            _out.WriteLine(run.Output);
            return run;
        }
        finally
        {
            try { Directory.Delete(sb, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed record ProfileArg(string Text, bool Constant, int Line);
    private sealed record FileFacts(string File, List<string> Kinds, bool RetiredTop, string TopCondition, List<ProfileArg> ProfileArgs, List<string> ProfileParams);
    private sealed record ScanResult(int Scanned, List<string> ParseErrors, List<FileFacts> Files);

    private static readonly Lazy<ScanResult> Scan = new(RunScan);

    private static readonly Regex BuildArg = new(@"^([-/]p:)?SQLTriageProfile=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static List<ProfileArg> BuildArgs(FileFacts f) => f.ProfileArgs.Where(a => BuildArg.IsMatch(a.Text)).ToList();

    private static bool IsCommunityLiteral(ProfileArg a) =>
        a.Constant && Regex.IsMatch(a.Text, @"^([-/]p:)?SQLTriageProfile=community$", RegexOptions.CultureInvariant);

    private static string? VerdictProblem(FileFacts f, string verdict)
    {
        switch (verdict)
        {
            case RetiredTop:
                return f.RetiredTop ? null : "its first statement does not throw RETIRED";
            case DryRunOnly:
                if (!f.RetiredTop) return "its first statement does not throw RETIRED";
                return Regex.IsMatch(f.TopCondition, @"^\(?\s*-not\s+\$DryRun\s*\)?$", RegexOptions.IgnoreCase)
                    ? null : $"its first statement's condition is '{f.TopCondition}', not -not $DryRun";
            case CommunityLiteral:
                if (f.ProfileParams.Count > 0) return "it declares a profile parameter: " + string.Join(", ", f.ProfileParams);
                var args = BuildArgs(f);
                if (args.Count == 0) return "it passes no literal SQLTriageProfile=community build argument";
                var bad = args.Where(a => !IsCommunityLiteral(a)).Select(a => $"line {a.Line}: {a.Text}").ToList();
                return bad.Count == 0 ? null : "a SQLTriageProfile build argument is not the literal community: " + string.Join("; ", bad);
            default:
                return "unknown verdict " + verdict;
        }
    }

    private static ScanResult RunScan()
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var sb = ShipArtifactTests.NewSandboxRootFor("sqlt-paidpub-scan-");
        var scanner = Path.Combine(sb, "scan.ps1");
        File.WriteAllText(scanner, Scanner, new UTF8Encoding(false));
        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = root,
            StandardOutputEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scanner);
        psi.ArgumentList.Add("-Root");
        psi.ArgumentList.Add(root);
        var run = BoundedProcess.RunOrFail(psi, TimeSpan.FromSeconds(180), "the paid publisher census scanner");
        try { Directory.Delete(sb, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        Assert.True(run.ExitCode == 0, $"the census scanner exited {run.ExitCode}:\n{run.Output}");

        var json = JsonNode.Parse(run.Stdout.Trim().TrimStart('﻿'))!;
        List<string> Strings(JsonNode? n) => n is JsonArray a ? a.Select(x => x!.GetValue<string>()).ToList() : new List<string>();
        var files = new List<FileFacts>();
        foreach (var f in json["files"]!.AsArray())
        {
            var args = f!["profileArgs"] is JsonArray pa
                ? pa.Select(p => new ProfileArg(p!["text"]!.GetValue<string>(), p["constant"]!.GetValue<bool>(), p["line"]!.GetValue<int>())).ToList()
                : new List<ProfileArg>();
            files.Add(new FileFacts(f["file"]!.GetValue<string>(), Strings(f["kinds"]), f["retiredTop"]!.GetValue<bool>(),
                f["topCondition"]?.GetValue<string>() ?? "", args, Strings(f["profileParams"])));
        }
        return new ScanResult(json["scanned"]!.GetValue<int>(), Strings(json["parseErrors"]), files);
    }

    /// <summary>The census scanner. It reads the syntax tree (System.Management.Automation.Language), never text.</summary>
    private const string Scanner = """
param([Parameter(Mandatory)][string]$Root)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
function Get-Strings($ast) {
    $ast.FindAll({ param($n)
        $n -is [System.Management.Automation.Language.StringConstantExpressionAst] -or
        $n -is [System.Management.Automation.Language.ExpandableStringExpressionAst] }, $true)
}
function Test-HasConst($cmd, [string[]]$values) {
    foreach ($el in $cmd.CommandElements) {
        if ($el -is [System.Management.Automation.Language.StringConstantExpressionAst] -and ($values -contains $el.Value)) { return $true }
    }
    return $false
}
$eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
$files = @(& git -C $Root ls-files -- '*.ps1')
$gitExit = $LASTEXITCODE
$ErrorActionPreference = $eap
if ($gitExit -ne 0) { throw "git ls-files failed ($gitExit)" }
$scanned = 0; $parseErrors = @(); $info = @{}
foreach ($rel in $files) {
    $full = Join-Path $Root $rel
    if (-not (Test-Path -LiteralPath $full)) { continue }
    $tokens = $null; $errs = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($full, [ref]$tokens, [ref]$errs)
    $scanned++
    if ($errs.Count -gt 0) { $parseErrors += "$rel : $($errs[0].Message)" }
    $cmds = @($ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true))
    $sinks = @()
    # (a) gh / gh.exe with the constants release and create|upload
    foreach ($c in $cmds) {
        $name = $c.GetCommandName()
        if ($name -and @('gh', 'gh.exe') -contains $name.ToLowerInvariant() -and
            (Test-HasConst $c @('release')) -and (Test-HasConst $c @('create', 'upload'))) {
            $sinks += [pscustomobject]@{ kind = 'a'; line = $c.Extent.StartLineNumber }
        }
    }
    # (b) a call, with those constants, to a same-file function whose body runs gh with a splatted variable
    $wrappers = @()
    foreach ($f in @($ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true))) {
        $splatGh = @($f.Body.FindAll({ param($n)
            $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -and
            @('gh', 'gh.exe') -contains $n.GetCommandName().ToLowerInvariant() -and
            @($n.CommandElements | Where-Object { $_ -is [System.Management.Automation.Language.VariableExpressionAst] -and $_.Splatted }).Count -gt 0 }, $true))
        if ($splatGh.Count -gt 0) { $wrappers += $f.Name }
    }
    foreach ($c in $cmds) {
        $name = $c.GetCommandName()
        if ($name -and ($wrappers -contains $name) -and (Test-HasConst $c @('release')) -and (Test-HasConst $c @('create', 'upload'))) {
            $sinks += [pscustomobject]@{ kind = 'b'; line = $c.Extent.StartLineNumber }
        }
    }
    # invocations, for (c): the & or . operator, a script path as the command, or powershell/pwsh
    $invokes = @()
    foreach ($c in $cmds) {
        $name = $c.GetCommandName()
        $isShell = $name -and @('powershell', 'powershell.exe', 'pwsh', 'pwsh.exe') -contains $name.ToLowerInvariant()
        $isOp = $c.InvocationOperator -eq [System.Management.Automation.Language.TokenKind]::Ampersand -or
                $c.InvocationOperator -eq [System.Management.Automation.Language.TokenKind]::Dot
        $isPath = $name -and $name -match '\.ps1$'
        if (-not ($isShell -or $isOp -or $isPath)) { continue }
        foreach ($s in @(Get-Strings $c)) {
            if ($s.Value -match '(^|[\\/])([^\\/]+\.ps1)$') {
                $invokes += [pscustomobject]@{ target = $Matches[2]; line = $c.Extent.StartLineNumber }
            }
        }
    }
    # the first statement of the script body (after param) throws RETIRED, alone or as the first statement under an if
    $retiredTop = $false; $topCondition = ''
    if ($ast.EndBlock -and $ast.EndBlock.Statements.Count -gt 0) {
        $first = $ast.EndBlock.Statements[0]
        $throw = $null
        if ($first -is [System.Management.Automation.Language.ThrowStatementAst]) { $throw = $first }
        elseif ($first -is [System.Management.Automation.Language.IfStatementAst] -and $first.Clauses.Count -eq 1 -and
                -not $first.ElseClause -and $first.Clauses[0].Item2.Statements.Count -ge 1 -and
                $first.Clauses[0].Item2.Statements[0] -is [System.Management.Automation.Language.ThrowStatementAst]) {
            $throw = $first.Clauses[0].Item2.Statements[0]
            $topCondition = $first.Clauses[0].Item1.Extent.Text
        }
        if ($throw -and $throw.Pipeline -and $throw.Pipeline.Extent.Text -match 'RETIRED') { $retiredTop = $true }
    }
    $profileArgs = @(Get-Strings $ast | Where-Object { $_.Value -match 'SQLTriageProfile' } | ForEach-Object {
        [pscustomobject]@{
            text = $_.Value
            constant = (($_ -is [System.Management.Automation.Language.StringConstantExpressionAst]) -or
                        ($_ -is [System.Management.Automation.Language.ExpandableStringExpressionAst] -and $_.NestedExpressions.Count -eq 0))
            line = $_.Extent.StartLineNumber
        } })
    $profileParams = @()
    if ($ast.ParamBlock) { $profileParams = @($ast.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath } | Where-Object { $_ -match 'Profile' }) }
    $info[$rel] = [pscustomobject]@{
        file = $rel; leaf = (Split-Path -Leaf $rel); sinks = $sinks; invokes = $invokes
        retiredTop = $retiredTop; topCondition = $topCondition; profileArgs = $profileArgs; profileParams = $profileParams
    }
}
# (c) to a fixpoint: a file that invokes a sink script is a sink
$changed = $true
while ($changed) {
    $changed = $false
    $sinkLeaves = @($info.Values | Where-Object { @($_.sinks).Count -gt 0 } | ForEach-Object { $_.leaf.ToLowerInvariant() })
    foreach ($v in $info.Values) {
        if (@($v.sinks | Where-Object { $_.kind -eq 'c' }).Count -gt 0) { continue }
        $hit = @($v.invokes | Where-Object { $sinkLeaves -contains $_.target.ToLowerInvariant() -and $_.target.ToLowerInvariant() -ne $v.leaf.ToLowerInvariant() })
        if ($hit.Count -gt 0) {
            $v.sinks = @($v.sinks) + [pscustomobject]@{ kind = 'c'; line = $hit[0].line }
            $changed = $true
        }
    }
}
$out = [pscustomobject]@{
    scanned = $scanned
    parseErrors = @($parseErrors)
    files = @($info.Values | Where-Object { @($_.sinks).Count -gt 0 -or @($_.profileArgs).Count -gt 0 } | Sort-Object file | ForEach-Object {
        [pscustomobject]@{
            file = $_.file
            kinds = @($_.sinks | ForEach-Object { $_.kind } | Sort-Object -Unique)
            retiredTop = $_.retiredTop
            topCondition = $_.topCondition
            profileArgs = @($_.profileArgs)
            profileParams = @($_.profileParams)
        } })
}
$out | ConvertTo-Json -Depth 6 -Compress
""";
}
