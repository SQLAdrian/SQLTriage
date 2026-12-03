/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// INVARIANT (guarded by SQLTriage.Tests.Build.InstallerExecFailsBuildTests):
// - INV-1: In the BuildInstaller target of SQLTriage.csproj, every <Exec> whose failure means the
//   installer is missing, stale, or built from the wrong version ($(IsccExe) or write-version-iss.ps1)
//   is NOT marked ContinueOnError="true". Its failure fails the Release publish.
// - INV-2: The absent-iscc path is unchanged: every such <Exec> keeps Condition="'$(IsccExe)' != ''",
//   and the "iscc.exe not found" <Message> with Condition="'$(IsccExe)' == ''" remains present.
// - INV-3: This census reads SQLTriage.csproj as XML (XDocument structure, never a text regex), fails
//   when it finds fewer than 2 such <Exec> elements in BuildInstaller, and fails when any of them has
//   ContinueOnError equal to "true" (case-insensitive).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace SQLTriage.Tests.Build;

public class InstallerExecFailsBuildTests
{
    private static string CsprojPath() =>
        Path.Combine(RawPassedScan.RepoRoot().FullName, "SQLTriage.csproj");

    private static XElement BuildInstallerTarget()
    {
        Assert.True(File.Exists(CsprojPath()), "SQLTriage.csproj not found at " + CsprojPath());
        var doc = XDocument.Load(CsprojPath());
        var matches = doc.Descendants("Target")
            .Where(t => string.Equals(
                t.Attribute("Name")?.Value,
                "BuildInstaller",
                StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.True(matches.Count == 1,
            "expected a single <Target Name=\"BuildInstaller\"> in SQLTriage.csproj, found " + matches.Count);
        return matches[0];
    }

    private static bool IsInstallerExec(XElement exec)
    {
        var cmd = exec.Attribute("Command")?.Value ?? "";
        return cmd.Contains("$(IsccExe)", StringComparison.OrdinalIgnoreCase)
            || cmd.Contains("write-version-iss.ps1", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Installer_execs_in_BuildInstaller_do_not_continue_on_error()
    {
        var target = BuildInstallerTarget();
        var installerExecs = target.Elements("Exec")
            .Where(IsInstallerExec)
            .ToList();

        Assert.True(installerExecs.Count >= 2,
            "expected at least 2 installer <Exec> elements ($(IsccExe) and write-version-iss.ps1) inside "
            + "Target Name=\"BuildInstaller\", found " + installerExecs.Count
            + " (a reader that finds fewer than 2 must not pass vacuously).");

        var continuing = installerExecs
            .Where(e => string.Equals(
                (e.Attribute("ContinueOnError")?.Value ?? "").Trim(),
                "true",
                StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Attribute("Command")?.Value ?? "(no Command)")
            .ToList();

        Assert.True(continuing.Count == 0,
            "BuildInstaller has " + continuing.Count + " installer <Exec> element(s) with ContinueOnError=\"true\": "
            + string.Join(" | ", continuing));
    }

    [Fact]
    public void Absent_iscc_guards_and_skip_message_remain_intact()
    {
        var target = BuildInstallerTarget();
        var installerExecs = target.Elements("Exec")
            .Where(IsInstallerExec)
            .ToList();

        Assert.True(installerExecs.Count >= 2,
            "expected at least 2 installer <Exec> elements inside BuildInstaller, found " + installerExecs.Count);

        foreach (var exec in installerExecs)
        {
            var cond = (exec.Attribute("Condition")?.Value ?? "").Trim();
            Assert.Equal("'$(IsccExe)' != ''", cond);
        }

        var skipMessages = target.Elements("Message")
            .Where(m => string.Equals(
                            (m.Attribute("Condition")?.Value ?? "").Trim(),
                            "'$(IsccExe)' == ''",
                            StringComparison.Ordinal)
                        && (m.Attribute("Text")?.Value ?? "").Contains(
                            "iscc.exe not found",
                            StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.True(skipMessages.Count >= 1,
            "BuildInstaller is missing the absent-iscc <Message> with Condition=\"'$(IsccExe)' == ''\" and Text containing 'iscc.exe not found'.");
    }
}
