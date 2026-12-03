/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.ComponentModel;
using System.IO;
using System.Security.Authentication;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Pages;
using Xunit;

namespace SQLTriage.Tests;

public sealed class LiveTimelineGapFixHintTests
{
    private static SqlException Sql(int number, string message = "x") =>
        SqlExceptionTestFactory.Create(number, errorClass: 14, state: 1, lineNumber: 0, server: "srv", message: message);

    [Theory]
    [InlineData(AuthenticationTypes.SqlServer, "Check the login name and password")]
    [InlineData(AuthenticationTypes.Windows, "Check that this Windows account has a login on the server")]
    [InlineData(null, "Check the login name, the authentication type")]
    public void Login_failure_18456_renders_FixHint_tailored_to_auth_type(string? authType, string expectedFixPhrase)
    {
        var (reason, errNum, denied) = LiveSessionSampler.GapInfoOf(Sql(18456));
        reason.Should().Be(LiveGapReason.Login);
        errNum.Should().Be(18456);
        denied.Should().BeFalse();

        var sample = LiveSampleMath.Gap("SQL01", 5, DateTime.UtcNow, reason, errNum, denied);
        var banner = SessionsTimeline.FormatGapBanner(sample, authType);
        var hint = FixHints.ForSqlErrorNumber(18456, FixContext.CheckRun, authType)!;
        banner.Should().Be($"Not read this tick: {hint.WhatHappened} {hint.TheFix}");
        banner.Should().Contain(expectedFixPhrase);
    }

    [Fact]
    public void Inner_certificate_errors_surface_FixHint_through_GapInfoOf()
    {
        var authWrapped = new InvalidOperationException("outer", new AuthenticationException("cert bad"));
        var authInfo = LiveSessionSampler.GapInfoOf(authWrapped);
        authInfo.ErrorNumber.Should().Be(FixHints.UntrustedRootCode);
        authInfo.ServerStateDenied.Should().BeFalse();
        var authSample = LiveSampleMath.Gap("SQL01", 5, DateTime.UtcNow, authInfo.Reason, authInfo.ErrorNumber, authInfo.ServerStateDenied);
        SessionsTimeline.FormatGapBanner(authSample).Should().Contain("certificate is not issued by an authority this computer trusts");

        var win32Untrusted = SqlExceptionTestFactory.CreateWithInner(0, 1, new Win32Exception(FixHints.UntrustedRootCode));
        var winInfo = LiveSessionSampler.GapInfoOf(win32Untrusted);
        winInfo.ErrorNumber.Should().Be(FixHints.UntrustedRootCode);

        var wrongPrincipal = SqlExceptionTestFactory.CreateWithInner(0, 1, new Win32Exception(FixHints.WrongPrincipalCode));
        var mismatchInfo = LiveSessionSampler.GapInfoOf(wrongPrincipal);
        mismatchInfo.ErrorNumber.Should().Be(FixHints.WrongPrincipalCode);
        var mismatchSample = LiveSampleMath.Gap("SQL01", 5, DateTime.UtcNow, mismatchInfo.Reason, mismatchInfo.ErrorNumber, mismatchInfo.ServerStateDenied);
        SessionsTimeline.FormatGapBanner(mismatchSample).Should().Contain("certificate names a different computer");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(53)]
    public void Network_sql_codes_surface_ServerUnreachable_FixHint(int sqlNumber)
    {
        var (reason, errNum, denied) = LiveSessionSampler.GapInfoOf(Sql(sqlNumber));
        errNum.Should().Be(sqlNumber);
        var sample = LiveSampleMath.Gap("SQL01", 5, DateTime.UtcNow, reason, errNum, denied);
        SessionsTimeline.FormatGapBanner(sample).Should().Contain("SQLTriage could not reach the server.");
    }

    /// <summary>
    /// W2-01 (K8, lane antigravity-waves-1-7-land). Number -2 is BOTH a connect timeout and a command timeout
    /// (FixHints.cs, the -2 note). The live sampler's batch runs on a connection that is ALREADY OPEN with its own
    /// CommandTimeout, so its -2 is "the server did not answer in time" (or the command-timeout hint), never
    /// "SQLTriage could not reach the server." plus a firewall fix. This row was <c>[InlineData(-2)]</c> of the theory
    /// above and pinned the wrong sentence.
    /// <para>EXPECTED RED until stage A2 edits Pages/SessionsTimeline.razor FormatGapBanner (it passes
    /// FixContext.CheckRun for every number). If A2 records on the sample whether the connection had opened, this row
    /// passes that evidence and a second row is owed for the connect timeout (-2, not opened: "could not reach").</para>
    /// </summary>
    [Fact]
    public void A_sampler_command_timeout_says_the_server_did_not_answer_never_could_not_reach()
    {
        // Stage A2 wave 1 (d2): the sampler records whether the tick's connection had opened, and passes it here. A -2 on an
        // OPEN connection does not carry the FixHints key (its number row is the connect wording), so the banner shows the
        // gap reason's own sentence. The connect-timeout row (-2, not opened) is D2LiveGapConnectionOpenedTests.A_connect_timeout_keeps_its_key.
        var (reason, errNum, denied, _) = LiveSessionSampler.GapInfoOf(Sql(-2), connectionOpened: true);
        reason.Should().Be(LiveGapReason.Timeout);
        errNum.Should().BeNull("a command timeout on an open connection must not carry the connect-timeout key");

        var banner = SessionsTimeline.FormatGapBanner(LiveSampleMath.Gap("SQL01", 5, DateTime.UtcNow, reason, errNum, denied));
        banner.Should().StartWith("Not read this tick: ");
        banner.Should().NotContain("could not reach the server").And.NotContain("firewall");
        (banner.Contains("did not answer in time", StringComparison.Ordinal) || banner.Contains("timed out", StringComparison.Ordinal))
            .Should().BeTrue("a command timeout says the server did not answer in time");
    }

