/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// The ServiceOwnership invariant (U8 stage-3 gate finding G2-10): a SQLTriage copy acts only on a service whose binary is
/// its own exe, and refuses CLOSED otherwise. Pure logic plus the CLI uninstall path through its seam: no test here runs
/// sc.exe or touches any real service. The page half is Gated/ServiceManagementOwnershipRenderTests (full profile).
/// </summary>
public sealed class ServiceOwnershipTests
{
    private const string Mine = @"C:\Lanes\copy\SQLTriage.exe";
    private const string Live = "\"C:\\SQLTriage-Service\\SQLTriage.exe\" --service";

    // Captured read-only from `sc qc SQLTriage` on the dev box, 2026-10-11 (the live install).
    private const string RealScQc =
        "[SC] QueryServiceConfig SUCCESS\r\n\r\nSERVICE_NAME: SQLTriage\r\n" +
        "        TYPE               : 10  WIN32_OWN_PROCESS\r\n" +
        "        START_TYPE         : 2   AUTO_START\r\n" +
        "        ERROR_CONTROL      : 1   NORMAL\r\n" +
        "        BINARY_PATH_NAME   : \"C:\\SQLTriage-Service\\SQLTriage.exe\" --service\r\n" +
        "        LOAD_ORDER_GROUP   :\r\n" +
        "        TAG                : 0\r\n" +
        "        DISPLAY_NAME       : SQLTriage\r\n" +
        "        DEPENDENCIES       :\r\n" +
        "        SERVICE_START_NAME : NT SERVICE\\SQLTriage\r\n";

    [Theory]
    [InlineData("\"C:\\Program Files\\SQLTriage\\SQLTriage.exe\" --service", @"C:\Program Files\SQLTriage\SQLTriage.exe")]
    [InlineData("C:\\SQLTriage\\SQLTriage.exe --service", @"C:\SQLTriage\SQLTriage.exe")]
    [InlineData("C:\\SQLTriage\\SQLTriage.exe", @"C:\SQLTriage\SQLTriage.exe")]
    [InlineData("C:\\SQLTriage\\SQLTRIAGE.EXE --service", @"C:\SQLTriage\SQLTRIAGE.EXE")]
    [InlineData("  \"C:\\x\\SQLTriage.exe\"  ", @"C:\x\SQLTriage.exe")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("\"unterminated", null)]
    [InlineData("\"\" --service", null)]
    [InlineData("C:\\no-exe-here\\binary --service", null)]
    [InlineData("C:\\my.exes\\SQLTriage.exe --service", @"C:\my.exes\SQLTriage.exe")]   // ".exe" inside a folder name
    [InlineData("C:\\a\\x.exe2\\y.exe --service", @"C:\a\x.exe2\y.exe")]               // gate G-1
    public void ExtractExePath_invertsBuildBinaryPath(string? imagePath, string? expected) =>
        Assert.Equal(expected, ServiceOwnership.ExtractExePath(imagePath));

    [Fact]
    public void ExtractExePath_roundTripsTheInstallersOwnFormat() =>
        Assert.Equal(Mine, ServiceOwnership.ExtractExePath(Win32ServiceInstaller.BuildBinaryPath(Mine)));

    [Theory]
    [InlineData("\"C:\\Lanes\\copy\\SQLTriage.exe\" --service", true)]
    [InlineData("\"c:\\lanes\\COPY\\sqltriage.exe\" --service", true)]           // case-insensitive
    [InlineData("\"C:\\Lanes\\other\\..\\copy\\SQLTriage.exe\" --service", true)] // normalised
    [InlineData(Live, false)]                                                   // the live install, seen from a copy
    [InlineData("\"C:\\Lanes\\copy\\SQLTriage.exe.bak\" --service", false)]
    [InlineData("C:\\Lanes\\copy\\SQLTriage.exe2\\other.exe --service", false)]  // gate G-1: unquoted, not cut at the first .exe
    [InlineData(null, false)]                                                   // fails closed
    [InlineData("garbage", false)]
    public void IsThisExe_comparesFullNormalisedPaths(string? imagePath, bool expected) =>
        Assert.Equal(expected, ServiceOwnership.IsThisExe(imagePath, Mine));

    [Fact]
    public void IsThisExe_withNoExePathOfOurOwn_isFalse() =>
        Assert.False(ServiceOwnership.IsThisExe("\"C:\\x\\SQLTriage.exe\"", null));

    [Fact]
    public void MayControl_notInstalled_allowsInstall_butInstalledAndUnreadable_refuses()
    {
        Assert.True(ServiceOwnership.MayControl(new ServiceSnapshot(false, false, null, null), Mine));
        Assert.False(ServiceOwnership.MayControl(new ServiceSnapshot(true, true, null, null), Mine));
        Assert.False(ServiceOwnership.MayControl(new ServiceSnapshot(true, true, null, Live), Mine));
        Assert.True(ServiceOwnership.MayControl(new ServiceSnapshot(true, false, null, Win32ServiceInstaller.BuildBinaryPath(Mine)), Mine));
    }

    [Fact]
    public void ParseBinaryPathFromScQc_readsTheRealOutput_splittingOnTheFirstColonOnly()
    {
        var path = ServiceOwnership.ParseBinaryPathFromScQc(RealScQc);
        Assert.Equal(Live, path);
        Assert.Equal(@"C:\SQLTriage-Service\SQLTriage.exe", ServiceOwnership.ExtractExePath(path));
        Assert.Null(ServiceOwnership.ParseBinaryPathFromScQc(
            "[SC] OpenService FAILED 1060:\r\n\r\nThe specified service does not exist as an installed service.\r\n"));
        Assert.Null(ServiceOwnership.ParseBinaryPathFromScQc(null));
    }

    [Fact]
    public void RefusalMessage_namesTheInstalledPath()
    {
        Assert.Equal(@"This service runs from C:\SQLTriage-Service\SQLTriage.exe; manage it from that install.",
            ServiceOwnership.RefusalMessage(Live));
        Assert.Equal("This service runs from an unknown location; manage it from that install.",
            ServiceOwnership.RefusalMessage(null));
    }

    [Theory]
    [InlineData(Live)]   // another install
    [InlineData(null)]   // installed, path unreadable
    public void UninstallService_onAServiceThatIsNotOurs_refusesBeforeAnyScVerb(string? imagePath)
    {
        var calls = new List<string>();
        var code = WindowsServiceHost.UninstallService(new ServiceSnapshot(true, true, null, imagePath), Mine,
            a => { calls.Add(a); return (0, ""); }, _ => { });
        Assert.NotEqual(0, code);
        Assert.Empty(calls);
    }

    [Fact]
    public void UninstallService_onOurOwnService_stopsThenDeletes()
    {
        var calls = new List<string>();
        var code = WindowsServiceHost.UninstallService(
            new ServiceSnapshot(true, true, null, Win32ServiceInstaller.BuildBinaryPath(Mine)), Mine,
            a => { calls.Add(a); return (0, ""); }, _ => { });
        Assert.Equal(0, code);
        Assert.Equal(new[] { $"stop \"{WindowsServiceHost.ServiceName}\"", $"delete \"{WindowsServiceHost.ServiceName}\"" }, calls);
    }

    [Fact]
    public void UninstallService_notInstalled_stillRunsDelete_soScReportsWhyHonestly()
    {
        var calls = new List<string>();
        WindowsServiceHost.UninstallService(new ServiceSnapshot(false, false, null, null), Mine,
            a => { calls.Add(a); return (1060, "does not exist"); }, _ => { });
        Assert.Contains($"delete \"{WindowsServiceHost.ServiceName}\"", calls);
    }
}
