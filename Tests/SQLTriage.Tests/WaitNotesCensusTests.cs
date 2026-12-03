/* In the name of God, the Merciful, the Compassionate */

// The per-wait notes (Data/Services/WaitAnalysis/WaitNotesTable.cs, GENERATED from the lane's researched JSON). This
// census enumerates WaitNotes.All, the real table, and holds each note to the brief: three fields of at most 25 words,
// no em-dash, no "but", at least one source on sqlskills.com or learn.microsoft.com, prefix keys ending "_", and the
// corpus relations of critic finding C5.

using System;
using System.Linq;
using SQLTriage.Data.Services.WaitAnalysis;
using Xunit;

namespace SQLTriage.Tests;

public class WaitNotesCensusTests
{
    [Fact]
    public void Every_note_keeps_the_word_cap_and_the_voice_rules()
    {
        Assert.NotEmpty(WaitNotes.All);
        foreach (var n in WaitNotes.All)
            foreach (var (name, text) in new[] { ("meaning", n.Meaning), ("problemWhen", n.ProblemWhen), ("checkNext", n.CheckNext) })
            {
                Assert.False(string.IsNullOrWhiteSpace(text), n.Key + "." + name + " is empty");
                var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
                Assert.True(words <= 25, $"{n.Key}.{name} has {words} words (cap 25)");
                Assert.DoesNotContain("—", text);
                Assert.DoesNotMatch(@"(?i)\bbut\b", text);
            }
    }

    [Fact]
    public void Every_note_cites_sqlskills_or_microsoft_learn()
    {
        foreach (var n in WaitNotes.All)
        {
            Assert.NotEmpty(n.Sources);
            Assert.Contains(n.Sources, s =>
                s.Url.StartsWith("https://www.sqlskills.com/", StringComparison.Ordinal)
                || s.Url.StartsWith("https://learn.microsoft.com/", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Keys_are_unique_and_prefix_keys_end_with_an_underscore()
    {
        Assert.Equal(WaitNotes.All.Count, WaitNotes.All.Select(n => n.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var n in WaitNotes.All)
            Assert.Equal(n.IsPrefix, n.Key.EndsWith("_", StringComparison.Ordinal));
    }

    [Fact]
    public void Corpus_relations_follow_critic_finding_C5()
    {
        string[] configOnly = { "SQLT-CORE-00580", "SQLT-BPCHK-00220-PARALLELISM-MAXDOP", "SQLT-CUSTOM-MAXDOP", "SQLT-BPCHK-00620-IS-TF8048-APPLICABLE" };
        foreach (var n in WaitNotes.All.Where(n => n.CorpusCheckId != null))
        {
            Assert.Contains(n.CorpusRelation!, new[] { "Tested by", "Related check" });
            if (configOnly.Contains(n.CorpusCheckId!)) Assert.Equal("Related check", n.CorpusRelation);
            Assert.False(n.Key.StartsWith("PAGEIOLATCH", StringComparison.Ordinal) && n.CorpusCheckId == "SQLT-FRONTIER-LATCH-PRESSURE");
            Assert.False(n.Key == "WRITELOG" && n.CorpusCheckId == "SQLT-FRONTIER-AUTOGROWTH-IO-STALL");
        }
    }

    [Fact]
    public void The_family_waits_and_the_briefs_named_waits_all_have_a_note()
    {
        string[] covered =
        {
            "WRITELOG", "PAGEIOLATCH_SH", "PAGEIOLATCH_EX", "CXPACKET", "CXSYNC_PORT", "CXSYNC_CONSUMER", "CXCONSUMER",
            "RESOURCE_SEMAPHORE", "LCK_M_X", "LCK_M_S", "ASYNC_NETWORK_IO", "OLEDB", "PREEMPTIVE_OS_AUTHENTICATIONOPS",
            "THREADPOOL", "SOS_SCHEDULER_YIELD",
        };
        foreach (var w in covered) Assert.True(WaitNotes.For(w) != null, w + " has no note");
    }
}
