/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SQLTriage.Data.Services.FixText;

namespace SQLTriage.Data.Services.ChangePlan;

/// <summary>
/// The change plan PDF (lane change-plan-1, R7), in its own file like RoadmapPdfBuilder, Compile-Removed from community
/// with the rest of the ChangePlan folder (buildprofile.targets, report key "change-plan"). Every table data cell goes
/// through <see cref="PdfKeepTogether.KeepTogether"/> (PdfKeepTogetherCensusTests requires it of this file from the IL).
/// Every word comes from <see cref="ChangePlanText"/> or from the composer's measured fix text.
/// </summary>
public static class ChangePlanPdf
{
    private const string Ink = "#1f2328";
    private const string Muted = "#57606a";
    private const string Rule = "#d0d7de";
    private const string Bad = "#b42318";
    private const string Good = "#1a7f37";

    /// <param name="measuredAfter">Section 8's "Measured after the change" per step number (lane change-plan-3, R8 a, from
    /// ChangeVerificationReport.MeasuredAfter, kept for a re-render). A step it does not name gets, when the plan has a stored
    /// id, the pointer to its Before/after report (ChangeVerificationText.SeeBeforeAfter: this PDF is written once, when the
    /// plan is made, so it never holds a measured value); a plan with no id keeps <see cref="ChangePlanText.NotYetMeasured"/>.</param>
    public static byte[] Build(ChangePlanDocument doc, IReadOnlyDictionary<int, string>? measuredAfter = null) =>
        Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4.Landscape());
                page.Margin(26);
                page.DefaultTextStyle(s => s.FontSize(8.5f).FontFamily("Arial").FontColor(Ink));
                page.Footer().Element(c => AssessmentPdf.StandardFooter(c, ChangePlanText.FooterMeta(doc.Server, doc.GeneratedUtc)));
                page.Content().PaddingVertical(6).Column(col =>
                {
                    col.Spacing(10);
                    col.Item().Text(ChangePlanText.Title(doc.Server)).FontSize(18).Bold();
                    Section(col, ChangePlanText.S1Summary, dba: true, body: null);
                    Section(col, ChangePlanText.S2ServerAndSource, false, c => ServerAndSource(c, doc));
                    Section(col, ChangePlanText.S3Findings, false, c => Findings(c, doc.Findings));
                    Section(col, ChangePlanText.S4Recommendations, false, c => Recommendations(c, doc.Steps));
                    Section(col, ChangePlanText.S5PreChecks, false, c => PreChecks(c, doc.Steps));
                    Section(col, ChangePlanText.S6Script, false, c => Script(c, doc));
                    Section(col, ChangePlanText.S7Rollback, false, c => Rollback(c, doc.Steps));
                    Section(col, ChangePlanText.S8Verification, false, c => Verification(c, doc.Steps, measuredAfter, doc.PlanId));
                    Section(col, ChangePlanText.S9Outcomes, dba: true, body: null);
                    Section(col, ChangePlanText.S10Background, dba: true, body: null);
                    Section(col, ChangePlanText.S11Effort, dba: true, body: null);
                    Section(col, ChangePlanText.AppOwner, false, c => AppOwner(c, doc.AppOwner));
                    Section(col, ChangePlanText.NotCovered, false, c => NotCovered(c, doc.NotCovered));
                });
            });
        }).WithMetadata(AssessmentPdf.BuildPdfMetadata(ChangePlanText.Title(doc.Server), doc.Server)).GeneratePdf();

    private static void Section(ColumnDescriptor col, string heading, bool dba, Action<IContainer>? body)
    {
        col.Item().PaddingTop(4).BorderBottom(1).BorderColor(Rule).Text(t =>
        {
            t.Span(heading).FontSize(12).Bold();
            if (dba) t.Span("  " + ChangePlanText.ForTheDba).FontSize(9).Italic().FontColor(Muted);
        });
        if (body is not null) col.Item().Element(body);
    }

    private static void Header(TableDescriptor table, params string[] heads) =>
        table.Header(h =>
        {
            foreach (var head in heads)
                h.Cell().BorderBottom(1).BorderColor(Muted).PaddingVertical(3).PaddingRight(4).Text(head).FontSize(7.5f).Bold().FontColor(Muted);
        });

    private static IContainer Data(TableDescriptor table) =>
        table.Cell().KeepTogether().BorderBottom(0.5f).BorderColor(Rule).PaddingVertical(3).PaddingRight(4);

    private static void None(IContainer c) => c.Text(ChangePlanText.NothingInSection).FontColor(Muted);

    private static void ServerAndSource(IContainer c, ChangePlanDocument doc) =>
        c.Column(col =>
        {
            col.Item().Text(ChangePlanText.SourceLine(doc.AuditUtc));
            col.Item().Table(table =>
            {
                table.ColumnsDefinition(d => { d.ConstantColumn(150); d.RelativeColumn(); });
                void Row(string k, string v)
                {
                    table.Cell().KeepTogether().PaddingVertical(2).Text(k).Bold();
                    table.Cell().KeepTogether().PaddingVertical(2).Text(v);
                }
                Row(ChangePlanText.LabelServer, doc.Server);
                if (doc.PlanId is { } id) Row(SQLTriage.Data.Services.ChangeVerification.ChangeVerificationText.LabelPlanId, id);
                Row(ChangePlanText.LabelVersion, doc.Instance.Version ?? ObjectFixComposer.NotMeasured(doc.Instance.Failure ?? ChangePlanText.NotRead));
                Row(ChangePlanText.LabelEdition, doc.Instance.Edition ?? ObjectFixComposer.NotMeasured(doc.Instance.Failure ?? ChangePlanText.NotRead));
                Row(ChangePlanText.LabelInstanceRead, doc.Instance.ReadAtUtc is { } at ? ChangePlanText.Utc(at) : ObjectFixComposer.NotMeasured(ChangePlanText.NotRead));
                Row(ChangePlanText.LabelAuditTime, ChangePlanText.Utc(doc.AuditUtc));
                Row(ChangePlanText.LabelGenerated, ChangePlanText.Utc(doc.GeneratedUtc));
            });
        });

    private static void Findings(IContainer c, IReadOnlyList<PlanFinding> rows)
    {
        if (rows.Count == 0) { None(c); return; }
        c.Table(table =>
        {
            table.ColumnsDefinition(d => { d.RelativeColumn(2); d.RelativeColumn(3); d.RelativeColumn(3); });
            Header(table, ChangePlanText.ColObject, ChangePlanText.ColWhat, ChangePlanText.ColWhy);
            foreach (var f in rows)
            {
                Data(table).Text(f.Object + "\n" + f.CheckId).FontSize(7.5f);
                Data(table).Text(f.What);
                Data(table).Text(f.Why);
            }
        });
    }

    private static void Recommendations(IContainer c, IReadOnlyList<PlanStep> steps)
    {
        if (steps.Count == 0) { None(c); return; }
        c.Column(col =>
        {
            foreach (var stage in steps.GroupBy(s => s.Stage).OrderBy(g => g.Key))
            {
                col.Item().PaddingTop(4).Text(ChangePlanText.StageHeading(stage.Key)).Bold();
                col.Item().Table(table =>
                {
                    table.ColumnsDefinition(d => { d.ConstantColumn(44); d.RelativeColumn(2); d.RelativeColumn(3); d.RelativeColumn(3); });
                    Header(table, ChangePlanText.ColStep, ChangePlanText.ColObject, ChangePlanText.ColChange, ChangePlanText.ColCost);
                    foreach (var s in stage)
                    {
                        Data(table).Text(s.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        Data(table).Text(s.Fix.Target + "\n" + ChangePlanText.RiskLine(s.Fix.Risk, s.Fix.Disruption)).FontSize(7.5f);
                        Data(table).Text(s.Fix.Summary + (s.BlockedReason is { } b ? "\n" + ChangePlanText.BlockedLine(b) : ""));
                        Data(table).Text(s.Cost + (s.Fix.EditionNote is { } e ? "\n" + ChangePlanText.ColEditionNote + ": " + e : "")).FontSize(7.5f);
                    }
                });
            }
        });
    }

    private static void PreChecks(IContainer c, IReadOnlyList<PlanStep> steps)
    {
        var rows = steps.SelectMany(s => s.PreChecks.Select(p => (s.Number, p))).ToList();
        if (rows.Count == 0) { None(c); return; }
        c.Table(table =>
        {
            table.ColumnsDefinition(d => { d.ConstantColumn(36); d.RelativeColumn(2); d.RelativeColumn(2); d.RelativeColumn(3); d.ConstantColumn(110); d.ConstantColumn(40); });
            Header(table, ChangePlanText.ColStep, ChangePlanText.ColCheck, ChangePlanText.ColExpected, ChangePlanText.ColValueRead, ChangePlanText.ColTimeRead, ChangePlanText.ColResult);
            foreach (var (n, p) in rows)
            {
                Data(table).Text(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Data(table).Text(ChangePlanText.PreCheckName(p.Precondition.Kind));
                Data(table).Text(p.Precondition.Expected);
                Data(table).Text(p.Value + (p.Note is null ? "" : (p.Value.Length > 0 ? "\n" : "") + p.Note)).FontSize(7.5f);
                Data(table).Text(p.ReadAtUtc is { } at ? ChangePlanText.Utc(at) : "").FontSize(7.5f);
                Data(table).Text(p.Pass ? ChangePlanText.Pass : ChangePlanText.Fail).Bold().FontColor(p.Pass ? Good : Bad);
            }
        });
    }

    private static void Script(IContainer c, ChangePlanDocument doc) =>
        c.Column(col =>
        {
            col.Item().Text(ChangePlanText.ScriptHeader).Bold();
            col.Item().Background("#f6f8fa").Padding(6).Text(ChangePlanSql.Render(doc)).FontFamily("Consolas").FontSize(7f);
        });

    private static void Rollback(IContainer c, IReadOnlyList<PlanStep> steps)
    {
        if (steps.Count == 0) { None(c); return; }
        c.Table(table =>
        {
            table.ColumnsDefinition(d => { d.ConstantColumn(36); d.RelativeColumn(2); d.RelativeColumn(2); d.RelativeColumn(5); });
            Header(table, ChangePlanText.ColStep, ChangePlanText.ColObject, ChangePlanText.ColCapturedValue, ChangePlanText.ColStatement);
            foreach (var s in steps)
            {
                Data(table).Text(s.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Data(table).Text(s.Fix.Target).FontSize(7.5f);
                Data(table).Text(ChangePlanBuilder.CapturedValue(s)).FontSize(7.5f);
                var text = s.Fix.RollbackKind == FixRollbackKind.NotReversible ? ChangePlanText.NotReversible(s.Fix.Rollback ?? "") : s.Fix.Rollback ?? "";
                Data(table).Text(text).FontFamily(s.Fix.RollbackKind == FixRollbackKind.Statement ? "Consolas" : "Arial").FontSize(7.5f);
            }
        });
    }

    private static void Verification(IContainer c, IReadOnlyList<PlanStep> steps, IReadOnlyDictionary<int, string>? measuredAfter, string? planId)
    {
        if (steps.Count == 0) { None(c); return; }
        c.Table(table =>
        {
            table.ColumnsDefinition(d => { d.ConstantColumn(36); d.RelativeColumn(2); d.RelativeColumn(4); d.ConstantColumn(130); });
            Header(table, ChangePlanText.ColStep, ChangePlanText.ColObject, ChangePlanText.ColVerify, ChangePlanText.ColMeasuredAfter);
            foreach (var s in steps)
            {
                Data(table).Text(s.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Data(table).Text(s.Fix.Target).FontSize(7.5f);
                Data(table).Text(s.Fix.Verify ?? "");
                if (measuredAfter is not null && measuredAfter.TryGetValue(s.Number, out var measured)) Data(table).Text(measured).FontSize(7.5f);
                else if (planId is { } id) Data(table).Text(Section8Cell(id)).FontSize(7.5f).FontColor(Muted);
                else Data(table).Text(ChangePlanText.NotYetMeasured).FontColor(Muted);
            }
        });
    }

    /// <summary>Section 8's "Measured after" cell of a plan with a stored id (R8 a amended). Guard:
    /// Gated/ChangeVerificationBackupDiskTests.Section_8_of_a_stored_plan_points_at_its_Before_after_report.</summary>
    internal static string Section8Cell(string planId) => SQLTriage.Data.Services.ChangeVerification.ChangeVerificationText.SeeBeforeAfter(planId);

    private static void AppOwner(IContainer c, IReadOnlyList<AppOwnerChange> rows)
    {
        if (rows.Count == 0) { None(c); return; }
        c.Table(table =>
        {
            table.ColumnsDefinition(d => { d.RelativeColumn(2); d.RelativeColumn(4); d.RelativeColumn(3); });
            Header(table, ChangePlanText.ColObject, ChangePlanText.ColChange, ChangePlanText.ColCost);
            foreach (var r in rows)
            {
                Data(table).Text(r.Fix.Target + "\n" + r.CheckId).FontSize(7.5f);
                Data(table).Text(r.Fix.Statement);
                Data(table).Text(r.Fix.Cost).FontSize(7.5f);
            }
        });
    }

    private static void NotCovered(IContainer c, IReadOnlyList<NotCoveredRow> rows)
    {
        if (rows.Count == 0) { None(c); return; }
        c.Table(table =>
        {
            table.ColumnsDefinition(d => { d.RelativeColumn(2); d.RelativeColumn(3); d.ConstantColumn(50); d.RelativeColumn(4); });
            Header(table, ChangePlanText.ColCheckId, ChangePlanText.ColTitle, ChangePlanText.ColObjects, ChangePlanText.ColReason);
            foreach (var r in rows)
            {
                Data(table).Text(r.CheckId).FontSize(7.5f);
                Data(table).Text(r.Title);
                Data(table).Text(r.Objects.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Data(table).Text(r.Reason);
            }
        });
    }
}
