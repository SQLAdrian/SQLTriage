/* In the name of God, the Merciful, the Compassionate */

using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using SQLTriage.Cli;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Cli;

/// <summary>
/// U8 C11.4 (SA-01). INVARIANT: every CLI path that reports a connection failure prints the FixHint's TheFix for the
/// CLI context. Both preflights return the hint; both consumers print through CliAuditHost.PreflightFailureLine.
/// The two socket rows open a real connection to an address that cannot answer (loopback port 1, and a .invalid host
/// name); nothing reaches any SQL Server. The certificate CLI text is asserted on FixHints with the factory's PROVED
/// certificate shape, since no local instance fails its certificate over shared memory.
/// </summary>
public class CliPreflightHintTests
{
    private readonly ITestOutputHelper _out;
    public CliPreflightHintTests(ITestOutputHelper output) => _out = output;

    private static SQLTriage.Data.Models.ServerConnection Conn()
    {
        var args = new AuditCliArgs { Servers = new[] { "x" } };
        var c = EphemeralConnectionFactory.Build(args);
        c.ConnectionTimeout = 2;
        return c;
    }

    [Theory]
    [InlineData("tcp:127.0.0.1,1")]
    [InlineData("tcp:sqltriage-no-such-host.invalid,1433")]
    public async Task PreflightAsync_returns_the_unreachable_hint(string server)
    {
        var conn = Conn();
        var (ok, error, hint) = await EphemeralConnectionFactory.PreflightAsync(conn, server, CancellationToken.None);

        _out.WriteLine($"{server}: ok={ok} hint={hint?.Kind} number={ShapeOf(conn, server)} error={error}");
        ok.Should().BeFalse();
        hint.Should().NotBeNull("the failure shape must be in the FixHints table: {0}", error);
        hint!.Kind.Should().Be(FixHintKind.ServerUnreachable);
        CliAuditHost.PreflightFailureLine(server, error, hint).Should().Contain(hint.TheFix);
    }

    /// <summary>The raw shape, printed so a red row says which number the table lacks.</summary>
    private static string ShapeOf(SQLTriage.Data.Models.ServerConnection conn, string server)
    {
        try
        {
            using var c = new SqlConnection(conn.GetConnectionString(server, "master"));
            c.Open();
            return "opened";
        }
        catch (SqlException ex) { return $"{ex.Number} class={ex.Class} inner={ex.InnerException?.GetType().Name}/{(ex.InnerException as Win32Exception)?.NativeErrorCode}"; }
        catch (Exception ex) { return ex.GetType().Name; }
    }

    [Fact]
    public async Task PreflightWithIdentityAsync_returns_the_hint_too()
    {
        var (ok, error, identity, hint) = await EphemeralConnectionFactory.PreflightWithIdentityAsync(Conn(), "tcp:127.0.0.1,1", CancellationToken.None);

        ok.Should().BeFalse();
        identity.Should().BeNull();
        error.Should().NotBeNullOrEmpty();
        hint.Should().NotBeNull("the failure shape must be in the FixHints table: {0}", error);
        hint!.Kind.Should().Be(FixHintKind.ServerUnreachable);
    }

    [Fact]
    public void The_cli_certificate_failure_line_names_the_flag()
    {
        var certEx = SqlExceptionTestFactory.CreateWithInner(FixHints.UntrustedRootCode, 1, new Win32Exception(FixHints.UntrustedRootCode));
        var hint = FixHints.For(certEx, FixContext.Cli);

        var line = CliAuditHost.PreflightFailureLine(@".\NEW2022", certEx.Message, hint);
        line.Should().StartWith(@"ERROR: [.\NEW2022] connection/auth preflight FAILED: ");
        line.Should().Contain("--trust-server-certificate");
    }

    [Fact]
    public void A_failure_with_no_hint_prints_the_old_line_exactly()
    {
        CliAuditHost.PreflightFailureLine("s", "boom", null)
            .Should().Be("ERROR: [s] connection/auth preflight FAILED: boom");
    }
}
