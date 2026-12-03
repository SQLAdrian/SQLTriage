/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace SQLTriage.Data.Services.ChangeVerification;

/// <summary>
/// The Before/after PDF of one plan (brief R8 b): tables only, no chart. One row per metric with Before, 1 hour, 24 hours,
/// 1 week, the rule in words and the verdict; then "Regressions", one block per regressed metric naming the step(s) and
/// their rollback lines (I3); then "Not measured in this version" while stage B3 has not landed. Every table data cell goes
/// through <see cref="PdfKeepTogether.KeepTogether"/> (PdfKeepTogetherCensusTests reads it from the IL; mutation m6).
/// Footer and metadata as ChangePlanPdf. Every word comes from <see cref="ChangeVerificationText"/>.
/// </summary>
public static class ChangeVerificationPdf
{
    private const string Ink = "#1f2328";
    private const string Muted = "#57606a";
    private const string Rule = "#d0d7de";
    private const string Bad = "#b42318";
    private const string Good = "#1a7f37";

    private static readonly CaptureKind[] CheckKinds = { CaptureKind.H1, CaptureKind.H24, CaptureKind.W1 };

    public static byte[] Build(VerificationReport report, DateTime generatedUtc)
    {
        var server = report.Plan.Plan.Server;
        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4.Landscape());
                page.Margin(26);
                page.DefaultTextStyle(s => s.FontSize(8.5f).FontFamily("Arial").FontColor(Ink));
                page.Footer().Element(c => AssessmentPdf.StandardFooter(c, ChangeVerificationText.FooterMeta(server, generatedUtc)));
                page.Content().PaddingVertical(6).Column(col =>
                {
                    col.Spacing(10);
                    col.Item().Text(ChangeVerificationText.Title(server)).FontSize(18).Bold();
                    Section(col, ChangeVerificationText.SectionPlan, c => PlanTable(c, report));
                    Section(col, ChangeVerificationText.SectionChecks, c => Checks(c, report.Captures));
                    Section(col, ChangeVerificationText.SectionMetrics, c => Metrics(c, report.Rows, report.DiskNotes));
                    Section(col, ChangeVerificationText.SectionRegressions, c => Regressions(c, report.Regressions));
                });
            });
        }).WithMetadata(AssessmentPdf.BuildPdfMetadata(ChangeVerificationText.Title(server), server)).GeneratePdf();
    }

    private static void Section(ColumnDescriptor col, string heading, Action<IContainer> body)
    {
        col.Item().PaddingTop(4).BorderBottom(1).BorderColor(Rule).Text(heading).FontSize(12).Bold();
        col.Item().Element(body);
    }

    private static void Header(TableDescriptor table, params string[] heads) =>
        table.Header(h =>
        {
            foreach (var head in heads)
                h.Cell().BorderBottom(1).BorderColor(Muted).PaddingVertical(3).PaddingRight(4).Text(head).FontSize(7.5f).Bold().FontColor(Muted);
        });

    private static IContainer Data(TableDescriptor table) =>
        table.Cell().KeepTogether().BorderBottom(0.5f).BorderColor(Rule).PaddingVertical(3).PaddingRight(4);

    private static void None(IContainer c, string text) => c.Text(text).FontColor(Muted);

    private static string Color(Verdict v) => v switch { Verdict.Regressed => Bad, Verdict.Improved => Good, Verdict.Pass => Ink, _ => Muted };

    private static void PlanTable(IContainer c, VerificationReport r)
    {
        var p = r.Plan;
        c.Table(table =>
        {
            table.ColumnsDefinition(d => { d.ConstantColumn(190); d.RelativeColumn(); });
            void Row(string k, string v)
            {
                table.Cell().KeepTogether().PaddingVertical(2).Text(k).Bold();
                table.Cell().KeepTogether().PaddingVertical(2).Text(v);
            }
            Row(ChangeVerificationText.LabelServer, p.Plan.Server);
            Row(ChangeVerificationText.LabelPlanId, p.Plan.PlanId);
            Row(ChangeVerificationText.LabelGenerated, ChangeVerificationText.Utc(p.Plan.GeneratedUtc));
            Row(ChangeVerificationText.LabelStatus, ChangeVerificationText.StatusName(p.Status));
            Row(ChangeVerificationText.LabelBaseline, r.Baseline?.RanUtc is { } ran ? ChangeVerificationText.Utc(ran) : ChangeVerificationText.NotTakenYet);
            Row(ChangeVerificationText.LabelApplied, p.AppliedUtc is { } a ? ChangeVerificationText.Utc(a) : ChangeVerificationText.NotApplied);
            Row(ChangeVerificationText.LabelAppliedServer, p.AppliedServerUtc is { } s ? ChangeVerificationText.Utc(s) : ChangeVerificationText.NotApplied);
            if (p.AppliedUtc is { } at && r.Baseline?.RanUtc is { } br)
                Row(ChangeVerificationText.LabelBaselineAge, ChangeVerificationText.Age(at - br));
        });
    }

    private static void Checks(IContainer c, IReadOnlyList<CaptureLine> lines)
    {
        if (lines.Count == 0) { None(c, ChangeVerificationText.NothingInSection); return; }
        c.Table(table =>
        {
            table.ColumnsDefinition(d => { d.ConstantColumn(70); d.RelativeColumn(2); d.RelativeColumn(3); d.RelativeColumn(3); });
            Header(table, ChangeVerificationText.ColCheck, ChangeVerificationText.ColDue, ChangeVerificationText.ColRan, ChangeVerificationText.ColState);
            foreach (var l in lines)
            {
                Data(table).Text(ChangeVerificationText.KindName(l.Kind));
                Data(table).Text(ChangeVerificationText.Utc(l.DueUtc));
                Data(table).Text(l.RanUtc is { } ran && l.State == CaptureState.Done ? ChangeVerificationText.RanLate(l.DueUtc, ran) : "");
                Data(table).Text(ChangeVerificationText.StateName(l.State) + (l.Failure is { } f ? ": " + f : ""));
            }
        });
    }

    private static void Metrics(IContainer c, IReadOnlyList<MetricRow> rows, IReadOnlyList<string> diskNotes)
    {
        // No rows means no baseline with metrics, and then there are no disk notes either (re-gate A3R-UI-02):
        // ChangeVerificationReport.Build fills DiskNotes only on the path that has a baseline, and that path always
        // adds at least one row (Keys yields the all-files autogrowth row when no file grew). So this early return
        // cannot drop a note. Guard: Gated/A2SitesD1GatedTests.F4_the_before_after_pdf_prints_the_line_of_a_capture_that_left_files_out
        // (its report has a baseline with no readings at all, and still one row).
        if (rows.Count == 0) { None(c, ChangeVerificationText.NothingInSection); return; }
        c.Column(col =>
        {
            col.Item().Text(ChangeVerificationText.HeuristicNote).Italic().FontColor(Muted);
            if (rows.Any(r => r.Family is MetricFamily.QsAvgDurationMs or MetricFamily.QsAvgCpuMs))
                col.Item().Text(ChangeVerificationText.QueryListNote).Italic().FontColor(Muted);
            if (rows.Any(r => r.Family is MetricFamily.BackupDurationS or MetricFamily.BackupSizeMb or MetricFamily.BackupCompressedMb
                    or MetricFamily.BackupChecksum or MetricFamily.DiskFreePercent))
                col.Item().Text(ChangeVerificationText.BackupDiskNote).Italic().FontColor(Muted);
            // Gate A3, finding F4: a capture whose disk read left out files that are not online says how many.
            // Guard (behaviour, the built PDF's text): Gated/A2SitesD1GatedTests.F4_the_before_after_pdf_prints_the_line_of_a_capture_that_left_files_out.
            foreach (var note in diskNotes)
                col.Item().Text(note).Italic().FontColor(Muted);
            // Lane change-plan-4 (R9, Q2): the opt-in rows carry the client note and the list they follow.
            if (rows.Any(r => ChangeVerificationReport.IsXe(r.Family)))
                col.Item().Text(GuardedCaptureText.XeQueryListNote).Italic().FontColor(Muted);
            // Stage B1b (R9, H9): profiled rows show shapes only and are judged only scan against scan.
            if (rows.Any(r => ChangeVerificationReport.IsProfiled(r.Family)))
                col.Item().Text(GuardedCaptureText.ProfilingNote).Italic().FontColor(Muted);
            if (rows.Any(r => ChangeVerificationReport.IsXe(r.Family) || ChangeVerificationReport.IsProfiled(r.Family)))
                col.Item().Text(GuardedCaptureText.ClientNote).Italic().FontColor(Muted);
            col.Item().Table(table =>
            {
                table.ColumnsDefinition(d =>
                {
                    d.RelativeColumn(3); d.RelativeColumn(2); d.RelativeColumn(2); d.RelativeColumn(2); d.RelativeColumn(2);
                    d.RelativeColumn(4); d.ConstantColumn(62);
                });
                Header(table, ChangeVerificationText.ColMetric, ChangeVerificationText.ColBefore,
                    ChangeVerificationText.KindName(CaptureKind.H1), ChangeVerificationText.KindName(CaptureKind.H24), ChangeVerificationText.KindName(CaptureKind.W1),
                    ChangeVerificationText.ColRule, ChangeVerificationText.ColVerdict);
                foreach (var r in rows)
                {
                    Data(table).Text(r.Name).FontSize(7.5f);
                    Data(table).Text(r.Before).FontSize(7.5f);
                    foreach (var k in CheckKinds)
                    {
                        var cell = r.Checks.TryGetValue(k, out var x) ? x : null;
                        Data(table).Text(cell is null ? "" : cell.Text + "\n" + ChangeVerificationText.VerdictName(cell.Verdict)).FontSize(7.5f).FontColor(cell is null ? Muted : Color(cell.Verdict));
                    }
                    Data(table).Text(r.Rule).FontSize(7f).FontColor(Muted);
                    Data(table).Text(ChangeVerificationText.VerdictName(r.Latest)).Bold().FontColor(Color(r.Latest));
                }
            });
        });
    }

    private static void Regressions(IContainer c, IReadOnlyList<RegressionBlock> blocks)
    {
        if (blocks.Count == 0) { None(c, ChangeVerificationText.NoRegression); return; }
        c.Column(col =>
        {
            col.Item().Text(ChangeVerificationText.LiveAttributionUntested).Italic().FontColor(Muted);
            foreach (var b in blocks)
            {
                col.Item().Table(table =>
                {
                    table.ColumnsDefinition(d => d.RelativeColumn());
                    Data(table).Text(b.Heading).Bold().FontColor(Bad);
                    Data(table).Text(b.Values);
                    foreach (var line in b.StepLines) Data(table).Text(line).FontSize(7.5f);
                    Data(table).Text(b.Attribution).Italic();
                });
            }
        });
    }
}
