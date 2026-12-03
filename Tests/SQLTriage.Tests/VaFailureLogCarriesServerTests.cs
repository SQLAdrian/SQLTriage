/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// K8, W2-10 (lane antigravity-waves-1-7-land, A2 wave 1 tail). INVARIANT: when a Vulnerability Assessment server
/// failure is handed to the toast as a bare reason plus a separate context, the LOG still says which server failed and
/// where in the run (n/m). <c>VulnerabilityAssessmentStateService.DescribeServerProgress(p, log, out context, out
/// authored)</c> writes that one Warning line.
///
/// <para>RED on the base (7618e0b8): the overload that takes a logger does not exist (found here by reflection, so this
/// file compiles on the base); the only log line was the toast's own, which carries the reason and no server.</para>
/// </summary>
public sealed class VaFailureLogCarriesServerTests
{
    private sealed class ListLogger : ILogger
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Text)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }

    private static ((string Text, bool IsFailure)? Message, string? Context, bool Authored) Describe(
        ServerAssessmentProgress progress, ILogger log)
    {
        var method = typeof(VulnerabilityAssessmentStateService)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .SingleOrDefault(m => m.Name == "DescribeServerProgress" && m.GetParameters().Length == 4
                                  && m.GetParameters()[1].ParameterType == typeof(ILogger));
        Assert.True(method != null,
            "VulnerabilityAssessmentStateService.DescribeServerProgress(p, ILogger, out context, out authored) does not exist: "
            + "the log line of a split failure names no server (W2-10).");
        var args = new object?[] { progress, log, null, false };
        var message = ((string Text, bool IsFailure)?)method!.Invoke(null, args);
        return (message, (string?)args[2], (bool)args[3]!);
    }

    [Fact]
    public void A_failed_server_leaves_one_warning_line_with_its_name_its_place_in_the_run_and_the_reason()
    {
        var log = new ListLogger();
        var (message, context, authored) = Describe(
            new ServerAssessmentProgress(2, 4, "ZZHUNTNOSUCHHOST", ServerAssessmentPhase.Failed,
                Error: "A network-related or instance-specific error occurred"),
            log);

        // The toast's half is unchanged: a bare reason, with the context beside it.
        Assert.NotNull(message);
        Assert.True(message!.Value.IsFailure);
        Assert.Equal("A network-related or instance-specific error occurred", message.Value.Text);
        Assert.Equal("Assessment FAILED on ZZHUNTNOSUCHHOST (2/4)", context);
        Assert.False(authored);

        var line = Assert.Single(log.Lines);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, line.Level);
        Assert.Contains("ZZHUNTNOSUCHHOST", line.Text);
        Assert.Contains("(2/4)", line.Text);
        Assert.Contains("A network-related or instance-specific error occurred", line.Text);
    }

    [Fact]
    public void Nothing_is_logged_for_a_phase_whose_text_already_names_the_server()
    {
        var log = new ListLogger();

        // An authored failure sentence (no reason reported): the text itself names the server, no context is split out.
        var (noReason, noReasonContext, _) = Describe(
            new ServerAssessmentProgress(1, 4, "SRV-A", ServerAssessmentPhase.Failed), log);
        Assert.NotNull(noReason);
        Assert.Null(noReasonContext);
        Assert.Contains("SRV-A", noReason!.Value.Text);

        Describe(new ServerAssessmentProgress(1, 4, "SRV-A", ServerAssessmentPhase.Starting), log);
        Describe(new ServerAssessmentProgress(1, 4, "SRV-A", ServerAssessmentPhase.Completed, RowCount: 12), log);
        Describe(new ServerAssessmentProgress(1, 4, "SRV-A", ServerAssessmentPhase.Cancelled), log);

        Assert.Empty(log.Lines);
    }
}
