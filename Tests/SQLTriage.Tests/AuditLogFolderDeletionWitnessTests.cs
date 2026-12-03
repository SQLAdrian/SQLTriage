/* In the name of God, the Merciful, the Compassionate */

// ── A deleted, emptied or re-created audit-log folder has a witness, 2026-11-04 ─────────────────────
//
// Lane gemini-tables-build batch 2, item audit-log-folder-deletion-has-no-witness (findings C2-H1,
// C2-M2, C2-M3, C2-M4; rulings Q-4 = A, Q-5 = A). INVARIANT: a chain that once held entries never later
// reports Intact from a new start (over 0 entries, or over entries written after the folder was
// re-created) unless the witness outside the folder (AuditChainWitness, config/.audit-chain-witness)
// says the log is new (first install, or the first start of a witness build) or was emptied by retention.
//
// WHAT IS REAL HERE. The folder is really deleted (Directory.Delete) or really emptied (File.Delete of
// every segment), and each of the three real re-creators re-creates it: the constructor, CanWrite and
// the flush failover. Entries are written through the service's own Log*/Flush, so every fixture shape
// is one the producer sends. The witness path is a temp file passed to the constructor (C2-M2): no test
// here writes the real install's config folder. Each "witness off" control proves the shape really
// reaches the defect: the same steps with no witness read Intact.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    public class AuditLogFolderDeletionWitnessTests : IDisposable
    {
        private readonly List<string> _roots = new();

        private (string Dir, string Witness) NewInstall()
        {
            var root = Path.Combine(Path.GetTempPath(), "audit-witness-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            _roots.Add(root);
            return (Path.Combine(root, "audit-logs"), Path.Combine(root, "config", AuditChainWitness.FileName));
        }

        public void Dispose()
        {
            foreach (var root in _roots)
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* test cleanup; ignore */ }
            }
            GC.SuppressFinalize(this);
        }

        private static AuditLogService Open(string dir, string? witness) =>
            new(dir, startFlushTimer: false, configuration: null, witnessPath: witness);

        private static void Write(AuditLogService svc, int n)
        {
            for (int i = 0; i < n; i++) svc.LogConnectionAttempt($"srv{i}", success: true);
            svc.Flush();
        }

        private const string Removed = "the audit log was removed";

        // The deliberate reset, named in plain words on every reader of a recorded removal (orchestrator ruling,
        // 2026-11-04: a recorded removal stays BROKEN until an operator deletes the witness with SQLTriage stopped).
        private const string ResetNamed = "delete the file " + AuditChainWitness.FileName + " in the install's config folder";

        private static void AssertReadsRemoved(AuditLogService svc)
        {
            var raw = svc.VerifyChain("test");
            Assert.NotEqual(AuditLogService.ChainVerificationStatus.Intact, raw.Status);
            Assert.Equal(AuditLogService.ChainVerificationStatus.Broken, raw.Status);
            Assert.Contains(Removed, raw.StatusDetail, StringComparison.Ordinal);
            Assert.Contains(ResetNamed, raw.StatusDetail, StringComparison.Ordinal);

            var statement = svc.DescribeChainForCompliance("test");
            Assert.Equal(AuditLogService.ChainVerificationStatus.Broken, statement.Status);
            Assert.Contains(Removed, statement.Text, StringComparison.Ordinal);
            Assert.Contains(ResetNamed, statement.Text, StringComparison.Ordinal);
            var report = svc.ComposeChainVerificationReport(statement, "test");
            Assert.Contains(Removed, report, StringComparison.Ordinal);
            Assert.Contains(ResetNamed, report, StringComparison.Ordinal);

            // The startup banner reads ChainBroken, and the audit page prints ChainTruncationDetail as its cause.
            Assert.True(svc.ChainBroken);
            Assert.Contains(Removed, svc.ChainTruncationDetail ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains(ResetNamed, svc.ChainTruncationDetail ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains(svc.ComposeStartupChainBanners(),
                b => b.Finding == AuditLogService.StartupChainFinding.Break);
        }

        private static void AssertIntact(AuditLogService svc)
        {
            Assert.False(svc.ChainBroken);
            Assert.False(svc.ChainProvenanceIndeterminate);
            Assert.Equal(AuditLogService.ChainVerificationStatus.Intact, svc.VerifyChain("test").Status);
            Assert.Equal(AuditLogService.ChainVerificationStatus.Intact, svc.DescribeChainForCompliance("test").Status);
        }

        // ── Re-created by the constructor (the service restarted over a deleted folder) ──────────────

        [Theory]
        [InlineData(0)]
        [InlineData(3)]
        public void Deleted_while_stopped_then_restarted_reads_removed_with_N_new_entries(int newEntries)
        {
            var (dir, witness) = NewInstall();
            using (var first = Open(dir, witness)) Write(first, 5);
            Assert.True(File.Exists(witness)); // HARNESS: the witness was written at the flush
            Directory.Delete(dir, recursive: true);

            using var again = Open(dir, witness);
            Assert.True(Directory.Exists(dir)); // HARNESS: the constructor re-created it
            Write(again, newEntries);

            AssertReadsRemoved(again);
        }

        [Fact]
        public void Control_without_the_witness_the_same_restart_reads_Intact_from_a_new_genesis()
        {
            var (dir, _) = NewInstall();
            using (var first = Open(dir, null)) Write(first, 5);
            Directory.Delete(dir, recursive: true);

            using var again = Open(dir, null);
            Write(again, 3);
            AssertIntact(again); // the defect this lane fixes, pinned so the tests above are not vacuous
        }

        [Fact]
        public void A_recorded_removal_survives_later_restarts_and_writes()
        {
            var (dir, witness) = NewInstall();
            using (var first = Open(dir, witness)) Write(first, 5);
            Directory.Delete(dir, recursive: true);
            using (var second = Open(dir, witness)) Write(second, 3);

            using var third = Open(dir, witness);
            Write(third, 2);
            AssertReadsRemoved(third);
        }

        [Fact]
        public void Deleting_the_witness_while_stopped_is_the_deliberate_reset()
        {
            // The ruling: a recorded removal stays BROKEN until an operator deliberately resets it. The reset the
            // BROKEN text names is "stop SQLTriage, delete the witness, start again"; this drives both halves.
            var (dir, witness) = NewInstall();
            using (var first = Open(dir, witness)) Write(first, 5);
            Directory.Delete(dir, recursive: true);

            using (var running = Open(dir, witness))
            {
                Write(running, 2);
                AssertReadsRemoved(running);

                // Deleted while SQLTriage RUNS: not a reset. The service carries the removal and writes it back.
                File.Delete(witness);
                Write(running, 1);
                AssertReadsRemoved(running);
                Assert.True(File.Exists(witness));
            }

            using (var stillRecorded = Open(dir, witness)) AssertReadsRemoved(stillRecorded);

            // Deleted while SQLTriage is STOPPED: the deliberate reset. The record starts afresh from here.
            File.Delete(witness);
            using var afterReset = Open(dir, witness);
            Write(afterReset, 2);
            AssertIntact(afterReset);
            Assert.True(File.Exists(witness)); // the new witness guards the chain from this point on
        }

        // ── Re-created by CanWrite while running ─────────────────────────────────────────────────────

        [Theory]
        [InlineData(0)]
        [InlineData(3)]
        public void Deleted_while_running_and_recreated_by_CanWrite_reads_removed(int newEntries)
        {
            var (dir, witness) = NewInstall();
            using var svc = Open(dir, witness);
            Write(svc, 5);
            Directory.Delete(dir, recursive: true);

            Assert.True(svc.CanWrite);
            Assert.True(Directory.Exists(dir)); // HARNESS: CanWrite re-created it
            Write(svc, newEntries);

            AssertReadsRemoved(svc);
        }

        // ── Re-created by the flush failover ─────────────────────────────────────────────────────────

        [Fact]
        public void Deleted_while_running_and_recreated_by_the_flush_failover_reads_removed()
        {
            var (dir, witness) = NewInstall();
            using var svc = Open(dir, witness);
            Write(svc, 5);
            Directory.Delete(dir, recursive: true);

            svc.LogConnectionAttempt("after-delete", success: true);
            for (int i = 0; i < 3; i++) svc.Flush(); // three failed flushes: the third writes the failover
            Assert.True(Directory.Exists(Path.Combine(dir, ".failover"))); // HARNESS: the failover re-created it

            AssertReadsRemoved(svc);
        }

        // ── Emptied (segments deleted, folder kept) while running ────────────────────────────────────

        [Theory]
        [InlineData(0)]
        [InlineData(3)]
        public void Emptied_while_running_reads_removed(int newEntries)
        {
            var (dir, witness) = NewInstall();
            using var svc = Open(dir, witness);
            Write(svc, 5);
            foreach (var f in Directory.GetFiles(dir, "audit-*.jsonl")) File.Delete(f);
            Assert.Empty(Directory.GetFiles(dir, "audit-*.jsonl")); // HARNESS
            Write(svc, newEntries);

            AssertReadsRemoved(svc);
        }

        [Fact]
        public void Control_without_the_witness_entries_flushed_into_an_emptied_folder_read_Intact()
        {
            var (dir, _) = NewInstall();
            using var svc = Open(dir, null);
            Write(svc, 5);
            foreach (var f in Directory.GetFiles(dir, "audit-*.jsonl")) File.Delete(f);
            Write(svc, 3);

            // The shape table's row 4 expected BROKEN here today; it is Intact, because the walk never
            // checks the first entry's declared link. Pinned so the witness test above is not vacuous.
            Assert.Equal(AuditLogService.ChainVerificationStatus.Intact, svc.VerifyChain("test").Status);
        }

        // ── Legitimately new or empty ────────────────────────────────────────────────────────────────

        [Fact]
        public void First_install_with_no_witness_reads_Intact_and_writes_the_witness_at_the_first_flush()
        {
            var (dir, witness) = NewInstall();
            using var svc = Open(dir, witness);
            Assert.False(File.Exists(witness));
            Write(svc, 3);
            Assert.True(File.Exists(witness));
            AssertIntact(svc);
        }

        [Fact]
        public void Upgrade_onto_a_log_with_no_witness_raises_nothing_and_later_restarts_stay_Intact()
        {
            var (dir, witness) = NewInstall();
            using (var old = Open(dir, null)) Write(old, 5); // a build before the witness existed

            using (var upgraded = Open(dir, witness))
            {
                Assert.False(upgraded.ChainBroken);
                Write(upgraded, 2);
                AssertIntact(upgraded);
            }

            using var again = Open(dir, witness);
            Write(again, 1);
            AssertIntact(again);
        }

        [Fact]
        public void Restarts_and_writes_over_an_untouched_folder_never_read_removed()
        {
            var (dir, witness) = NewInstall();
            for (int run = 0; run < 3; run++)
            {
                using var svc = Open(dir, witness);
                Write(svc, 4);
                AssertIntact(svc);
            }
        }

        [Fact]
        public void Emptied_by_retention_after_the_last_entry_aged_out_is_legitimately_empty_not_removed()
        {
            // The retention window is configured shorter than the time since the last entry (0 days here,
            // through the real Audit:RetentionDays setting), and every segment is gone, as the sweep
            // (fileDate < now - RetentionDays) leaves them. The anchor's own retention rule
            // (CheckTruncationAnchor) sees the same window, so the fixture is consistent end to end: no
            // file is hand-edited. The boundary of the witness rule itself is pinned by the theory below.
            var (dir, witness) = NewInstall();
            using (var first = Open(dir, witness)) Write(first, 5);
            foreach (var f in Directory.GetFiles(dir, "audit-*.jsonl")) File.Delete(f);

            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Audit:RetentionDays"] = "0" })
                .Build();
            using var again = new AuditLogService(dir, startFlushTimer: false, configuration: cfg, witnessPath: witness);
            Assert.False(again.ChainBroken);
            Assert.Contains("retention removed every entry", again.ChainRetentionEmptiedDetail ?? string.Empty,
                StringComparison.Ordinal);
            Write(again, 2);
            AssertIntact(again);
        }

        [Theory]
        [InlineData(90, 200.0, true)]   // idle far beyond the window
        [InlineData(90, 89.5, true)]    // the sweep deletes a segment by the DAY in its name: up to a day early
        [InlineData(90, 88.0, false)]   // still inside the window: its segment cannot have been swept
        [InlineData(90, 0.0, false)]
        public void Aged_out_allows_one_day_for_the_sweeps_day_granular_segment_dates(int retentionDays, double ageDays, bool aged)
        {
            var now = DateTime.UtcNow;
            var rec = new AuditChainWitness.Record { HeadSig = "x", LastEntryUtc = now.AddDays(-ageDays).ToString("o") };
            Assert.Equal(aged, AuditChainWitness.AgedOut(rec, retentionDays, now));
        }

        [Fact]
        public void An_unparseable_witness_time_is_never_aged_out()
        {
            var rec = new AuditChainWitness.Record { HeadSig = "x", LastEntryUtc = "not a time" };
            Assert.False(AuditChainWitness.AgedOut(rec, 0, DateTime.UtcNow));
        }

        [Fact]
        public void A_witness_that_cannot_be_read_is_Indeterminate_never_Intact_and_never_Broken()
        {
            var (dir, witness) = NewInstall();
            using (var first = Open(dir, witness)) Write(first, 5);
            File.WriteAllBytes(witness, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }); // not a DPAPI blob of ours

            using var again = Open(dir, witness);
            Assert.True(again.ChainProvenanceIndeterminate);
            Assert.False(again.ChainBroken);
            var statement = again.DescribeChainForCompliance("test");
            Assert.Equal(AuditLogService.ChainVerificationStatus.Indeterminate, statement.Status);
            Assert.Contains("witness", statement.Detail, StringComparison.Ordinal);
        }

        [Fact]
        public void Two_services_sharing_one_folder_and_witness_never_read_removed()
        {
            // Row 12: the desktop app and the service run over one install. Each flush by one moves the
            // tail the other last saw, so the slow path (a search for the witnessed head) runs every time.
            var (dir, witness) = NewInstall();
            using var a = Open(dir, witness);
            using var b = Open(dir, witness);
            for (int i = 0; i < 3; i++)
            {
                Write(a, 2);
                Write(b, 2);
            }
            Assert.False(a.ChainBroken);
            Assert.False(b.ChainBroken);
            Assert.NotEqual(AuditLogService.ChainVerificationStatus.Broken, a.VerifyChain("test").Status);
        }
    }
}
