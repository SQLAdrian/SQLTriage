/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SQLTriage.Data
{
    /// <summary>
    /// Bounded transient-handle retries around <see cref="File.Move(string, string, bool)"/>,
    /// <see cref="File.Replace(string, string, string?, bool)"/> and
    /// <see cref="File.Copy(string, string, bool)"/> with overwrite. Extracted from <see cref="ConfigFileHelper"/>
    /// so non-config stores (databases, outbox sidecars, certificates, heartbeats, scripts) can share the
    /// exact retry policy without entering <c>I1ConfigStoreAnalyzer</c>'s config-store type set.
    ///
    /// <para><b>INVARIANT (K12, lane antigravity-waves-1-7-land).</b> Every replace, move or overwriting copy of a
    /// file another process can hold goes through this class: ONE retry policy. Retries never nest: a caller that
    /// keeps its own retry loop calls <see cref="ReplaceOverTargetOnce"/>, which does not retry. No caller sleeps
    /// through these retries while holding a lock others wait on, unless the hold is bounded and stated in the
    /// census row. An <c>async</c> caller uses <see cref="MoveOverTargetAsync"/>, which waits with
    /// <see cref="Task.Delay(int, CancellationToken)"/> and never blocks a thread. Guards:
    /// TransientHandleReplaceMoveCensusTests (the direct File.Move / File.Replace / File.Copy callers, from the IL;
    /// the nested-retry, held-lock and sync-in-async rules, from the syntax trees).</para>
    ///
    /// <para><b>INVARIANT (round A3-5, row A3-5-L1): a REPLACE can leave the target name absent, a RENAME almost
    /// never does.</b> <c>File.Replace</c> is two renames, and between them the target name does not exist
    /// (measured: a plain reader met FileNotFound thousands of times a second beside a Replace writer). So
    /// <see cref="ReplaceOverTarget"/> and <see cref="ReplaceOverTargetOnce"/> are ONLY for a store whose every
    /// reader handles a missing name (it reads a .bak, or keeps what it had). A file another process reads to decide
    /// something (the host lease) is written with <see cref="MoveOverTargetOnce"/> or <see cref="MoveOverTarget"/>:
    /// one rename over the target. Guard: ReplaceLeavesNameAbsentCensusTests (from the IL: every end caller of the
    /// two Replace forms has a row saying how its readers handle a missing name; HostEngineLeaseWriter.Write is
    /// asserted absent).</para>
    /// </summary>
    internal static class AtomicFileMover
    {
        /// <summary>Waits before each retry: 6 retries, 1,575 ms in all.</summary>
        internal static readonly int[] MoveRetryDelaysMs = { 25, 50, 100, 200, 400, 800 };

        private const int HResultSharingViolation = unchecked((int)0x80070020);
        private const int HResultLockViolation = unchecked((int)0x80070021);
        private const int HResultUnableToRemoveReplaced = unchecked((int)0x80070497);

        /// <summary>
        /// Promotes <paramref name="tempPath"/> to <paramref name="filePath"/>, retrying transient open-handle
        /// and sharing/lock denials over <see cref="MoveRetryDelaysMs"/>. Read-only targets and non-transient
        /// errors fail immediately.
        /// </summary>
        internal static void MoveOverTarget(string tempPath, string filePath, bool overwrite = true)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, filePath, overwrite);
                    return;
                }
                catch (Exception ex) when (attempt < MoveRetryDelaysMs.Length && IsTransientHandleFailure(ex, filePath))
                {
                    Thread.Sleep(MoveRetryDelaysMs[attempt]);
                }
            }
        }

        /// <summary>
        /// <see cref="MoveOverTarget"/> with NO retry: ONE rename of <paramref name="tempPath"/> over
        /// <paramref name="filePath"/>, and every failure is thrown to the caller. For the caller that owns its own
        /// short retry loop and whose readers must never find the name absent (round A3-5, row A3-5-L1:
        /// HostEngineLeaseWriter.Write, five tries 20 ms apart under its gate). A rename makes a missing name rare,
        /// not impossible (measured: one gap of 598 ms in about 30 rows), so such a reader still waits for the name
        /// (HostRole.Evaluate). A caller with no loop of its own calls <see cref="MoveOverTarget"/>.
        /// Guards: TransientHandleReplaceMoveCensusTests (the shared movers) and
        /// AtomicFileMoverFormsTests.MoveOverTargetOnce_does_not_retry_a_held_target.
        /// </summary>
        internal static void MoveOverTargetOnce(string tempPath, string filePath)
            => File.Move(tempPath, filePath, overwrite: true);

        /// <summary>
        /// <see cref="MoveOverTarget"/> for an <c>async</c> caller (K12, W6-16): the same retry policy, waited with
        /// <see cref="Task.Delay(int, CancellationToken)"/> so no thread sleeps for up to 1,575 ms.
        ///
        /// <para><b>Cancelled between retries:</b> the temp file is deleted, the target is unchanged, and the
        /// <see cref="OperationCanceledException"/> is thrown to the caller (a cancelled write is not a failure; the
        /// caller's catch decides through CancellationClassifier). The token is NOT tested before the first attempt:
        /// a move that can complete at once completes. Licensing and Export Pack sites use the synchronous form and
        /// are never cancellable (brief R7).</para>
        /// </summary>
        internal static async Task MoveOverTargetAsync(
            string tempPath,
            string filePath,
            CancellationToken ct,
            bool overwrite = true)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, filePath, overwrite);
                    return;
                }
                catch (Exception ex) when (attempt < MoveRetryDelaysMs.Length && IsTransientHandleFailure(ex, filePath))
                {
                    // Transient: wait below, outside the catch, then try again.
                }

                try
                {
                    await Task.Delay(MoveRetryDelaysMs[attempt], ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The caller gave up while the target was held: leave no temp file behind. The target was never
                    // touched (every File.Move so far threw), so it still holds what it held before the call.
                    try { File.Delete(tempPath); }
                    catch (Exception) { /* a temp file that cannot be deleted is left; the next write replaces it */ }
                    throw;
                }
            }
        }

        /// <summary>
        /// Replaces <paramref name="filePath"/> with <paramref name="tempPath"/> preserving an optional
        /// <paramref name="priorCopyPath"/> (or moves <paramref name="tempPath"/> into place when
        /// <paramref name="filePath"/> does not yet exist), retrying transient handle denials over
        /// <see cref="MoveRetryDelaysMs"/>.
        ///
        /// <para><b>The target name is ABSENT between the replace's two renames</b> (the class invariant, round
        /// A3-5). Only for a store whose readers handle a missing name; a new caller needs its row in
        /// ReplaceLeavesNameAbsentCensusTests, which finds it from the IL and is red without one.</para>
        /// </summary>
        internal static void ReplaceOverTarget(
            string tempPath,
            string filePath,
            string? priorCopyPath,
            bool ignoreMetadataErrors = false)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(filePath))
                        File.Replace(tempPath, filePath, priorCopyPath, ignoreMetadataErrors);
                    else
                        File.Move(tempPath, filePath);
                    return;
                }
                catch (Exception ex) when (attempt < MoveRetryDelaysMs.Length && IsTransientHandleFailure(ex, filePath))
                {
                    Thread.Sleep(MoveRetryDelaysMs[attempt]);
                }
            }
        }

        /// <summary>
        /// <see cref="ReplaceOverTarget"/> with NO retry: one attempt, and every failure is thrown to the caller.
        /// For the caller that owns its own retry loop and its own rule for what is retried (K12, W6-04:
        /// AlertEvaluationService.WriteStoreLocked retries IOException only, four times, under its store lock), so
        /// the two retry policies never multiply. A caller with no loop of its own calls
        /// <see cref="ReplaceOverTarget"/>. Guard: TransientHandleReplaceMoveCensusTests (a retrying mover call inside
        /// a caller's retry loop is red).
        ///
        /// <para><b>The target name is ABSENT between the replace's two renames</b> (the class invariant, round
        /// A3-5), so this is NOT the form for a file whose reader takes a missing name as an answer: the host lease
        /// was written through it until round A3-5 and a window then read "no lease" from a live host. That caller
        /// uses <see cref="MoveOverTargetOnce"/>. A new caller needs its row in ReplaceLeavesNameAbsentCensusTests,
        /// which finds it from the IL and is red without one.</para>
        /// </summary>
        internal static void ReplaceOverTargetOnce(
            string tempPath,
            string filePath,
            string? priorCopyPath,
            bool ignoreMetadataErrors = false)
        {
            if (File.Exists(filePath))
                File.Replace(tempPath, filePath, priorCopyPath, ignoreMetadataErrors);
            else
                File.Move(tempPath, filePath);
        }

        /// <summary>
        /// Copies <paramref name="sourcePath"/> over <paramref name="filePath"/> (an overwriting copy is a replace of
        /// the target: K12, S3-14), retrying transient handle denials over <see cref="MoveRetryDelaysMs"/>. The
        /// source is left in place.
        /// </summary>
        internal static void CopyOverTarget(string sourcePath, string filePath)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Copy(sourcePath, filePath, overwrite: true);
                    return;
                }
                catch (Exception ex) when (attempt < MoveRetryDelaysMs.Length && IsTransientHandleFailure(ex, filePath))
                {
                    Thread.Sleep(MoveRetryDelaysMs[attempt]);
                }
            }
        }

        internal static bool IsTransientHandleFailure(Exception ex, string filePath) => ex switch
        {
            UnauthorizedAccessException => !IsReadOnlyFile(filePath),
            IOException io when io.GetType() == typeof(IOException)
                && (io.HResult == HResultSharingViolation
                    || io.HResult == HResultLockViolation
                    || io.HResult == HResultUnableToRemoveReplaced) => true,
            _ => false,
        };

        /// <summary>
        /// Whether the target carries the read-only attribute: the one access denial that waiting cannot clear.
        ///
        /// <para>An attribute read that throws counts as NOT read-only, so the denial is treated as a transient
        /// handle and retried (the reason ConfigFileHelper stated before this moved here; it now holds for every
        /// caller of this class, config store or not). The retry is bounded, so the worst case of that choice is
        /// 1,575 ms before the same exception surfaces.</para>
        /// </summary>
        private static bool IsReadOnlyFile(string filePath)
        {
            try { return (File.GetAttributes(filePath) & FileAttributes.ReadOnly) != 0; }
            catch { return false; }
        }
    }
}
