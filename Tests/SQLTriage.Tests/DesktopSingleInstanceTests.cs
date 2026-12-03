/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// INV-4 (lane desktop-service-folder-hang, 2026-10-09): one desktop window per install folder; the headless host
/// is exempt. This class holds the behaviour halves: the NAME derivation, and the claim's own behaviour in-process
/// (the second claim on one folder is refused, another folder is not). The IL halves (one shared folder hash; the
/// ORDER in <c>Program.Main</c>) are in <c>DesktopSingleInstanceIlCensusTests</c>. The cross-PROCESS behaviour (the
/// second launch exits and the first window comes forward) is proved live in the lane's evidence folder.
/// </summary>
public sealed class DesktopSingleInstanceTests
{
    private readonly ITestOutputHelper _out;
    public DesktopSingleInstanceTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void The_folder_key_is_the_audit_lock_derivation_and_ignores_case_and_spelling()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SQLTriage-SI-Key");
        var expected = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(Path.GetFullPath(dir).ToLowerInvariant())), 0, 8);
        Assert.Equal(expected, InstallFolderKey.Of(dir));
        Assert.Equal(16, expected.Length);
        Assert.Equal(InstallFolderKey.Of(dir), InstallFolderKey.Of(dir.ToUpperInvariant()));
        Assert.Equal(InstallFolderKey.Of(dir), InstallFolderKey.Of(Path.Combine(dir, "sub", "..")));
        Assert.NotEqual(InstallFolderKey.Of(dir), InstallFolderKey.Of(dir + "-other"));
    }

    [Fact]
    public void The_desktop_names_are_session_local_and_keyed_on_the_install_folder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SQLTriage-SI-Name");
        var key = InstallFolderKey.Of(dir);
        Assert.Equal($@"Local\SQLTriage.Desktop.{key}", DesktopSingleInstance.MutexName(dir));
        Assert.Equal($@"Local\SQLTriage.Desktop.{key}.Activate", DesktopSingleInstance.ActivateEventName(dir));
    }

    [Fact]
    public void A_second_claim_on_one_folder_is_refused_and_another_folder_is_not()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SQLTriage-SI-" + Guid.NewGuid().ToString("N"));
        var other = dir + "-b";
        Assert.True(DesktopSingleInstance.ClaimOrSignal(dir));
        Assert.False(DesktopSingleInstance.ClaimOrSignal(dir));
        Assert.False(DesktopSingleInstance.ClaimOrSignal(dir.ToUpperInvariant()));
        Assert.True(DesktopSingleInstance.ClaimOrSignal(other));
    }
}
