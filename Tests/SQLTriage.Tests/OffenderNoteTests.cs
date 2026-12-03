/* In the name of God, the Merciful, the Compassionate */

// Lane bundle-export-deliverables (2026-10-26), I-4 (R-C1/R-C2): when some offender rows could not be read, every
// surface that shows the offender list prints ONE fixed sentence, OffenderLines.UnreadableNoteText, built by
// OffenderLines and carried by all four mappers. This file: the line itself, Fit, the FindingRow mapper, and the two
// HTML render sites (DBA Handoff, Risk Register, single-server and estate). The three PDF sites are
// Gated/OffenderNotePdfTests.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SQLTriage.Data.Findings;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using H = SQLTriage.Tests.ReportBundleMeasuredMessageTests;

namespace SQLTriage.Tests;

public sealed class OffenderNoteTests
{
    internal const string Note = OffenderLines.UnreadableNoteText;
    internal static readonly string[] Unreadable =
        { "Offender unreadable: dbo.Secret: conversion failed", "Offender count unreadable: overflow" };

    /// <summary>A failing corpus row whose offender list is incomplete.</summary>
    internal static CheckResult Incomplete(string server, params FindingObject[] offenders)
    {
        var r = H.Failing(server, offenders);
        r.OffendersUnreadable = Unreadable;
        return r;
    }

    private static Dictionary<string, List<CheckResult>> One(string server, params CheckResult[] rows) =>
        new(StringComparer.OrdinalIgnoreCase) { [server] = rows.ToList() };

    [Fact]
    public void The_note_is_one_fixed_sentence_with_no_count_reason_or_exception_text()
    {
        Assert.Equal("Some affected objects could not be read, so this list may be incomplete.", Note);
        Assert.Equal(Note, OffenderLines.UnreadableNote(Unreadable));
        Assert.Null(OffenderLines.UnreadableNote(null));
        Assert.Null(OffenderLines.UnreadableNote(Array.Empty<string>()));
    }

    [Fact]
    public void The_note_is_the_last_line_after_and_N_more_and_absent_when_complete()
    {
        var objs = Enumerable.Range(1, 7).Select(i => H.Obj("Db" + i)).ToList();
        var all = OffenderLines.For(objs, 9, incomplete: true).All();
        Assert.Equal(7, all.Count);
        Assert.Equal("and 4 more", all[5]);
        Assert.Equal(Note, all[6]);
        Assert.DoesNotContain(Note, OffenderLines.For(objs, 9).All());
        // every offender row unreadable: the block still says so rather than going blank
        Assert.Equal(new[] { Note }, OffenderLines.For((IReadOnlyList<FindingObject>?)null, null, incomplete: true).All());
        Assert.False(OffenderLines.For((IReadOnlyList<FindingObject>?)null, null, incomplete: true).IsEmpty);
    }

    [Fact]
    public void Fit_never_drops_the_note_and_keeps_the_count_true()
    {
        var objs = Enumerable.Range(1, 5).Select(i => H.Obj("Database" + i, new string('r', 60))).ToList();
        var fitted = OffenderLines.For(objs, 5, incomplete: true).Fit(AssessmentPdf.OffenderLineMax, AssessmentPdf.RiskOffenderBudget);
        Assert.Equal(Note, fitted.All().Last());
        Assert.True(fitted.CharCount <= AssessmentPdf.RiskOffenderBudget, $"{fitted.CharCount} chars");
        Assert.Equal(5, fitted.Lines.Count + fitted.More);
    }

    [Fact]
    public void FindingRowMapper_carries_the_unreadable_flag_and_never_the_reason_lines()
    {
        var row = FindingRowMapper.From(Incomplete("SRV-A", H.Obj("SalesDb")), null);
        Assert.True(row.OffendersIncomplete);
        Assert.False(FindingRowMapper.From(H.Failing("SRV-A", H.Obj("SalesDb")), null).OffendersIncomplete);
    }

    [Fact]
    public async Task Dba_handoff_html_prints_the_note_inside_the_offender_list()
    {
        using var h = new H();
        var (svc, _) = h.Service(One("SRV-A", Incomplete("SRV-A", H.Obj("SalesDb"))), H.Corpus());
        var row = H.RowOf(await svc.PrepareDbaHandoffHtmlAsync("SRV-A"), H.CheckId);
        Assert.EndsWith($"<li>{H.Obj("SalesDb")}</li><li>{Note}</li></ul></td></tr>", row);
        Assert.DoesNotContain("conversion failed", row);
    }

    [Fact]
    public async Task Dba_handoff_html_prints_no_note_when_every_offender_was_read()
    {
        using var h = new H();
        var (svc, _) = h.Service(One("SRV-A", H.Failing("SRV-A", H.Obj("SalesDb"))), H.Corpus());
        Assert.DoesNotContain(Note, await svc.PrepareDbaHandoffHtmlAsync("SRV-A"));
    }

    [Fact]
    public async Task Risk_register_html_prints_the_note_in_the_impact_cell()
    {
        using var h = new H();
        var (svc, _) = h.Service(One("SRV-A", Incomplete("SRV-A", H.Obj("SalesDb"))), H.Corpus());
        var row = H.RowOf(await svc.PrepareRiskRegisterHtmlAsync("SRV-A", false, false, "op"), H.CheckId);
        Assert.EndsWith($"<li>{H.Obj("SalesDb")}</li><li>{Note}</li></ul></td></tr>", row);
    }

    [Fact]
    public async Task Estate_risk_register_row_is_incomplete_when_any_merged_server_was()
    {
        using var h = new H();
        var byServer = new Dictionary<string, List<CheckResult>>(StringComparer.OrdinalIgnoreCase)
        {
            ["ZZ-RBM-SRV1"] = new() { H.Failing("ZZ-RBM-SRV1", H.Obj("SalesDb")) },
            ["ZZ-RBM-SRV2"] = new() { Incomplete("ZZ-RBM-SRV2", H.Obj("HrDb")) },
        };
        var (svc, _) = h.Service(byServer, H.Corpus());
        var row = H.RowOf(await svc.PrepareRiskRegisterHtmlAsync(null, false, false, "op"), H.CheckId);
        Assert.EndsWith($"<li>{Note}</li></ul></td></tr>", row);
        Assert.True(Assert.Single(svc.GetRiskRegister(null).Rows, r => r.Id == H.CheckId).OffendersIncomplete);
    }
}
