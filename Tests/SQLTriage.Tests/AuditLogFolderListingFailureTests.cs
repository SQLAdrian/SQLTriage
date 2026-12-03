/* In the name of God, the Merciful, the Compassionate */

// ── The audit-log FOLDER could not be listed, 2026-10-26 ──────────────────────────────────────────
//
// Lane bundle-audit-log-unread-segments (members M1, M3 and ruling R3). INVARIANT: a segment, or the
// segment FOLDER, that the audit-log reader could not list or read is reported by every caller as
// "could not read", never as BROKEN, clean ("intact"), or absent (an empty list).
//
// WHAT IS REAL HERE. The listing REALLY fails: an ACL deny of ListDirectory for THIS account on the
// test's own temp log folder (precedent HostRoleTests.ALockFileReallyDeniedToThisAccount_isUnverifiable),
// on the folder only (no inheritance, so the files inside stay readable), removed in Dispose. Every test
// first proves the deny bites (Directory.GetFiles throws) so a green result cannot come from a harness
// that denied nothing. A deleted folder is a real Directory.Delete. A held segment is a real
// FileShare.None handle (precedent AuditEntriesReadCoverageTests).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>Denies THIS account ListDirectory on one folder (the folder only), and removes the rule on Dispose.</summary>
    internal sealed class FolderListingDeny : IDisposable
    {
        private readonly DirectoryInfo _dir;
        private readonly FileSystemAccessRule _rule;

        public FolderListingDeny(string dir)
        {
            _dir = new DirectoryInfo(dir);
            _rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);
            var sec = _dir.GetAccessControl(AccessControlSections.Access);
            sec.AddAccessRule(_rule);
            _dir.SetAccessControl(sec);
            // HARNESS: the deny bites, or the test would prove nothing.
            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFiles(dir, "audit-*.jsonl"));
        }

        public void Dispose()
        {
            var back = _dir.GetAccessControl(AccessControlSections.Access);
            back.RemoveAccessRule(_rule);
            _dir.SetAccessControl(back);
        }
    }

    public class AuditLogFolderListingFailureTests : IDisposable
    {
        private readonly List<string> _dirs = new();

        private string NewDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "audit-listing-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            return dir;
        }

        public void Dispose()
        {
            foreach (var dir in _dirs)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* test cleanup; ignore */ }
            }
            GC.SuppressFinalize(this);
        }

        private static AuditLogService Open(string dir) => new(dir, startFlushTimer: false);

        private static void Seed(AuditLogService svc, int n)
        {
            for (int i = 0; i < n; i++) svc.LogConnectionAttempt($"srv{i}", success: true);
            svc.Flush();
        }

        private static DateTime From => DateTime.UtcNow.AddDays(-3);
        private static DateTime To => DateTime.UtcNow.AddDays(1);

        // ── M1: VerifyChain ──────────────────────────────────────────────────────────────────────

        [Fact]
        public void VerifyChain_over_a_folder_this_account_cannot_list_is_Unreadable_naming_the_folder_never_Broken()
        {
            var dir = NewDir();
            var folder = Path.GetFileName(dir);
            using var svc = Open(dir);
            Seed(svc, 3);
            Assert.Equal(AuditLogService.ChainVerificationStatus.Intact, svc.VerifyChain("test").Status); // control

            AuditLogService.ChainVerificationResult result;
            using (new FolderListingDeny(dir))
                result = svc.VerifyChain("test");

            Assert.NotEqual(AuditLogService.ChainVerificationStatus.Broken, result.Status);
            Assert.Equal(AuditLogService.ChainVerificationStatus.Unreadable, result.Status);
            Assert.Equal($"{folder} (access was denied)", result.FirstUnreadableDetail);
            Assert.Equal(0, result.EntryCount);
            Assert.Null(result.FirstBrokenRecord);
            Assert.Contains($"could not read {folder} (access was denied), so it stopped after 0 entries.",
                result.StatusDetail, StringComparison.Ordinal);
        }

        [Fact]
        public void VerifyChain_over_a_DELETED_folder_stays_Broken_and_its_folded_detail_never_says_not_a_tamper_finding()
        {
            // Ruling C1: nothing outside the folder witnesses its deletion (the anchor lives inside it),
            // so a missing folder is NOT turned amber.
            var dir = NewDir();
            using var svc = Open(dir);
            Seed(svc, 3);
            Directory.Delete(dir, recursive: true);
            Assert.False(Directory.Exists(dir)); // HARNESS

            var statement = svc.DescribeChainForCompliance("test");

            Assert.Equal(AuditLogService.ChainVerificationStatus.Broken, statement.Result.Status);
            Assert.Equal("verification aborted: DirectoryNotFoundException", statement.Result.FirstBrokenRecord);
            Assert.Equal(AuditLogService.ChainVerificationStatus.Broken, statement.Status);
            Assert.DoesNotContain(AuditLogService.ChainVerificationResult.UnreadableNotTamperSentence.Trim(),
                statement.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain(AuditLogService.ChainVerificationResult.UnreadableNotTamperSentence.Trim(),
                statement.Text, StringComparison.Ordinal);
        }

        // ── R3: ReadEntries ──────────────────────────────────────────────────────────────────────

        [Fact]
        public void ReadEntries_over_a_folder_this_account_cannot_list_names_the_folder_once_and_does_not_throw()
        {
            var dir = NewDir();
            var folder = Path.GetFileName(dir);
            using var svc = Open(dir);
            Seed(svc, 3);
            Assert.True(svc.ReadEntries(From, To).Complete); // control

            AuditEntriesRead read;
            using (new FolderListingDeny(dir))
                read = svc.ReadEntries(From, To);

            Assert.False(read.Complete);
            Assert.Empty(read.Entries);
            var seg = Assert.Single(read.UnreadSegments); // ONE entry over a 5-day window, not one per day
            Assert.True(seg.Folder);
            Assert.False(seg.Partial);
            Assert.Equal(folder, seg.FileName);
            Assert.Equal("access was denied", seg.Reason);

            Assert.Equal(
                $"The audit log folder could not be listed: {folder} (access was denied). Entries in files it could not list are not shown.",
                read.ListText());
            Assert.Equal(
                $"This list may be incomplete. The audit log folder could not be listed: {folder} (access was denied). " +
                "Entries in files it could not list are not shown.",
                read.ListBannerText());
            Assert.Equal(
                $"Not known. The audit log folder could not be listed, so events in files it could not list are not counted: {folder} (access was denied).",
                read.CountText());
            Assert.DoesNotContain("audit log file", read.ListText(), StringComparison.Ordinal);
            Assert.DoesNotContain("audit log file", read.IncompleteText(), StringComparison.Ordinal);
        }

        [Fact]
        public void ReadEntries_over_a_deleted_folder_names_the_folder_as_removed_and_does_not_throw()
        {
            var dir = NewDir();
            var folder = Path.GetFileName(dir);
            using var svc = Open(dir);
            Seed(svc, 2);
            Directory.Delete(dir, recursive: true);

            var read = svc.ReadEntries(From, To);

            Assert.False(read.Complete);
            var seg = Assert.Single(read.UnreadSegments);
            Assert.True(seg.Folder);
            Assert.Equal(folder, seg.FileName);
            Assert.Equal("it was removed during the check", seg.Reason);
        }

        [Fact]
        public void A_file_read_before_the_listing_failed_prints_first_then_ONE_folder_sentence()
        {
            var read = new AuditEntriesRead(new List<AuditLogEntry>(), new[]
            {
                new AuditUnreadSegment("audit-2026-10-24.jsonl", "it was locked by another open handle", Partial: false),
                new AuditUnreadSegment("audit-logs", "access was denied", Partial: false, Folder: true),
            });

            Assert.Equal(
                "1 audit log file could not be read: audit-2026-10-24.jsonl (it was locked by another open handle). Its entries are not shown. " +
                "The audit log folder could not be listed: audit-logs (access was denied). Entries in files it could not list are not shown.",
                read.ListText());
            Assert.Equal(
                "1 audit log file could not be read, so its events are not counted: audit-2026-10-24.jsonl (it was locked by another open handle). " +
                "The audit log folder could not be listed, so events in files it could not list are not counted: audit-logs (access was denied).",
                read.IncompleteText());
        }

        // ── M3: the export file name ─────────────────────────────────────────────────────────────

        private static readonly DateTime At = new(2026, 10, 26, 5, 15, 0, DateTimeKind.Utc);

        [Fact]
        public void An_export_from_a_read_with_a_held_segment_is_named_INCOMPLETE_before_the_extension()
        {
            var dir = NewDir();
            using var svc = Open(dir);
            Seed(svc, 3);
            var segment = Directory.GetFiles(dir, "audit-*.jsonl").Single();

            var complete = svc.ReadEntries(From, To);
            Assert.True(complete.Complete); // control
            AuditEntriesRead held;
            using (new FileStream(segment, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                held = svc.ReadEntries(From, To);
            Assert.False(held.Complete); // HARNESS: the hold made the read incomplete

            Assert.Equal("AuditLog_20261026_051500Z-INCOMPLETE.csv", SQLTriage.Pages.AuditLogViewer.ExportFileName("AuditLog", "csv", At, held));
            Assert.Equal("AuditLog_20261026_051500Z-INCOMPLETE.json", SQLTriage.Pages.AuditLogViewer.ExportFileName("AuditLog", "json", At, held));
            Assert.Equal("AuditLog_20261026_051500Z.csv", SQLTriage.Pages.AuditLogViewer.ExportFileName("AuditLog", "csv", At, complete));
            Assert.False(SQLTriage.Pages.AuditLogViewer.ExportReadCompleteFor(held));
            Assert.True(SQLTriage.Pages.AuditLogViewer.ExportReadCompleteFor(complete));
        }

        [Fact]
        public void An_export_with_no_read_behind_it_is_named_INCOMPLETE_too()
        {
            // Fail-closed, the same predicate as the audit record's completeness (gate G4 of the 10-19 lane).
            Assert.Equal("AuditLog_20261026_051500Z-INCOMPLETE.csv", SQLTriage.Pages.AuditLogViewer.ExportFileName("AuditLog", "csv", At, null));
            Assert.False(SQLTriage.Pages.AuditLogViewer.ExportReadCompleteFor(null));
        }
    }
}
