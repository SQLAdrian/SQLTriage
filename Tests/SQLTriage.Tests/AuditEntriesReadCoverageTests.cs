/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane audit-bundle-event-total (2026-10-19): <see cref="AuditLogService.ReadEntries"/> names every
    /// segment in its window that it could not read (the silent GetEntries it once sat beside is deleted,
    /// lane bundle-audit-log-unread-segments). Real segments written by the production writer; a
    /// held segment is a real FileShare.None handle (precedent AuditChainUnreadableSegmentTests). A held
    /// segment costs about 0.2 s (three open attempts), so no test sleeps.
    /// </summary>
    public class AuditEntriesReadCoverageTests : IDisposable
    {
        private readonly List<string> _dirs = new();

        private string NewDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "audit-readentries-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return dir;
        }

        public void Dispose()
        {
            foreach (var dir in _dirs)
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* test cleanup; ignore */ }
            }
            GC.SuppressFinalize(this);
        }

        private static AuditLogService Open(string dir) => new(dir, startFlushTimer: false);

        private static string[] Segments(string dir) =>
            Directory.GetFiles(dir, "audit-*.jsonl")
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();

        private static void Seed(AuditLogService svc, int n, string prefix = "srv")
        {
            for (int i = 0; i < n; i++) svc.LogConnectionAttempt($"{prefix}{i}", success: true);
            svc.Flush();
        }

        private static bool IsServer(AuditLogEntry e, string prefix) =>
            e.Details.TryGetValue("ServerName", out var s) && s.StartsWith(prefix, StringComparison.Ordinal);

        private static int NonBlankLines(string path) =>
            File.ReadAllLines(path).Count(l => !string.IsNullOrWhiteSpace(l));

        private static DateTime From => DateTime.UtcNow.AddDays(-3);
        private static DateTime To => DateTime.UtcNow.AddDays(1);

        // ── (b) an open/read failure: nothing of the file read, named with the chain's reason ──

        [Fact]
        public void A_held_older_segment_is_named_unread_and_the_other_segment_is_still_returned()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            using (var seeder = Open(dir)) Seed(seeder, 3, "early");
            var olderName = $"audit-{DateTime.UtcNow.AddDays(-1):yyyy-MM-dd}.jsonl"; // in the window, sorts first
            var older = Path.Combine(dir, olderName);
            File.Move(Segments(dir).Single(), older);

            using var svc = Open(dir);
            Seed(svc, 2, "late");
            Assert.Equal(2, Segments(dir).Length);
            var from = From;
            var to = To;
            int olderEntries = NonBlankLines(older);

            var control = svc.ReadEntries(from, to);
            Assert.True(control.Complete);
            Assert.Contains(control.Entries, e => IsServer(e, "early"));
            Assert.Equal(control.Entries.Count.ToString("N0"), control.CountText());

            AuditEntriesRead held;
            using (new FileStream(older, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                held = svc.ReadEntries(from, to);

            Assert.False(held.Complete);
            var seg = Assert.Single(held.UnreadSegments);
            Assert.Equal(olderName, seg.FileName);
            Assert.Equal("it was locked by another open handle", seg.Reason);
            Assert.False(seg.Partial);

            Assert.DoesNotContain(held.Entries, e => IsServer(e, "early"));
            Assert.Contains(held.Entries, e => IsServer(e, "late1"));
            Assert.Equal(control.Entries.Count - olderEntries, held.Entries.Count);

            Assert.Equal(
                $"At least {held.Entries.Count:N0}. 1 audit log file could not be read, so its events are not counted: " +
                $"{olderName} (it was locked by another open handle).",
                held.CountText());
        }

        [Fact]
        public void A_held_newest_segment_with_nothing_else_read_says_Not_known_never_zero()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            using var svc = Open(dir);
            Seed(svc, 3);
            var segment = Segments(dir).Single();

            AuditEntriesRead held;
            using (new FileStream(segment, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                held = svc.ReadEntries(From, To);

            Assert.Empty(held.Entries);
            var seg = Assert.Single(held.UnreadSegments);
            Assert.Equal(Path.GetFileName(segment), seg.FileName);
            Assert.Equal("it was locked by another open handle", seg.Reason);
            Assert.StartsWith("Not known. 1 audit log file could not be read", held.CountText(), StringComparison.Ordinal);
            Assert.DoesNotContain("At least 0", held.CountText(), StringComparison.Ordinal);
        }

        // ── (c) a line that does not parse: earlier lines kept, the file named as read in part ──

        [Fact]
        public void A_malformed_line_mid_segment_keeps_the_earlier_lines_and_names_the_segment_as_partial()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            using var svc = Open(dir);
            Seed(svc, 3);
            var segment = Segments(dir).Single();
            var lines = File.ReadAllLines(segment).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
            Assert.True(lines.Count >= 3, "fixture: the seeded segment has fewer lines than seeded");
            lines.Insert(1, "{\"Timestamp\":\"2026-10-16T0");
            File.WriteAllText(segment, string.Join("\n", lines) + "\n");

            var read = svc.ReadEntries(From, To);

            Assert.Single(read.Entries);                                  // line 1 kept
            var seg = Assert.Single(read.UnreadSegments);
            Assert.Equal(Path.GetFileName(segment), seg.FileName);
            Assert.True(seg.Partial);
            Assert.Equal("line 2 could not be parsed, so the lines after it were not read", seg.Reason);
            Assert.Equal(
                $"At least 1. 1 audit log file was read only in part, so its later events are not counted: " +
                $"{Path.GetFileName(segment)} (line 2 could not be parsed, so the lines after it were not read).",
                read.CountText());
        }

        // ── (d) a torn final line while another writer holds the append lock is NOT a gap ──

        /// <summary>Runs ReadEntries while a second thread holds the service's append mutex (the
        /// helper AuditChainUnreadableSegmentTests uses for VerifyChain's same predicate). Costs the
        /// 5 s append-lock timeout once.</summary>
        private static AuditEntriesRead ReadWhileAnotherWriterHoldsTheAppendLock(AuditLogService svc, string dir)
        {
            var key = InstallFolderKey.Of(dir);
            Mutex? mutex = null;
            foreach (var name in new[] { $@"Global\SQLTriage.AuditLog.{key}", $@"Local\SQLTriage.AuditLog.{key}" })
                if (Mutex.TryOpenExisting(name, out mutex)) break;
            Assert.NotNull(mutex);

            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                mutex!.WaitOne();
                held.Set();
                release.Wait();
                mutex.ReleaseMutex();
            }) { IsBackground = true };
            holder.Start();
            try
            {
                Assert.True(held.Wait(TimeSpan.FromSeconds(10)));
                return svc.ReadEntries(From, To);
            }
            finally
            {
                release.Set();
                holder.Join(TimeSpan.FromSeconds(10));
                mutex!.Dispose();
            }
        }

        [Fact]
        public void A_torn_final_line_of_the_newest_segment_is_not_named_while_another_writer_holds_the_append_lock()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            using var svc = Open(dir);
            Seed(svc, 3);
            var segment = Segments(dir).Single();
            File.AppendAllText(segment, "{\"Timestamp\":\"2026-10-16T0");

            // With the lock taken, no SQLTriage writer is mid-append: the torn line is a fact about the bytes.
            var locked = svc.ReadEntries(From, To);
            Assert.True(Assert.Single(locked.UnreadSegments).Partial);

            // With another writer holding it, the same line is the next entry in flight: not a gap.
            var underWriter = ReadWhileAnotherWriterHoldsTheAppendLock(svc, dir);
            Assert.True(underWriter.Complete);
            Assert.Empty(underWriter.UnreadSegments);
            Assert.Equal(locked.Entries.Count, underWriter.Entries.Count);
            Assert.Equal(underWriter.Entries.Count.ToString("N0"), underWriter.CountText());
        }

        // ── The formatter: plural, both kinds, the five-name cap ──

        [Fact]
        public void The_formatter_names_up_to_five_files_per_kind_unread_first()
        {
            var unread = Enumerable.Range(1, 7)
                .Select(i => new AuditUnreadSegment($"a{i}.jsonl", "access was denied", Partial: false));
            var readInPart = new[] { new AuditUnreadSegment("p.jsonl", "line 4 could not be parsed, so the lines after it were not read", Partial: true) };
            var read = new AuditEntriesRead(new List<AuditLogEntry>(), readInPart.Concat(unread).ToList());

            Assert.Equal(
                "Not known. 7 audit log files could not be read, so their events are not counted: " +
                "a1.jsonl (access was denied); a2.jsonl (access was denied); a3.jsonl (access was denied); " +
                "a4.jsonl (access was denied); a5.jsonl (access was denied) and 2 more. " +
                "1 audit log file was read only in part, so its later events are not counted: " +
                "p.jsonl (line 4 could not be parsed, so the lines after it were not read).",
                read.CountText());
            Assert.Equal(
                "This list may be incomplete. 7 audit log files could not be read: " +
                "a1.jsonl (access was denied); a2.jsonl (access was denied); a3.jsonl (access was denied); " +
                "a4.jsonl (access was denied); a5.jsonl (access was denied) and 2 more. Their entries are not shown. " +
                "1 audit log file was read only in part: " +
                "p.jsonl (line 4 could not be parsed, so the lines after it were not read). Its later entries are not shown.",
                read.ListBannerText());
            Assert.StartsWith("This export may be incomplete. 7 audit log files", read.ExportNoteText(), StringComparison.Ordinal);
        }
    }
}
