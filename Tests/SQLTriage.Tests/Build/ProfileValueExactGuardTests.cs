/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace SQLTriage.Tests.Build;

/// <summary>
/// INVARIANT (lane bundle-community-public-download A2, 2026-12-02): <b>a build whose SQLTriageProfile is not EXACTLY
/// <c>full</c> or <c>community</c> is refused</b> with SQLT0901 by clause (d) of the target
/// <c>SQLTriagePrivateBoundaryGuard</c> in buildprofile.targets (it runs BeforeTargets CoreCompile). Unset means full.
///
/// <para>BEHAVIOUR: each shape runs the guard target alone, <c>dotnet msbuild SQLTriage.csproj
/// -t:SQLTriagePrivateBoundaryGuard -p:SQLTriageProfile=&lt;value&gt;</c> (no compile; <c>-getProperty</c> runs no target
/// and would show every bad value green). The structural half is
/// PrivateModuleBoundaryCensusTests.The_boundary_guard_refuses_a_profile_that_is_not_exactly_full_or_community.</para>
///
/// <para>An explicit empty <c>-p:SQLTriageProfile=</c> is a global property MSBuild keeps empty (the default at the top
/// of buildprofile.targets cannot override it), so it is refused too (measured 2026-12-02).</para>
/// </summary>
public sealed class ProfileValueExactGuardTests
{
    /// <summary>value (null = not passed), expected exit code.</summary>
    public static IEnumerable<object?[]> Shapes() => new[]
    {
        new object?[] { "full", 0 },
        new object?[] { "community", 0 },
        new object?[] { null, 0 },
        new object?[] { "Community", 1 },
        new object?[] { "FULL", 1 },
        new object?[] { "community ", 1 },
        new object?[] { " full", 1 },
        new object?[] { "free", 1 },
        new object?[] { "private", 1 },
        new object?[] { "full+private", 1 },
        new object?[] { "", 1 },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void The_guard_builds_only_an_exact_profile(string? value, int expectedExit)
    {
        var root = RawPassedScan.RepoRoot().FullName;
        var csproj = Path.Combine(root, "SQLTriage.csproj");
        Assert.True(File.Exists(csproj), csproj + " is missing (fail-closed)");

        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var psi = new ProcessStartInfo(!string.IsNullOrEmpty(host) && File.Exists(host) ? host : "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = root,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "msbuild", csproj, "-t:SQLTriagePrivateBoundaryGuard", "-nologo", "-nodeReuse:false" })
            psi.ArgumentList.Add(a);
        if (value is not null) psi.ArgumentList.Add("-p:SQLTriageProfile=" + value);
        // The test host inherits the outer build's MSBuild variables and may carry a profile; a clean run must not.
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)
                     || k.Equals("SQLTriageProfile", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(key);
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        var shown = value is null ? "(unset)" : "[" + value + "]";
        var run = BoundedProcess.Run(psi, TimeSpan.FromSeconds(180), "dotnet msbuild -t:SQLTriagePrivateBoundaryGuard " + shown).OrFail();
        var output = run.Stdout + run.Stderr;
        Assert.True(run.ExitCode == expectedExit,
            $"profile {shown}: exit {run.ExitCode}, expected {expectedExit}.{Environment.NewLine}{output}");
        if (expectedExit != 0)
        {
            Assert.Contains("SQLT0901", output, StringComparison.Ordinal);
            Assert.Contains("SQLTriageProfile is [" + value + "]", output, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("SQLT0901", output, StringComparison.Ordinal);
        }
    }
}
