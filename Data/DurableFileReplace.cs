/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;

namespace SQLTriage.Data
{
    /// <summary>
    /// Write text durably: .tmp first; if the target exists, File.Replace(tmp, path, path + ".bak",
    /// ignoreMetadataErrors: true); else File.Move(tmp, path). On failure the .tmp is left where it is and the
    /// exception is rethrown to the caller's catch. A store that uses this MUST read .bak and .tmp on Missing.
    /// That covers a crash between the two renames, NOT a failed save: a failed File.Replace leaves the target in
    /// place, and a reader that reads the .tmp only on Missing never reads it, so a failed save is lost at the next
    /// restart unless a later save succeeds (measured: evidence/service-first-U5b-ledger-2026-10-08, the gate's kill
    /// run 2 and the verifier's replace probe).
    /// The .bak holds the PREVIOUS save, and the first save makes none (B-04; critic/B/replace-probe.out).
    /// Guards: RemediationCreditLedgerRecoveryTests (crash matrix); RemediationCreditLedgerWriterIlTests.Save_calls_the_shared_writer (IL);
    /// I1ConfigStoreAnalyzer.ReplacingWrites lists Write; AsideProducerCensusTests registers this file.
    ///
    /// <para>Not atomic, and not claimed to be: between ReplaceFile's two renames the target name is absent
    /// (measured by the ledger brief's probe, evidence/ledger-brief-2026-09-25/scout/probe-out.txt). Durability comes
    /// from the reader, which falls back to .bak and .tmp when the target is missing. A store that does not read them back must not use this.</para>
    /// </summary>
    internal static class DurableFileReplace
    {
        /// <summary>Writes <paramref name="text"/> to <paramref name="path"/> through a .tmp, keeping the previous file as .bak.</summary>
        public static void Write(string path, string text)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text);
            AtomicFileMover.ReplaceOverTarget(tmp, path, path + ".bak", ignoreMetadataErrors: true);
        }

        /// <summary>
        /// Creates &lt;path&gt;.marker once (an empty file). Idempotent; never throws; returns false on failure.
        /// An existing marker is success: it is never recreated or truncated.
        /// Guards: RemediationCreditLedgerRecoveryTests.Marker_already_present_is_success and
        /// Marker_failure_never_damages_the_ledger.
        /// </summary>
        public static bool TryWriteMarkerOnce(string path)
        {
            var marker = path + ".marker";
            try
            {
                if (File.Exists(marker)) return true;
                using (new FileStream(marker, FileMode.CreateNew, FileAccess.Write)) { }
                return true;
            }
            catch (Exception)
            {
                // A racing writer that created it first still leaves a marker, which is success.
                try { return File.Exists(marker); } catch { return false; }
            }
        }
    }
}
