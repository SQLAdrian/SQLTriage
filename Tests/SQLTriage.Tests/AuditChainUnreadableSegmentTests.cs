/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// A failure to READ the audit log is not a tamper finding (lane
    /// audit-chain-reports-broken-when-log-file-locked, 2026-10-16).
    /// <para>
    /// THE INCIDENT (kit 4613 preview copy, 2026-10-15 18:48 NZDT): another process held the day's
    /// segment open for append, the on-demand check's <c>File.ReadLines</c> failed with a sharing
    /// violation, and the outer catch filed "Audit chain verification: BROKEN, 0 entries examined".
    /// The scheduled check four minutes earlier had said INTACT.
    /// </para>
    /// <para>
    /// Every fixture is written by the production signer; the hold on a segment is a real Windows
    /// file handle, taken AFTER the flush so the bytes on disk are complete.
    /// </para>
    /// </summary>
    public class AuditChainUnreadableSegmentTests : IDisposable
    {
        private readonly System.Collections.Generic.List<string> _dirs = new();

        private string NewDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "audit-unreadable-" + Guid.NewGuid().ToString("N"));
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

        /// <summary>Writes <paramref name="n"/> signed entries and flushes them to disk.</summary>
        private static void Seed(AuditLogService svc, int n, string prefix = "srv")
        {
            for (int i = 0; i < n; i++) svc.LogConnectionAttempt($"{prefix}{i}", success: true);
            svc.Flush();
        }

        // ── T1: the incident's direct analogue ────────────────────────────────

        [Fact]
        public void A_segment_held_exclusively_reports_Unreadable_not_Broken()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            using var svc = Open(dir);
            Seed(svc, 3);
            var segment = Segments(dir).Single();

            AuditLogService.ChainVerificationResult result;
            using (new FileStream(segment, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                result = svc.VerifyChain("test");

            Assert.Equal(AuditLogService.ChainVerificationStatus.Unreadable, result.Status);
            Assert.Equal("UNREADABLE", result.StatusLabel);
            Assert.Equal(0, result.BrokenCount);
            Assert.Equal(0, result.LinkBreakCount);
            Assert.False(result.Intact);
            Assert.Equal(0, result.EntryCount);
            Assert.Contains(Path.GetFileName(segment), result.FirstUnreadableDetail);
            Assert.Contains("it was locked by another open handle", result.StatusDetail);
            Assert.Contains("This is not a tamper finding.", result.StatusDetail);
            Assert.DoesNotContain("tampering until proven otherwise", result.StatusDetail);
            Assert.Equal(AuditSeverity.Warning, AuditLogService.SeverityFor(result.Status));
            // Zero examined: the checked-entries sentence must not claim a check that never ran.
            Assert.Contains("It stopped before checking any entries.", result.StatusDetail);
            Assert.DoesNotContain("entries were checked", result.StatusDetail);

            // Released, the same chain reads INTACT: nothing about the bytes was ever in question.
            Assert.Equal(AuditLogService.ChainVerificationStatus.Intact, svc.VerifyChain("test").Status);
        }

        /// <summary>
        /// The three {2} sentences, whole and exact (A2.4; the K &gt; 0 wording is Adrian's, approved
        /// 2026-10-16): N = 0, K = 0, and K of N not checkable against a signing key.
        /// </summary>
        [Theory]
        [InlineData(0, 0, "It stopped before checking any entries.")]
        [InlineData(5, 0, "Those 5 entries were checked and none failed.")]
        [InlineData(5, 2, "Of those 5 entries, 3 were checked and none failed; 2 could not be checked against a signing key.")]
        public void Unreadable_detail_says_how_many_entries_were_checked(int examined, int unchecked_, string sentence)
        {
            var result = new AuditLogService.ChainVerificationResult(
                Intact: false, EntryCount: examined, FirstEntry: null, LastEntry: null, VerifiedAt: DateTime.UtcNow,
                Status: AuditLogService.ChainVerificationStatus.Unreadable,
                UnverifiableCount: unchecked_,
                FirstUnreadableDetail: "audit-2026-10-15.jsonl (it was locked by another open handle)");

            Assert.Equal(
                "The audit-chain check could not read audit-2026-10-15.jsonl (it was locked by another open handle), " +
                $"so it stopped after {examined} entries. {sentence} The rest of the log was not checked, so this " +
                "result makes no claim about it. This is not a tamper finding. Run the check again.",
                result.StatusDetail);
        }

        /// <summary>
        /// The reason phrases a read failure can carry (A2.4: all five approved by Adrian as they
        /// stand). Four come from <c>UnreadableReasonFor</c>, read here by reflection because it is
        /// private; the fifth, "the newest entry was still being written", is the torn-line arm and
        /// is pinned by <see cref="A_torn_final_line_while_another_writer_holds_the_append_lock_is_Unreadable"/>.
        /// </summary>
        [Theory]
        [InlineData("notfound", "it was removed during the check")]
        [InlineData("dirnotfound", "it was removed during the check")]
        [InlineData("denied", "access was denied")]
        [InlineData("sharing", "it was locked by another open handle")]
        [InlineData("lock", "it was locked by another open handle")]
        [InlineData("other", "a read error occurred (IOException)")]
        public void Each_read_failure_has_its_approved_reason_phrase(string kind, string reason)
        {
            Exception ex = kind switch
            {
                "notfound" => new FileNotFoundException("x"),
                "dirnotfound" => new DirectoryNotFoundException("x"),
                "denied" => new UnauthorizedAccessException("x"),
                "sharing" => new IOException("x", unchecked((int)0x80070020)),
                "lock" => new IOException("x", unchecked((int)0x80070021)),
                _ => new IOException("x"),
            };
            var method = typeof(AuditLogService).GetMethod("UnreadableReasonFor", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(method);
            Assert.Equal(reason, (string)method!.Invoke(null, new object[] { ex })!);
        }

        // ── A2.3: the ladder. Indeterminate (Error) outranks Unreadable (Warning) ──

        [Fact]
        public void The_ladder_ranks_Indeterminate_above_Unreadable()
        {
            static AuditLogService.ChainVerificationStatus S(int broken = 0, bool stopped = false, int indeterminate = 0,
                                                             int unverifiable = 0, int restart = 0) =>
                AuditLogService.StatusFromWalk(broken, 0, 0, stopped, indeterminate, unverifiable, restart);

            Assert.Equal(AuditLogService.ChainVerificationStatus.Indeterminate, S(stopped: true, indeterminate: 1));
            Assert.Equal(AuditLogService.ChainVerificationStatus.Broken, S(broken: 1, stopped: true, indeterminate: 1));
            Assert.Equal(AuditLogService.ChainVerificationStatus.Unreadable, S(stopped: true, unverifiable: 1, restart: 1));
            Assert.Equal(AuditLogService.ChainVerificationStatus.Unverifiable, S(unverifiable: 1, restart: 1));
            Assert.Equal(AuditLogService.ChainVerificationStatus.Restarted, S(restart: 1));
            Assert.Equal(AuditLogService.ChainVerificationStatus.Intact, S());
            // Red outranks amber: the ladder and the severities agree.
            Assert.Equal(AuditSeverity.Error, AuditLogService.SeverityFor(AuditLogService.ChainVerificationStatus.Indeterminate));
            Assert.Equal(AuditSeverity.Warning, AuditLogService.SeverityFor(AuditLogService.ChainVerificationStatus.Unreadable));
        }

        /// <summary>An Indeterminate (or Broken) walk that ALSO stopped says so (A2.3).</summary>
        [Theory]
        [InlineData(AuditLogService.ChainVerificationStatus.Indeterminate)]
        [InlineData(AuditLogService.ChainVerificationStatus.Broken)]
        public void A_worse_verdict_over_a_stopped_walk_carries_the_stop_clause(AuditLogService.ChainVerificationStatus status)
        {
            var result = new AuditLogService.ChainVerificationResult(
                Intact: false, EntryCount: 4, FirstEntry: null, LastEntry: null, VerifiedAt: DateTime.UtcNow,
                Status: status, IndeterminateCount: 1, BrokenCount: status == AuditLogService.ChainVerificationStatus.Broken ? 1 : 0,
                FirstUnreadableDetail: "audit-2026-10-15.jsonl (access was denied)");

            Assert.Contains(
                " The check also stopped early: it could not read audit-2026-10-15.jsonl (access was denied), so " +
                "entries after that point were not examined.", result.StatusDetail);
        }

        // ── A2.2: the anchor fold escalates only, on the A2.3 ladder ──────────

        /// <summary>
        /// With an anchor-indeterminate finding present, every raw status folds to the WORSE of
        /// itself and Indeterminate. Unreadable now ranks below Indeterminate, so it escalates
        /// (the guard that held it at Unreadable hid an Error behind a Warning); Broken and
        /// Indeterminate stay where they are.
        /// </summary>
        [Theory]
        [InlineData(AuditLogService.ChainVerificationStatus.Intact, AuditLogService.ChainVerificationStatus.Indeterminate)]
        [InlineData(AuditLogService.ChainVerificationStatus.Restarted, AuditLogService.ChainVerificationStatus.Indeterminate)]
        [InlineData(AuditLogService.ChainVerificationStatus.Unverifiable, AuditLogService.ChainVerificationStatus.Indeterminate)]
        [InlineData(AuditLogService.ChainVerificationStatus.Unreadable, AuditLogService.ChainVerificationStatus.Indeterminate)]
        [InlineData(AuditLogService.ChainVerificationStatus.Indeterminate, AuditLogService.ChainVerificationStatus.Indeterminate)]
        [InlineData(AuditLogService.ChainVerificationStatus.Broken, AuditLogService.ChainVerificationStatus.Broken)]
        public void The_anchor_fold_escalates_only_on_the_new_ladder(
            AuditLogService.ChainVerificationStatus raw, AuditLogService.ChainVerificationStatus folded)
        {
            var dir = NewDir();
            using var svc = Open(dir);
            Assert.Null(svc.ChainTruncationDetail);
            typeof(AuditLogService).GetProperty(nameof(AuditLogService.ChainIndeterminateDetail))!
                .SetValue(svc, "the out-of-band anchor could not be read");

            var result = new AuditLogService.ChainVerificationResult(
                Intact: raw == AuditLogService.ChainVerificationStatus.Intact, EntryCount: 3, FirstEntry: null,
                LastEntry: null, VerifiedAt: DateTime.UtcNow, Status: raw,
                FirstUnreadableDetail: raw == AuditLogService.ChainVerificationStatus.Unreadable
                    ? "audit-2026-10-15.jsonl (it was locked by another open handle)" : null);

            Assert.Equal(folded, svc.FoldedStatusFor(result));
        }

        // ── A2.1 / A2.5: the torn-line arm's other two conditions ─────────────

        /// <summary>Runs VerifyChain while a second thread holds the service's append mutex.</summary>
        private static AuditLogService.ChainVerificationResult VerifyWhileAnotherWriterHoldsTheAppendLock(
            AuditLogService svc, string dir)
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
                return svc.VerifyChain("test");
            }
            finally
            {
                release.Set();
                holder.Join(TimeSpan.FromSeconds(10));
                mutex!.Dispose();
            }
        }

        /// <summary>
        /// A2.1 (C2's other half): with the append lock held elsewhere, a line that does not parse
        /// but is NOT the final non-blank line of the newest segment cannot be a half-appended
        /// write. It is a fact about the bytes, and stays BROKEN. Gate mutation g1 turns this red.
        /// </summary>
        [Fact]
        public void A_garbled_line_before_the_final_line_stays_Broken_while_another_writer_holds_the_append_lock()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            using var svc = Open(dir);
            Seed(svc, 3);
            var segment = Segments(dir).Single();
            var lines = File.ReadAllLines(segment).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
            lines.Insert(1, "{\"Timestamp\":\"2026-10-16T0");
            File.WriteAllText(segment, string.Join("\n", lines) + "\n");

            var result = VerifyWhileAnotherWriterHoldsTheAppendLock(svc, dir);

            Assert.Equal(AuditLogService.ChainVerificationStatus.Broken, result.Status);
            Assert.Null(result.FirstUnreadableDetail);
        }

        /// <summary>
        /// A2.5: with NO append mutex at all, the lock can never be taken, so "not held" says
        /// nothing about a concurrent writer. A torn final line then stays BROKEN.
        /// </summary>
        [Fact]
        public void A_torn_final_line_with_no_append_mutex_at_all_stays_Broken()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            using var svc = Open(dir);
            Seed(svc, 3);
            File.AppendAllText(Segments(dir).Single(), "{\"Timestamp\":\"2026-10-16T0");
            var field = typeof(AuditLogService).GetField("_appendMutex", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(field);
            var original = (Mutex?)field!.GetValue(svc);
            Assert.NotNull(original);
            field.SetValue(svc, null);
            original!.Dispose();

            var result = svc.VerifyChain("test");

            Assert.Equal(AuditLogService.ChainVerificationStatus.Broken, result.Status);
            Assert.Null(result.FirstUnreadableDetail);
        }

        // ── A2.6: an unreadable full sweep does not count as the week's full sweep ──

        [Fact]
        public void A_scheduled_full_run_that_stopped_unreadable_does_not_advance_the_full_sweep_clock()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            using var svc = Open(dir);
            Seed(svc, 3);
            var segment = Segments(dir).Single();
            var clock = typeof(AuditLogService).GetField("_lastFullChainVerifyUtc", BindingFlags.NonPublic | BindingFlags.Instance);
            var run = typeof(AuditLogService).GetMethod("RunScheduledVerification", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(clock);
            Assert.NotNull(run);
            Assert.Equal(DateTime.MinValue, (DateTime)clock!.GetValue(svc)!);

            using (new FileStream(segment, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                run!.Invoke(svc, null);
            Assert.Equal(AuditLogService.ChainVerificationStatus.Unreadable, svc.LastVerification!.Status);
            Assert.Equal(DateTime.MinValue, (DateTime)clock.GetValue(svc)!);

            // Readable again: the next tick is still a FULL run, and this one does count.
            run!.Invoke(svc, null);
            Assert.Null(svc.LastVerification!.FirstUnreadableDetail);
            Assert.NotEqual(DateTime.MinValue, (DateTime)clock.GetValue(svc)!);
        }

        // ── T2: the share-mode change itself ──────────────────────────────────

        /// <summary>
        /// Held the way ANOTHER WRITER holds it (write access, sharing reads only). A reader asking
        /// for share mode Read, which is what <c>File.ReadLines</c> asked for, fails beside that
        /// handle; the shared reader opens with share ReadWrite and reads. Mutation m1 (share back
        /// to Read) turns this red.
        /// </summary>
        [Fact]
        public void A_segment_held_by_another_writer_still_verifies_Intact()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            using var svc = Open(dir);
            Seed(svc, 3);
            var segment = Segments(dir).Single();

            AuditLogService.ChainVerificationResult result;
            using (new FileStream(segment, FileMode.Open, FileAccess.Write, FileShare.Read))
                result = svc.VerifyChain("test");

            Assert.Equal(AuditLogService.ChainVerificationStatus.Intact, result.Status);
            Assert.True(result.Intact);
            Assert.True(result.EntryCount >= 3);
            Assert.Null(result.FirstUnreadableDetail);
        }

        // ── T3: a break measured before the stop still wins ───────────────────

        [Fact]
        public void A_tampered_entry_before_a_locked_segment_is_still_Broken()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            string older;
            using (var svc = Open(dir)) Seed(svc, 3, "early");
            var first = Segments(dir).Single();
            older = Path.Combine(dir, "audit-2000-01-01.jsonl"); // sorts first, still a segment
            File.Move(first, older);

            using var verifier = Open(dir);
            Seed(verifier, 2, "late");
            var newest = Segments(dir)[^1];
            Assert.NotEqual(older, newest);

            var lines = File.ReadAllLines(older);
            var idx = Array.FindIndex(lines, l => l.Contains("early1", StringComparison.Ordinal));
            Assert.True(idx >= 0, "fixture: the entry to tamper with was not found");
            lines[idx] = lines[idx].Replace("early1", "earlyX", StringComparison.Ordinal);
            File.WriteAllLines(older, lines);

            AuditLogService.ChainVerificationResult result;
            using (new FileStream(newest, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                result = verifier.VerifyChain("test");

            Assert.Equal(AuditLogService.ChainVerificationStatus.Broken, result.Status);
            Assert.True(result.BrokenCount >= 1);
            Assert.NotNull(result.FirstUnreadableDetail);
            Assert.Contains(Path.GetFileName(newest), result.FirstUnreadableDetail);
            Assert.Contains("The check also stopped early", result.StatusDetail);
        }

        // ── The walk stops at the hole (no manufactured link break) ───────────

        [Fact]
        public void A_locked_older_segment_stops_the_walk_without_reading_past_the_hole()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            using (var svc = Open(dir)) Seed(svc, 3, "early");
            var older = Path.Combine(dir, "audit-2000-01-01.jsonl");
            File.Move(Segments(dir).Single(), older);

            using var verifier = Open(dir);
            Seed(verifier, 2, "late");

            AuditLogService.ChainVerificationResult result;
            using (new FileStream(older, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                result = verifier.VerifyChain("test");

            Assert.Equal(AuditLogService.ChainVerificationStatus.Unreadable, result.Status);
            Assert.Equal(0, result.EntryCount);
            Assert.Equal(0, result.LinkBreakCount);
            Assert.Null(result.HeadSignature);
            Assert.Contains("audit-2000-01-01.jsonl", result.FirstUnreadableDetail);
        }

        // ── C2: a torn final line ─────────────────────────────────────────────

        /// <summary>
        /// Another SQLTriage writer holds the append mutex (so this reader cannot take it, and a
        /// half-appended line is possible): a final line that does not parse is "still being
        /// written", Unreadable. Costs the append lock's 5 s wait.
        /// </summary>
        [Fact]
        public void A_torn_final_line_while_another_writer_holds_the_append_lock_is_Unreadable()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            using var svc = Open(dir);
            Seed(svc, 3);
            var segment = Segments(dir).Single();
            File.AppendAllText(segment, "{\"Timestamp\":\"2026-10-16T0");

            var key = InstallFolderKey.Of(dir);
            Mutex? mutex = null;
            foreach (var name in new[] { $@"Global\SQLTriage.AuditLog.{key}", $@"Local\SQLTriage.AuditLog.{key}" })
                if (Mutex.TryOpenExisting(name, out mutex)) break;
            Assert.NotNull(mutex); // the service opened it in its constructor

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
            AuditLogService.ChainVerificationResult result;
            try
            {
                Assert.True(held.Wait(TimeSpan.FromSeconds(10)));
                result = svc.VerifyChain("test");
            }
            finally
            {
                release.Set();
                holder.Join(TimeSpan.FromSeconds(10));
                mutex!.Dispose();
            }

            Assert.Equal(AuditLogService.ChainVerificationStatus.Unreadable, result.Status);
            Assert.Equal(0, result.BrokenCount);
            Assert.Equal(3, result.EntryCount);
            Assert.Contains("the newest entry was still being written", result.StatusDetail);
            // The partial segment does not advance the head.
            Assert.Null(result.HeadSignature);
        }

        /// <summary>
        /// The same torn line with the append mutex FREE: no SQLTriage writer can be mid-append, so
        /// a line that does not parse is a fact about the bytes on disk. Today's verdict, kept.
        /// </summary>
        [Fact]
        public void A_torn_final_line_with_the_append_lock_free_stays_Broken()
        {
            if (!OperatingSystem.IsWindows()) return;
            var dir = NewDir();
            using var svc = Open(dir);
            Seed(svc, 3);
            File.AppendAllText(Segments(dir).Single(), "{\"Timestamp\":\"2026-10-16T0");

            var result = svc.VerifyChain("test");

            Assert.Equal(AuditLogService.ChainVerificationStatus.Broken, result.Status);
            Assert.Null(result.FirstUnreadableDetail);
            Assert.Contains("verification aborted: ", result.FirstBrokenRecord);
        }

        // ── Every surface names the new status ───────────────────────────────

        [Fact]
        public void Unreadable_has_its_own_word_label_and_a_Warning_severity()
        {
            var s = AuditLogService.ChainVerificationStatus.Unreadable;
            Assert.Equal("UNREADABLE", AuditLogService.StatusWordFor(s));
            Assert.Equal("Unreadable", AuditLogService.StatusLabelFor(s));
            Assert.Equal(AuditSeverity.Warning, AuditLogService.SeverityFor(s));
            // Appended last: the ordinals of the existing members are unchanged.
            Assert.Equal(Enum.GetValues<AuditLogService.ChainVerificationStatus>().Length - 1, (int)s);
            Assert.Equal(4, (int)AuditLogService.ChainVerificationStatus.Restarted);
        }
    }
}
