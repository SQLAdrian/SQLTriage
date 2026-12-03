/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// The change verification loop's own PainNow sample (lane change-plan-painnow-ib, 2026-10-23):
/// <see cref="PainNowSampler.ChangeCheckBatch"/> and <see cref="PainNowSampler.ChangeCheckSnapshot"/>. Pure: no server.
/// (1) <see cref="PainNowSampler.Batch"/> is still built from the shared fragments, in order, so the panel's batch and the
/// change check's batch read waits, tempdb waiters and the start time from ONE source. (2) The change check's snapshot marks
/// every section it did not read as unavailable with one fixed reason, enumerated from the <see cref="PainNowSampler.Sections"/>
/// constants by reflection, so a section added later is unread-and-marked or read-and-declared, never silently empty.
/// The parse-tree and IL halves are ChangeCheckSampleNoTextCensusTests (full profile); the on-the-wire columns are
/// PainNowLiveTests.Live_the_change_check_sample_reads_only_what_the_loop_consumes.
/// </summary>
public sealed class PainNowChangeCheckSampleTests
{
    /// <summary>
    /// The DECLARED result sets of <see cref="PainNowSampler.ChangeCheckBatch"/>, in order. Read by the census (parse tree)
    /// and by the live test (SqlDataReader.GetName on the wire). None of these names is a text, plan or handle column
    /// (the census asserts that against FreezeReadHashOnlyTests.TextColumns).
    /// </summary>
    internal static readonly string[][] Shape =
    {
        new[] { "sampled_utc", "start_time", "hadr" },
        new[] { "section", "number", "message" },
        new[] { "wait_type", "tasks", "wait_ms", "signal_ms" },
        new[] { "tasks" },
    };

    private static readonly (string Name, string Text)[] Fragments =
    {
        (nameof(PainNowSampler.HeadSql), PainNowSampler.HeadSql),
        (nameof(PainNowSampler.DeclareTempdbSql), PainNowSampler.DeclareTempdbSql),
        (nameof(PainNowSampler.StartupSql), PainNowSampler.StartupSql),
        (nameof(PainNowSampler.WaitsSql), PainNowSampler.WaitsSql),
        (nameof(PainNowSampler.TempdbSql), PainNowSampler.TempdbSql),
        (nameof(PainNowSampler.SelectScalarsErrWaitsSql), PainNowSampler.SelectScalarsErrWaitsSql),
        (nameof(PainNowSampler.SelectTempdbSql), PainNowSampler.SelectTempdbSql),
    };

    [Fact]
    public void Batch_still_holds_every_shared_fragment_in_order()
    {
        var at = -1;
        foreach (var (name, text) in Fragments)
        {
            var i = PainNowSampler.Batch.IndexOf(text, StringComparison.Ordinal);
            Assert.True(i > at, $"{name} is missing from Batch or out of order (found at {i}, previous fragment at {at})");
            Assert.Equal(i, PainNowSampler.Batch.LastIndexOf(text, StringComparison.Ordinal));
            at = i;
        }
        Assert.StartsWith(PainNowSampler.HeadSql, PainNowSampler.Batch, StringComparison.Ordinal);
        Assert.Equal(string.Concat(Fragments.Select(f => f.Text)), PainNowSampler.ChangeCheckBatch);
    }

    private static HashSet<string> AllSections() =>
        typeof(PainNowSampler.Sections).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void The_change_check_snapshot_marks_every_unread_section()
    {
        var all = AllSections();
        Assert.True(all.Count >= 10, $"liveness: reflection found {all.Count} section constants");
        var read = PainNowSampler.ChangeCheckReadSections.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unread = PainNowSampler.ChangeCheckUnreadSections.ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Empty(read.Intersect(unread));
        Assert.True(all.SetEquals(read.Union(unread)),
            "every PainNowSampler.Sections constant is either read by the change check or marked unread: missing ["
            + string.Join(", ", all.Except(read).Except(unread)) + "]");

        var snap = PainNowSampler.ChangeCheckSnapshot("srv", new DateTime(2026, 10, 23, 0, 0, 0, DateTimeKind.Utc), DateTime.UnixEpoch,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), new List<WaitStatRow> { new("X", 1, 2, 3) }, new TempdbRow(0));
        Assert.True(unread.SetEquals(snap.Unavailable.Keys), "Unavailable is exactly the unread sections: [" + string.Join(", ", snap.Unavailable.Keys) + "]");
        Assert.All(snap.Unavailable.Values, v => Assert.Equal(PainNowSampler.NotReadByTheChangeCheck, v));
        foreach (var s in read) Assert.True(snap.Has(s), $"{s} was read");
        foreach (var s in unread) Assert.False(snap.Has(s), $"{s} was not read, so Has must be false");
        Assert.Null(snap.HadrEnabled);
        Assert.Single(snap.Waits);
        Assert.NotNull(snap.Tempdb);
        Assert.Equal(DateTime.UnixEpoch, snap.SqlServerStartTime);
    }

    [Fact]
    public void A_read_sections_real_failure_is_kept()
    {
        var failed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [PainNowSampler.Sections.Waits] = "error 300: VIEW SERVER STATE permission was denied" };
        var snap = PainNowSampler.ChangeCheckSnapshot("srv", DateTime.UtcNow, null, failed, new List<WaitStatRow>(), null);
        Assert.False(snap.Has(PainNowSampler.Sections.Waits));
        Assert.Equal("error 300: VIEW SERVER STATE permission was denied", snap.Unavailable[PainNowSampler.Sections.Waits]);
        Assert.Equal(PainNowSampler.ChangeCheckUnreadSections.Length + 1, snap.Unavailable.Count);
    }
}
