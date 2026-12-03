/* In the name of God, the Merciful, the Compassionate */

// ── L1 stage A (lane service-first-U2, 2026-09-29): INV-B6, an adaptive fire explains itself ─────
//
// A learned or trend fire states the numbers it rests on: the value, the usual (median) and its window,
// the product floor it is past and the fixed warning it has not reached; a trend also states its slope
// and the hours to the warning. The census reads the enum by STRUCTURE (Enum.GetValues), minus an
// explicit exemption set, so a basis kind added later defaults to "must explain itself" and fails here
// until it does or until someone writes its exemption and the reason. The exemption set is the only
// hand-written part.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

public sealed class AdaptiveExplanationCensusTests
{
    /// <summary>Kinds that do NOT carry an AdaptiveExplanation, each with its reason.</summary>
    private static readonly Dictionary<AlertBasisKind, string> Exempt = new()
    {
        [AlertBasisKind.FixedThreshold] = "states the definition threshold it crossed; nothing was learned",
        [AlertBasisKind.BaselineDeviation] = "legacy rule (0 of 81 shipped alerts use it); states its percentage and average",
        [AlertBasisKind.Unrecorded] = "prints \"not recorded\" by design; it has no numbers to state",
    };

    private static AlertDefinition Alert() => new()
    {
        Id = "u2_explain", Name = "Explain", Unit = "percent", Operator = "greater_than",
        Thresholds = new AlertThresholds { Warning = 80, Critical = 90 },
    };

    private static string N1(double v) => v.ToString("N1", CultureInfo.CurrentCulture);

    [Fact]
    public void EveryAdaptiveKindExplainsItself()
    {
        var kinds = Enum.GetValues<AlertBasisKind>().Where(k => !Exempt.ContainsKey(k)).ToList();
        Assert.True(kinds.Contains(AlertBasisKind.LearnedBaseline) && kinds.Contains(AlertBasisKind.TrendAnomaly),
            "HARNESS: the two adaptive kinds must be in the population");

        var failures = new List<string>();
        foreach (var kind in kinds)
        {
            var why = new AdaptiveExplanation(Median: 50, WindowDays: 8, Floor: 60, FixedWarning: 80,
                AcrossAllServers: false, SlopePerHour: kind == AlertBasisKind.TrendAnomaly ? 2 : null,
                EtaHours: kind == AlertBasisKind.TrendAnomaly ? 5 : null);
            var basis = new FiringBasis(kind, Threshold: kind == AlertBasisKind.LearnedBaseline ? 64.5 : null, Why: why);
            var msg = AlertEvaluationService.FormatMessage(Alert(), "SRV", 76.0, basis, "Warning");

            void Need(string what, string text) { if (!msg.Contains(text, StringComparison.Ordinal)) failures.Add($"{kind}: no {what} ({text}) in \"{msg}\""); }
            Need("value", N1(76.0) + "%");
            Need("fixed warning", N1(80) + "%");
            Need("floor", N1(60) + "% floor");
            if (kind == AlertBasisKind.TrendAnomaly)
            {
                Need("slope", N1(2) + "%/h");
                Need("ETA", "about 5 h");
            }
            else Need("median", N1(50) + "% (median, last 8 days)");
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void AZeroMedianPrintsNoRatio()
    {
        var why = new AdaptiveExplanation(0, 8, 60, 80, false);
        var msg = AlertEvaluationService.FormatMessage(Alert(), "SRV", 76.0, FiringBasis.Learned(64.5, why), "Warning");
        Assert.DoesNotContain("x this", msg, StringComparison.Ordinal);
        Assert.Contains("is past this server's usual", msg, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalModeSaysAcrossAllServers()
    {
        var why = new AdaptiveExplanation(50, 8, 60, 80, AcrossAllServers: true);
        var msg = AlertEvaluationService.FormatMessage(Alert(), "SRV", 76.0, FiringBasis.Learned(64.5, why), "Warning");
        Assert.Contains("the usual across all servers of", msg, StringComparison.Ordinal);
        Assert.DoesNotContain("this server's usual", msg, StringComparison.Ordinal);
    }
}