    [Fact]
    public void Database_4060_and_Msg300_permission_respect_ServerStateDenied_flag()
    {
        var db4060 = LiveSessionSampler.GapInfoOf(Sql(4060));
        db4060.ErrorNumber.Should().Be(4060);
        SessionsTimeline.FormatGapBanner(LiveSampleMath.Gap("SQL01", 5, DateTime.UtcNow, db4060.Reason, db4060.ErrorNumber, db4060.ServerStateDenied))
            .Should().Contain("The database could not be opened.");

        var vss300 = LiveSessionSampler.GapInfoOf(Sql(300, "VIEW SERVER STATE permission was denied on object 'server'."));
        vss300.ErrorNumber.Should().Be(300);
        vss300.ServerStateDenied.Should().BeTrue();
        SessionsTimeline.FormatGapBanner(LiveSampleMath.Gap("SQL01", 5, DateTime.UtcNow, vss300.Reason, vss300.ErrorNumber, vss300.ServerStateDenied))
            .Should().Contain("Grant VIEW SERVER STATE to the login");

        var other300 = LiveSessionSampler.GapInfoOf(Sql(300, "EXECUTE permission was denied on object 'sp_who2'."));
        other300.ErrorNumber.Should().Be(300);
        other300.ServerStateDenied.Should().BeFalse();
        SessionsTimeline.FormatGapBanner(LiveSampleMath.Gap("SQL01", 5, DateTime.UtcNow, other300.Reason, other300.ErrorNumber, other300.ServerStateDenied))
            .Should().Be("Not read this tick: the login may not read these views");
    }

    [Fact]
    public void Non_sql_exceptions_and_unlisted_numbers_fall_back_to_GapText()
    {
        var timeoutInfo = LiveSessionSampler.GapInfoOf(new TimeoutException("timed out"));
        timeoutInfo.Reason.Should().Be(LiveGapReason.Timeout);
        timeoutInfo.ErrorNumber.Should().BeNull();
        SessionsTimeline.FormatGapBanner(LiveSampleMath.Gap("SQL01", 5, DateTime.UtcNow, timeoutInfo.Reason, timeoutInfo.ErrorNumber, timeoutInfo.ServerStateDenied))
            .Should().Be("Not read this tick: the server did not answer in time");

        var cancelInfo = LiveSessionSampler.GapInfoOf(new OperationCanceledException());
        cancelInfo.Reason.Should().Be(LiveGapReason.Cancelled);
        cancelInfo.ErrorNumber.Should().BeNull();
        SessionsTimeline.FormatGapBanner(LiveSampleMath.Gap("SQL01", 5, DateTime.UtcNow, cancelInfo.Reason, cancelInfo.ErrorNumber, cancelInfo.ServerStateDenied))
            .Should().Be("Not read this tick: the read was cancelled");

        var unlisted = LiveSessionSampler.GapInfoOf(Sql(208));
        unlisted.ErrorNumber.Should().Be(208);
        SessionsTimeline.FormatGapBanner(LiveSampleMath.Gap("SQL01", 5, DateTime.UtcNow, unlisted.Reason, unlisted.ErrorNumber, unlisted.ServerStateDenied))
            .Should().Be("Not read this tick: the read failed");
    }

    /// <summary>
    /// Tripwire: verifies Pages/SessionsTimeline.razor routes the timeline gap banner through FormatGapBanner
    /// instead of calling GapText(_last.GapReason) directly.
    /// </summary>
    [Fact]
    public void SessionsTimeline_markup_routes_gap_banner_through_FormatGapBanner_tripwire()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "SessionsTimeline.razor");
        var markup = File.ReadAllText(path);
        markup.Should().Contain("@FormatGapBanner(_last,");
        markup.Should().NotContain(">Not read this tick: @GapText(_last.GapReason)<");
    }
}
