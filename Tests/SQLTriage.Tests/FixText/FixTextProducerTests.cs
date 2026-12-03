/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.FixText;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.PlanProbe;
using Xunit;

namespace SQLTriage.Tests.FixText;

/// <summary>
/// The producers and the licence gate of lane sqltriage-fix-text-for-named-objects.
/// <list type="bullet">
/// <item>I-6: an unentitled run composes nothing, so the per-run JSON (QuickCheckResultStore.WriteRun, which serialises
/// CheckResult by reflection and strips nothing) carries no fix text; the entitled control proves the test can see it.</item>
/// <item>The plan-probe producer: implicit conversions become ImplicitConversionSubjects, worst first.</item>
/// <item>The vlf_count alert advice is the composer's Summary for the worst database (F12).</item>
/// </list>
/// </summary>
public sealed class FixTextProducerTests
{
    private sealed class NotEntitled : IContentEntitlements
    {
        public bool Has(ContentKind kind) => false;
        public FullTierState State => FullTierState.FreeTier;
        public event EventHandler? Changed { add { } remove { } }
    }

    private static CheckResult OurFailedCheck() => new()
    {
        CheckId = "SQLT-CUSTOM-HEAP-FORWARDED-RECORDS", Passed = false, ActualValue = 1, Message = "1 heap", Verdict = "FAIL",
        InstanceName = "fixture",
    };

    private static string WriteAndRead(CheckResult r)
    {
        var store = new QuickCheckResultStore(NullLogger<QuickCheckResultStore>.Instance);
        var path = store.WriteRun("fixtext-i6-" + Guid.NewGuid().ToString("N"), new List<CheckResult> { r });
        Assert.NotNull(path);
        try { return File.ReadAllText(path!); }
        finally { File.Delete(path!); }
    }

