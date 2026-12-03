/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using SQLTriage.Cli;
using SQLTriage.Data;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// K5 (lane antigravity-waves-1-7-land, stage A2, group d4): a cancelled read is not a failure, exercised through
/// product code at the sites of this group a test can reach with no server. The whole set is enumerated by
/// <c>CancelledReadLoggedAsFailureCensusTests</c>; these rows prove the behaviour at three of its sites.
///
/// <para>Nothing here reaches a SQL Server: the by-server probe is opened through its internal seam, and the other
/// two calls are made with a token that is already cancelled, which ends the open before it starts.</para>
/// </summary>
public class DataRootCancelledReadTests
{
    private sealed class CapturingLogger : ILogger<DatabaseAvailabilityService>
    {
        public readonly List<(LogLevel Level, string Text)> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception)));
    }

    private static CancellationToken Cancelled()
    {
        var cts = new CancellationTokenSource();
        cts.Cancel();
        return cts.Token;
    }

    private static (DatabaseAvailabilityService Svc, CapturingLogger Log) Make()
    {
        var log = new CapturingLogger();
        return (new DatabaseAvailabilityService(new SqlServerConnectionFactory((string?)null), null, log), log);
    }

    /// <summary>Shape row: token cancelled x OperationCanceledException -> quiet. Before, the probe's catch noted a
    /// probe failure (a Debug line "probe failed") for a caller who had left.</summary>
    [Fact]
    public async Task A_cancelled_by_server_probe_answers_not_found_and_notes_no_probe_failure()
    {
        var (svc, log) = Make();
        svc.OpenProbeAsync = (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; };

        (await svc.DatabaseExistsOnServerAsync("srv", "db", Cancelled())).Should().BeFalse();

        log.Lines.Should().BeEmpty("a cancelled probe is the caller leaving, not a probe failure");
    }

    /// <summary>Shape row: token cancelled x a real failure that coincided -> quiet, plus ONE Debug line naming the
    /// type (CancellationClassifier.LogCoincident), never "probe failed" and never a Warning.</summary>
    [Fact]
    public async Task A_real_failure_under_a_cancelled_token_leaves_one_debug_line_naming_its_type()
    {
        var (svc, log) = Make();
        svc.OpenProbeAsync = (_, _) => throw new InvalidOperationException("the connection was closed");

        (await svc.DatabaseExistsOnServerAsync("srv", "db", Cancelled())).Should().BeFalse();

        var line = log.Lines.Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Debug);
        line.Text.Should().Contain("InvalidOperationException").And.NotContain("probe failed");
    }

    /// <summary>The same failure with the token NOT cancelled is still a noted probe failure (the guard is narrow).</summary>
    [Fact]
    public async Task A_real_failure_with_a_live_token_is_still_noted_as_a_probe_failure()
    {
        var (svc, log) = Make();
        svc.OpenProbeAsync = (_, _) => throw new InvalidOperationException("the connection was closed");

        (await svc.DatabaseExistsOnServerAsync("srv", "db", CancellationToken.None)).Should().BeFalse();

        log.Lines.Should().ContainSingle().Which.Text.Should().Contain("probe failed");
    }

    /// <summary>Before, the "not found" of a probe the caller abandoned was cached for the lifetime of the service,
    /// so the database stayed "absent" until the connections changed.</summary>
    [Fact]
    public async Task A_cancelled_any_server_probe_is_not_cached_as_not_found()
    {
        var (svc, _) = Make();

        (await svc.DatabaseExistsAsync("SQLWATCH", Cancelled())).Should().BeFalse();

        var cache = (Dictionary<string, bool>)typeof(DatabaseAvailabilityService)
            .GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(svc)!;
        cache.Should().BeEmpty("a cancelled probe is not an answer, so there is nothing to cache");
    }

    private static SQLTriage.Data.Models.ServerConnection CliConnection()
    {
        var c = EphemeralConnectionFactory.Build(new AuditCliArgs { Servers = new[] { "x" } });
        c.ConnectionTimeout = 2;
        return c;
    }

    /// <summary>Before, a cancelled preflight came back as (false, message, hint): "server unreachable", exit code 2.
    /// Now the cancellation goes to the caller. Any exception type is accepted: what the row forbids is the failure
    /// tuple. The address is loopback port 1 and the token is already cancelled, so nothing is contacted.</summary>
    [Fact]
    public async Task A_cancelled_cli_preflight_is_not_reported_as_an_unreachable_server()
    {
        await Assert.ThrowsAnyAsync<Exception>(
            () => EphemeralConnectionFactory.PreflightAsync(CliConnection(), "tcp:127.0.0.1,1", Cancelled()));
        await Assert.ThrowsAnyAsync<Exception>(
            () => EphemeralConnectionFactory.PreflightWithIdentityAsync(CliConnection(), "tcp:127.0.0.1,1", Cancelled()));
    }
}
