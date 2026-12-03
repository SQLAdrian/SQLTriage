/* In the name of God, the Merciful, the Compassionate */

using FluentAssertions;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// U8 C10.8 (INV-8g, SB-17): every dbatools run sets sql.connection.trustcert from the target record, BOTH ways, so a
/// value an operator once persisted with Register-DbatoolsConfig can never trust a server its record does not trust;
/// sql.connection.encrypt is never set (TrustServerCertificateCensusTests holds that over the whole assembly).
/// </summary>
public class PowerShellServiceScriptTests
{
    [Fact]
    public void Trustcert_is_set_false_when_the_record_does_not_trust()
    {
        var line = PowerShellService.DbatoolsTrustLine(trustServerCertificate: false);
        line.Should().Be("try { Set-DbatoolsConfig -FullName sql.connection.trustcert -Value $false -ErrorAction Stop } catch {}");
    }

    [Fact]
    public void Trustcert_is_set_true_only_when_the_record_trusts()
    {
        PowerShellService.DbatoolsTrustLine(trustServerCertificate: true)
            .Should().Be("try { Set-DbatoolsConfig -FullName sql.connection.trustcert -Value $true -ErrorAction Stop } catch {}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_line_never_touches_encryption(bool trust)
    {
        PowerShellService.DbatoolsTrustLine(trust).Should().NotContainEquivalentOf("encrypt");
    }
}
