/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Findings;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// The one composer of a fired alert's message (brief R2, lane findings-name-the-object 2026-10-14):
/// <c>AlertEvaluationService.ComposeAlertMessage</c>. No subject = FormatMessage's sentence byte for byte (so the seven
/// existing FormatMessage test files keep their meaning); a subject = that sentence, then the subject, then
/// "What to do: {advice}"; the subject sentence is capped at 280 characters with "+N more".
/// </summary>
public sealed class AlertMessageComposerTests
{
    private readonly ITestOutputHelper _out;
    public AlertMessageComposerTests(ITestOutputHelper output) => _out = output;

    private static AlertDefinition Alert(string id = "blocked_sessions_count", string unit = "count") => new()
    {
        Id = id, Name = "Composer " + id, Enabled = true, Severity = "Warning", Operator = "greater_than", Unit = unit,
        Thresholds = new AlertThresholds { Warning = 5, Critical = 15 },
    };

    public static IEnumerable<object[]> Bases() => new[]
    {
        new object[] { FiringBasis.Fixed(5), "Warning" },
        new object[] { FiringBasis.Fixed(15), "Critical" },
        new object[] { FiringBasis.Unknown(), "Warning" },
        new object[] { FiringBasis.Deviation(4, 75, 50), "Warning" },
    };

    [Theory]
    [MemberData(nameof(Bases))]
    public void NoSubject_isFormatMessageByteForByte(FiringBasis basis, string severity)
    {
        var a = Alert();
        Assert.Equal(AlertEvaluationService.FormatMessage(a, "SRV", 7, basis, severity),
                     AlertEvaluationService.ComposeAlertMessage(a, "SRV", 7, basis, severity, null));
        Assert.Equal(AlertEvaluationService.FormatMessage(a, "SRV", 7, basis, severity),
                     // Stage A1 (ruling R1): a subject with a blank sentence cannot be built any more (a row's label is never
                     // blank; AlertSubjectRowsTests proves zero rows throw), so the no-sentence case is the null subject.
                     AlertEvaluationService.ComposeAlertMessage(a, "SRV", 7, basis, severity, null));
    }

    [Fact]
    public void NoSubject_neverCheckedArm_isReachedThroughTheComposerUnchanged()
    {
        var a = Alert(AlertEvaluationService.IntegrityCheckOverdueId, "hours");
        var hours = (DateTime.UtcNow - AlertEvaluationService.SqlServerNoDate).TotalHours;
        var expected = AlertEvaluationService.FormatMessage(a, "SRV", hours, FiringBasis.Fixed(168), "Warning");
        Assert.StartsWith("Never checked", expected);
        Assert.Equal(expected, AlertEvaluationService.ComposeAlertMessage(a, "SRV", hours, FiringBasis.Fixed(168), "Warning", null));
        // With a subject the never-checked sentence (which ends in a full stop) is kept whole, then the subject.
        var with = AlertEvaluationService.ComposeAlertMessage(a, "SRV", hours, FiringBasis.Fixed(168), "Warning",
            new AlertSubject(new[] { new FindingObject("db1", "", "", "database", "", null, "oldest check") }, 1, "Oldest: ", null, "Run DBCC CHECKDB."));
        Assert.Equal(expected + " Oldest: db1. What to do: Run DBCC CHECKDB.", with);
    }

    [Fact]
    public void Subject_isAppended_thenTheAdvice()
    {
        var a = Alert();
        var core = AlertEvaluationService.FormatMessage(a, "SRV", 7, FiringBasis.Fixed(5), "Warning");
        var msg = AlertEvaluationService.ComposeAlertMessage(a, "SRV", 7, FiringBasis.Fixed(5), "Warning",
            new AlertSubject(new[] { new FindingObject("", "", "86", "session", "7", "sessions", "head blocker") }, 1, "Head blocker SPID ",
                " (sqlt_load_shop) blocks 7 sessions (1 directly), longest 90 s, on sqlt_load_shop.dbo.HotRow",
                AlertSubjectCatalogue.BlockingAdvice));
        _out.WriteLine(msg);
        Assert.Equal(core + ". Head blocker SPID 86 (sqlt_load_shop) blocks 7 sessions (1 directly), longest 90 s, on "
            + "sqlt_load_shop.dbo.HotRow. What to do: " + AlertSubjectCatalogue.BlockingAdvice, msg);
        Assert.Equal("7.0 (above the 5.0 warning threshold)", core);   // the core is unchanged
    }

    [Fact]
    public void Subject_withoutAdvice_endsAtTheSubject()
    {
        var msg = AlertEvaluationService.ComposeAlertMessage(Alert(), "SRV", 7, FiringBasis.Fixed(5), "Warning", new AlertSubject(new[] { new FindingObject("db1", "", "", "database", "", null, "r") }, 1, "On ", ".", null));
        Assert.EndsWith("threshold). On db1.", msg);
    }

    [Fact]
    public void SubjectSentence_isCappedAt280_withPlusNMore()
    {
        var names = Enumerable.Range(1, 9).Select(i => $"[database_{i:00}_{new string('x', 30)}].[dbo].[table_{new string('y', 30)}]").ToList();
        var sentence = AlertSubjectResolver.WorstList("Most VLFs: ", names, null);
        _out.WriteLine($"{sentence.Length}: {sentence}");
        Assert.True(sentence.Length <= AlertSubjectResolver.MaxSentenceChars, $"{sentence.Length} > 280");
        Assert.Contains("+", sentence);
        Assert.Matches(@"; \+\d+ more$", sentence);
        // Never cut mid-name: every listed name is whole.
        var listed = sentence.Substring("Most VLFs: ".Length, sentence.IndexOf("; +", StringComparison.Ordinal) - "Most VLFs: ".Length).Split(", ");
        Assert.All(listed, n => Assert.Contains(n, names));
        var more = int.Parse(sentence.Substring(sentence.LastIndexOf('+') + 1).Split(' ')[0]);
        Assert.Equal(names.Count, listed.Length + more);

        // Three short names fit, the rest are counted.
        Assert.Equal("Most VLFs: a 9 VLFs, b 8 VLFs, c 7 VLFs; +2 more",
            AlertSubjectResolver.WorstList("Most VLFs: ", new[] { "a 9 VLFs", "b 8 VLFs", "c 7 VLFs", "d 6 VLFs", "e 5 VLFs" }, null));

        // The cap: a one-row subject whose label is 600 characters. Since stage A1 the subject's own composer
        // (WorstList, through AlertSubject.Sentence) already caps it; the Cap inside ComposeAlertMessage is now defensive only.
        var huge = new AlertSubject(new[] { new FindingObject("", "", new string('z', 600), "table", "", null, "r") }, 1, "", null, null);
        Assert.True(huge.Sentence.Length <= AlertSubjectResolver.MaxSentenceChars, $"{huge.Sentence.Length} > 280");
        Assert.EndsWith("...", huge.Sentence);
        var msg = AlertEvaluationService.ComposeAlertMessage(Alert(), "SRV", 7, FiringBasis.Fixed(5), "Warning", huge);
        var appended = msg.Substring(msg.IndexOf("). ", StringComparison.Ordinal) + 3);
        Assert.True(appended.Length <= AlertSubjectResolver.MaxSentenceChars, $"appended subject is {appended.Length} chars");
        Assert.EndsWith("...", appended);
    }
}
