/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SQLTriage.Data
{
    /// <summary>
    /// The audit chain's witness OUTSIDE the audit-log folder (lane gemini-tables-build batch 2,
    /// item audit-log-folder-deletion-has-no-witness, 2026-11-04).
    /// <para>
    /// INVARIANT: a chain that once held entries never later reports Intact from a new start (over 0
    /// entries, or over entries written after the folder was re-created) unless this witness says the
    /// log is new (no witness yet: first install, or the first start of a build that writes one) or was
    /// emptied by retention (its last entry is older than the retention window). Guarded by
    /// <c>AuditLogFolderDeletionWitnessTests</c>; the release-scrub half (this file never ships in a
    /// zip) by <c>ReleaseScrubPolicyParityTests.The_audit_chain_witness_is_a_dotfile_so_both_scrubs_remove_it</c>.
    /// </para>
    /// <para>
    /// WHY IT EXISTS. The HMAC key, its archives, the truncation anchor and the anchor's regime marker
    /// all live INSIDE <c>audit-logs</c>. Delete the folder and the next start re-creates it with a new
    /// key, exactly like a first install, and the walk is Intact from a new genesis. Nothing inside the
    /// folder can witness the folder's own removal, so the witness sits beside the install's other state,
    /// <c>config/.audit-chain-witness</c>, DPAPI-wrapped (LocalMachine) like the anchor.
    /// </para>
    /// <para>
    /// WHAT IT IS NOT. An actor who deletes BOTH the folder and this file is not detected on the box
    /// (accepted residual; the off-box chain head is the answer). A witness that was absent before the
    /// folder went (an upgrade over an already-deleted folder) cannot see that deletion either. The
    /// entropy below is a plaintext literal in the shipped assembly, exactly like the anchor's: this is a
    /// tripwire against deletion, not a seal against a local administrator.
    /// </para>
    /// <para>
    /// The path is a constructor input of <see cref="AuditLogService"/> so no test writes the real
    /// install's <c>config</c> folder. The file name begins with a dot ON PURPOSE: the release scrub's
    /// dot-entry rule removes it, so a witness from the build box can never ship and make every fresh
    /// client install read "the audit log was removed" on day one.
    /// </para>
    /// </summary>
    internal sealed class AuditChainWitness
    {
        /// <summary>The file name. A dotfile ON PURPOSE (see the class remarks).</summary>
        public const string FileName = ".audit-chain-witness";

        /// <summary>The production location: <c>&lt;install&gt;/config/.audit-chain-witness</c>.</summary>
        public static string DefaultPath() => System.IO.Path.Combine(AppContext.BaseDirectory, "config", FileName);

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SQLTriage.AuditLog.ChainWitness.v1");

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

        public AuditChainWitness(string path) => Path = path;

        public string Path { get; }

        /// <summary>What the witness file holds.</summary>
        public sealed class Record
        {
            public int V { get; set; } = 1;

            /// <summary>Signature of the last entry flushed to the main chain.</summary>
            public string HeadSig { get; set; } = string.Empty;

            /// <summary>Timestamp (UTC, round-trip) of that entry.</summary>
            public string LastEntryUtc { get; set; } = string.Empty;

            /// <summary>Set once a removal is found; carried forward by every later write, never cleared by the product.</summary>
            public Removal? Removed { get; set; }
        }

        /// <summary>A recorded removal of the audit log.</summary>
        public sealed class Removal
        {
            public string DetectedUtc { get; set; } = string.Empty;
            public string PriorLastEntryUtc { get; set; } = string.Empty;
            public string DetectedBy { get; set; } = string.Empty;
        }

        public enum ReadState { Absent, Unreadable, Ok }

        /// <summary>Reads the witness. Never throws: a file that exists and cannot be read is <see cref="ReadState.Unreadable"/>.</summary>
        public (ReadState State, Record? Record, string? Error) Read()
        {
            try
            {
                if (!File.Exists(Path)) return (ReadState.Absent, null, null);
                var raw = File.ReadAllBytes(Path);
                var bytes = OperatingSystem.IsWindows()
                    ? ProtectedData.Unprotect(raw, Entropy, DataProtectionScope.LocalMachine)
                    : raw;
                var rec = JsonSerializer.Deserialize<Record>(Encoding.UTF8.GetString(bytes), Json);
                return rec == null
                    ? (ReadState.Unreadable, null, "empty record")
                    : (ReadState.Ok, rec, null);
            }
            catch (Exception ex)
            {
                return (ReadState.Unreadable, null, ex.GetType().Name);
            }
        }

        /// <summary>
        /// Writes the witness atomically (a temp file, then a replacing move), so a reader in another
        /// process (the desktop app and the service share one install) never sees a torn file.
        /// </summary>
        public void Write(Record record)
        {
            var dir = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record, Json));
            var toWrite = OperatingSystem.IsWindows()
                ? ProtectedData.Protect(bytes, Entropy, DataProtectionScope.LocalMachine)
                : bytes;
            var tmp = Path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(tmp, toWrite);
                AtomicFileMover.MoveOverTarget(tmp, Path);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
                throw;
            }
        }

        /// <summary>
        /// True when the witnessed last entry is old enough that retention may have removed it
        /// (ruling Q-5 = A). The sweep deletes a segment by the DAY in its file name
        /// (<c>fileDate &lt; now - RetentionDays</c>), and a segment's last entry can be up to one day
        /// later than that date, so an entry is "aged" once it is older than RetentionDays minus one
        /// day. An unparseable time is never aged (fail closed: it cannot buy the benign verdict).
        /// </summary>
        public static bool AgedOut(Record record, int retentionDays, DateTime utcNow)
        {
            if (!DateTime.TryParse(record.LastEntryUtc, null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var last))
                return false;
            return (utcNow - last.ToUniversalTime()).TotalDays > retentionDays - 1;
        }

        /// <summary>
        /// The one sentence that names the deliberate reset. A recorded removal is sticky BY DESIGN (orchestrator
        /// ruling, lane gemini-tables-build batch 2, 2026-11-04): it reads BROKEN until an operator accepts the loss,
        /// and the only way to accept it is to delete the witness with SQLTriage stopped (a running service carries
        /// the removal in memory and writes it back). INVARIANT: every reader that prints a recorded removal prints
        /// this step with it. Pinned by AuditLogFolderDeletionWitnessTests (AssertReadsRemoved, and
        /// Deleting_the_witness_while_stopped_is_the_deliberate_reset).
        /// </summary>
        public const string ResetStep =
            "This removal stays on record, and the audit chain reads BROKEN, until an operator accepts it: stop " +
            "SQLTriage, delete the file " + FileName + " in the install's config folder, and start SQLTriage again";

        /// <summary>The detail every reader prints for a recorded removal. Starts lower-case: the fold splices it mid-sentence.</summary>
        public static string RemovedDetail(Removal removal) =>
            "the audit log was removed; the witness kept outside the audit-log folder (config/" + FileName +
            ") records entries up to " + removal.PriorLastEntryUtc + " UTC that are no longer in the folder " +
            "(found " + removal.DetectedBy + " at " + removal.DetectedUtc + " UTC). The chain now in the folder " +
            "starts after that point, so it cannot vouch for the history before it. " + ResetStep;
    }
}
