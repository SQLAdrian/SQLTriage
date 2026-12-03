/* In the name of God, the Merciful, the Compassionate */

// ── L1 stage B (lane service-first-U2, 2026-09-29): os_paging becomes a three-level memory flag ──────
//
// low-memory signals and answers a LEVEL: 0 = neither, 1 = one (Warning), 2 = both (Critical). It learns
// nothing (canBaseline false), and a signal must hold for 5 minutes (holdSeconds 300; the model's
// durationSeconds is read by nothing). Read off the EMBEDDED shipped catalogue, the bytes that install.

using System;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class OsPagingLevelFlagTests
{
    [Fact]
    public void TheShippedDefinitionIsAHeldThreeLevelFlagThatLearnsNothing()
    {
        var a = AdaptiveTestHarness.ShippedAlert("os_paging");
        Assert.Equal("Memory Pressure Signal", a.Name);
        Assert.Equal("greater_than", a.Operator);
        Assert.True(a.Thresholds.Warning == 0, $"warning must be 0, is {a.Thresholds.Warning}");
        Assert.True(a.Thresholds.Critical == 1, $"critical must be 1, is {a.Thresholds.Critical}");
        Assert.False(a.IsCumulativeCounter, "the level flag is not a running total: no valueKind");
        Assert.False(a.CanBaseline, "Q-c ruled: the level flag learns nothing");
        Assert.True(a.HoldSeconds == 300, $"a signal must hold for 5 minutes (holdSeconds 300), is {a.HoldSeconds}");
        Assert.DoesNotContain("valueKind", AdaptiveTestHarness.ShippedAlertJson("os_paging").ToJsonString(), StringComparison.Ordinal);

        // The shape reader sees a yes/no-shaped query; its smallest alertable value (one signal) fires Warning.
        Assert.Equal(AlertEvaluationService.AlertValueShape.BooleanFlag, AlertEvaluationService.QueryValueShape(a));
        var smallest = AlertEvaluationService.SmallestAlertableValue(a);
        Assert.True(smallest == 1, $"smallest alertable value must be 1, is {smallest}");
        Assert.True(AlertEvaluationService.IsThresholdBreached(1, a.Thresholds.Warning, a.Operator), "one signal must fire Warning");
        Assert.False(AlertEvaluationService.IsThresholdBreached(1, a.Thresholds.Critical, a.Operator), "one signal is not Critical");
        Assert.True(AlertEvaluationService.IsThresholdBreached(2, a.Thresholds.Critical, a.Operator), "both signals are Critical");
    }

    /// <summary>The editor's hint (E18) is keyed on DATA: a yes/no-shaped query with a critical threshold of
    /// 1 or more answers a level; one without does not, and keeps the yes/no hint.</summary>
    [Fact]
    public void TheEditorHintConditionSelectsTheLevelText()
    {
        Assert.True(AlertEvaluationService.AnswersALevel(AdaptiveTestHarness.ShippedAlert("os_paging")),
            "os_paging answers a level, so the editor must not tell the operator it fires at 0 and stays silent above");

        var yesNo = new AlertDefinition
        {
            Id = "u2_yes_no", Operator = "greater_than", Query = "SELECT CASE WHEN 1 = 1 THEN 1 ELSE 0 END AS value",
            Thresholds = new AlertThresholds { Warning = 0 },
        };
        Assert.Equal(AlertEvaluationService.AlertValueShape.BooleanFlag, AlertEvaluationService.QueryValueShape(yesNo));
        Assert.False(AlertEvaluationService.AnswersALevel(yesNo), "a plain yes/no keeps the yes/no hint");
    }
}
