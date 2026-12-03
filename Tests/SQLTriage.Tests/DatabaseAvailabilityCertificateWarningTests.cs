/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// U8 C10.7 + SB-18: DatabaseExistsOnServerAsync no longer auto-trusts loopback; it follows the server's record or the
/// one unregistered fallback (certificate validated). A certificate failure still answers "not found" to the caller,
/// but is logged ONCE per server per process at Warning instead of vanishing. The probe's open is replaced through
/// the internal seam, so nothing reaches any server.
/// </summary>
public class DatabaseAvailabilityCertificateWarningTests
{
    private sealed class CapturingLogger : ILogger<DatabaseAvailabilityService>
    {
        public readonly List<(LogLevel Level, string Text)> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception)));
    }

    private static (DatabaseAvailabilityService Svc, CapturingLogger Log, List<string> Opened) Make(Exception toThrow)
    {
        var log = new CapturingLogger();
        var svc = new DatabaseAvailabilityService(new SqlServerConnectionFactory((string?)null), null, log);
        var opened = new List<string>();
        svc.OpenProbeAsync = (conn, _) => { opened.Add(conn.ConnectionString); throw toThrow; };
        return (svc, log, opened);
    }

    [Fact]
    public async Task A_certificate_failure_returns_false_and_warns_exactly_once_across_two_calls()
    {
        var certEx = SqlExceptionTestFactory.CreateWithInner(FixHints.UntrustedRootCode, 1, new Win32Exception(FixHints.UntrustedRootCode));
        var (svc, log, opened) = Make(certEx);

        (await svc.DatabaseExistsOnServerAsync(@".\NEW2022", "SQLWATCH")).Should().BeFalse();
        (await svc.DatabaseExistsOnServerAsync(@".\NEW2022", "SQLWATCH")).Should().BeFalse();

        opened.Should().HaveCount(2, "a failure is not cached, so the second call probes again");
        var warnings = log.Lines.Where(l => l.Level == LogLevel.Warning).ToList();
        warnings.Should().HaveCount(1);
        warnings[0].Text.Should().Be(@"[DbAvailability] .\NEW2022: The server's certificate is not issued by an authority this computer trusts (often a self-signed certificate).");
    }

    [Fact]
    public async Task A_non_certificate_failure_is_debug_only()
    {
        var (svc, log, _) = Make(SqlExceptionTestFactory.Create(-1, 20, 0, 0, "srv", "x"));

        (await svc.DatabaseExistsOnServerAsync("srv", "db")).Should().BeFalse();
        log.Lines.Should().NotContain(l => l.Level >= LogLevel.Warning);
        log.Lines.Should().Contain(l => l.Level == LogLevel.Debug);
    }

    [Fact]
    public async Task An_unregistered_loopback_server_validates_the_certificate()
    {
        // Loopback used to get TrustServerCertificate=true silently (IsLoopback). Now: the one fallback record.
        var (svc, _, opened) = Make(new InvalidOperationException("stop"));
        await svc.DatabaseExistsOnServerAsync(".", "master");

        var b = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(opened.Single());
        b.TrustServerCertificate.Should().BeFalse();
        b.IntegratedSecurity.Should().BeTrue();
        b.DataSource.Should().Be(".");
    }
}