    [Fact]
    public void I6_an_unentitled_run_writes_no_object_fix_text_to_the_run_json()
    {
        var r = OurFailedCheck();
        ObjectFixProducer.ApplyOffenders(r, OffenderReaderTests.AllSix, new NotEntitled(), ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        Assert.Null(r.ObjectFixes);
        Assert.Null(r.ObjectFixUnavailable);
        var json = WriteAndRead(r);
        Assert.DoesNotContain("ObjectFix", json);
        Assert.DoesNotContain("ALTER TABLE", json);
        Assert.DoesNotContain("FULLSCAN", json);
        Assert.DoesNotContain("backup_path", json);
        // Null entitlements = not entitled (fail-closed).
        var r2 = OurFailedCheck();
        ObjectFixProducer.ApplyOffenders(r2, OffenderReaderTests.AllSix, null, ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        Assert.Null(r2.ObjectFixes);
    }

    [Fact]
    public void I6_control_an_entitled_run_does_write_it_and_it_reads_back()
    {
        var r = OurFailedCheck();
        ObjectFixProducer.ApplyOffenders(r, OffenderReaderTests.AllSix, OffenderReaderTests.EntitledToFixSteps, ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        Assert.Equal(5, r.ObjectFixes!.Count);
        var json = WriteAndRead(r);
        Assert.Contains("\"ObjectFixes\"", json);
        Assert.Contains("ALTER TABLE [AppDb].[dbo].[EventLog] REBUILD;", json.Replace("\\u0027", "'"));
        // A persisted run reads back (QuickCheckResultStore rehydrates through its ctor).
        var payload = System.Text.Json.JsonSerializer.Deserialize<QuickCheckResultStore.RunPayload>(json)!;
        var back = Assert.Single(payload.Results);
        Assert.Equal(r.ObjectFixes.Select(f => f.Statement), back.ObjectFixes!.Select(f => f.Statement));
        Assert.Equal(FixClass.HeapForwarding, back.ObjectFixes![2].Class);
    }

    [Fact]
    public void Offenders_that_compose_the_same_change_show_it_once()
    {
        var one = @"<o fix_class=""memory-grant"" db=""AppDb"" schema="""" object="""" query=""ad hoc"" statement=""SELECT 1 FROM dbo.T OPTION (MIN_GRANT_PERCENT = 100)"" ideal_kb=""600000"" waiting=""1""/>";
        var r = OurFailedCheck();
        ObjectFixProducer.ApplyOffenders(r, "<offenders>" + one + one + one + "</offenders>", OffenderReaderTests.EntitledToFixSteps, ObjectFixComposerTests.Enterprise2022RgOff, NullLogger.Instance);
        Assert.Single(r.ObjectFixes!);
        Assert.Null(r.ObjectFixUnavailable);
    }

    [Fact]
    public void A_third_party_check_is_never_withheld()
    {
        var r = OurFailedCheck();
        r.CheckId = "VA-001";
        ObjectFixProducer.ApplyOffenders(r, OffenderReaderTests.AllSix, new NotEntitled(), ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        Assert.Equal(5, r.ObjectFixes!.Count);
    }

    [Fact]
    public void The_presenter_shows_object_fixes_only_when_fix_text_is_allowed()
    {
        var fixes = new[] { ObjectFixComposer.Compose(ObjectFixComposerTests.HeapSample(), ObjectFixComposerTests.Standard2019).Fix! };
        Assert.Empty(FixStepsPresenter.ListFor(fixes, "SQLT-X", new NotEntitled()));
        Assert.Empty(FixStepsPresenter.ListFor(fixes, "SQLT-X", null));
        Assert.Single(FixStepsPresenter.ListFor(fixes, "SQLT-X", OffenderReaderTests.EntitledToFixSteps));
        Assert.Empty(FixStepsPresenter.ListFor<ObjectFix>(null, "SQLT-X", OffenderReaderTests.EntitledToFixSteps));
        Assert.False(FixStepsPresenter.Allows("SQLT-X", null));
        Assert.True(FixStepsPresenter.Allows("VA-001", null));
    }

    // ───────── plan-probe producer (P02) ─────────

    private static PlanStatement Stmt(long cpu, string db, string? obj, params ImplicitConversionFinding[] conv) =>
        new(db, obj, "SELECT Name FROM dbo.Customer WHERE AccountCode = @p", 10, cpu,
            new PlanFindings(conv, Array.Empty<NonSargableFinding>(), Array.Empty<string>(), Array.Empty<string>()), null);

    private static ImplicitConversionFinding Conv(string db, string table, string col) =>
        new($"{db}.dbo.{table}.{col}", "nvarchar(20)") { Database = db, Schema = "dbo", Table = table, ColumnName = col };

    [Fact]
    public void Plan_probe_implicit_conversions_become_subjects_worst_first()
    {
        var snap = new PlanCacheSnapshot
        {
            Statements = new[]
            {
                Stmt(100, "AppDb", null, Conv("AppDb", "Customer", "AccountCode")),
                Stmt(900, "AppDb", "dbo.usp_Find", Conv("AppDb", "Invoice", "Ref")),
                Stmt(500, "master", "dbo.sp_x", Conv("master", "T", "c")),                         // SQL Server's own object: left out
                Stmt(400, "AppDb", null, new ImplicitConversionFinding("Ref", "nvarchar(20)")),     // parts not in the plan: not a subject
            },
        };
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.ImplicitConversion, snap);
        Assert.Equal(PlanProbeOutcomeKind.Offenders, o.Kind);
        var subjects = o.Subjects.Cast<ImplicitConversionSubject>().ToList();
        Assert.Equal(new[] { "Invoice", "Customer" }, subjects.Select(s => s.Object));
        Assert.Equal("AppDb.dbo.usp_Find \"SELECT Name FROM dbo.Customer WHERE AccountCode = @p\"", subjects[0].QueryLabel);
        Assert.Equal("nvarchar(20)", subjects[0].ConvertedTo);
        Assert.Null(subjects[0].DeclaredType);

        var r = new CheckResult { CheckId = "SQLT-CUSTOM-IMPLICIT-CONVERSION-SEEK", Passed = false };
        ObjectFixProducer.ApplySubjects(r, o.Subjects, OffenderReaderTests.EntitledToFixSteps, ServerTraits.Unknown, NullLogger.Instance);
        Assert.Equal("[AppDb].[dbo].[Invoice].[Ref]", r.ObjectFixes![0].Target);
        Assert.Equal(FixKind.Instruction, r.ObjectFixes[0].Kind);
    }

    [Fact]
    public void I6_plan_probe_subjects_compose_nothing_without_the_entitlement()
    {
        // Gate N1 (2026-10-14): the source gate in ApplySubjects had no test; removing it left every lane test green.
        var subjects = new FixSubject[]
        {
            new ImplicitConversionSubject("AppDb", "dbo", "Invoice", "Ref", "nvarchar(20)", null, "AppDb.dbo.usp_Find \"SELECT 1\""),
        };
        var r = new CheckResult { CheckId = "SQLT-CUSTOM-IMPLICIT-CONVERSION-SEEK", Passed = false };
        ObjectFixProducer.ApplySubjects(r, subjects, new NotEntitled(), ServerTraits.Unknown, NullLogger.Instance);
        Assert.True(r.ObjectFixes is null || r.ObjectFixes.Count == 0);

        var control = new CheckResult { CheckId = "SQLT-CUSTOM-IMPLICIT-CONVERSION-SEEK", Passed = false };
        ObjectFixProducer.ApplySubjects(control, subjects, OffenderReaderTests.EntitledToFixSteps, ServerTraits.Unknown, NullLogger.Instance);
        Assert.Single(control.ObjectFixes!);
    }

    [Fact]
    public void Other_plan_probe_keys_carry_no_subjects()
    {
        var snap = new PlanCacheSnapshot { Statements = new[] { Stmt(100, "AppDb", null, Conv("AppDb", "Customer", "AccountCode")) } };
        Assert.Empty(PlanProbeEvaluator.Evaluate(PlanProbeKeys.NonSargable, snap).Subjects);
    }

    // ───────── alerts (F12) ─────────

    [Fact]
    public void Vlf_alert_advice_is_the_composer_summary_for_the_worst_database()
    {
        var rows = new List<(string, long)> { ("Small", 80), ("Busy", 1560), ("Mid", 700) };
        Assert.Equal("In a quiet window, back up the log of [Busy] first if it uses FULL or BULK_LOGGED recovery, then shrink its log file and regrow it to a fixed size with a fixed autogrowth in MB.",
            AlertSubjectResolver.VlfAdvice(rows));
        Assert.Equal(ObjectFixComposer.Summarize(new LogGrowthSubject("Busy", null, null, null, 1560, null, null, null, null)),
            AlertSubjectResolver.VlfAdvice(rows));
        Assert.Null(AlertSubjectResolver.VlfAdvice(new List<(string, long)>()));
    }
}
