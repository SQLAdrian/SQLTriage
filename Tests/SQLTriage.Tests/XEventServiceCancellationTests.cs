/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class XEventServiceCancellationTests
{
    [Fact]
    public async Task GetSessionsAsync_throws_OperationCanceledException_immediately_when_token_is_canceled_without_warning_log()
    {
        var log = new SqldbaUploadTestKit.RecordingLogger<XEventService>();
        var svc = new XEventService(log, connectionManager: null!);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var sw = Stopwatch.StartNew();
        Func<Task> act = () => svc.GetSessionsAsync("Server=127.0.0.1,1;Encrypt=False;Connect Timeout=5", cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        sw.Stop();

        sw.ElapsedMilliseconds.Should().BeLessThan(1000);
        log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning,
            "a caller-initiated cancellation must not log a ReadFailed warning");
    }

    /// <summary>
    /// Tripwire: verifies Pages/XEvents.razor implements IDisposable, forwards cts.Token to GetSessionsAsync,
    /// and guards stale generation results after server switches.
    /// </summary>
    [Fact]
    public void XEvents_razor_cancels_in_flight_loads_and_implements_IDisposable_tripwire()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "XEvents.razor");
        var markup = File.ReadAllText(path);
        markup.Should().Contain("@implements System.IDisposable");
        // K5 (lane antigravity-waves-1-7-land, stage A2 wave 2): the load passes its own token as a LOCAL captured before the
        // first await, because the finally disposes the source; until then the needle was `cts.Token` at the call.
        markup.Should().Contain("var ct = cts.Token;");
        markup.Should().Contain("XEventSvc.GetSessionsAsync(connString, ct)");
        markup.Should().Contain("CancelInFlightLoad()");
        markup.Should().Contain("myGen != _loadGen");
    }
}
