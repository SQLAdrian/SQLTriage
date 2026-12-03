/* In the name of God, the Merciful, the Compassionate */

using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// T17 (lane service-first-U3, INV-M1, ledger row 10). Service install fails loudly when Windows refuses to set
/// restart-on-failure: <see cref="WindowsServiceHost.RecoveryPolicyReport"/> is null only on success, and otherwise
/// names the consequence and the fix. The live proof is <c>sc qfailure SQLTriage</c> after a real install (gap G3-9).
/// </summary>
public sealed class ServiceRecoveryPolicyTests
{
    [Fact]
    public void Success_saysNothing()
        => Assert.Null(WindowsServiceHost.RecoveryPolicyReport(0, ""));

    [Theory]
    [InlineData(5, "[SC] ChangeServiceConfig2 FAILED 5: Access is denied.")]
    [InlineData(1060, "")]
    public void ARefusal_namesTheConsequenceAndTheFix(int exitCode, string output)
    {
        var report = WindowsServiceHost.RecoveryPolicyReport(exitCode, output);
        Assert.NotNull(report);
        Assert.Contains("no alerts will be sent", report);
        Assert.Contains("sc failure \"SQLTriage\" reset= 86400 actions= restart/60000/restart/60000/restart/60000", report);
    }
}
