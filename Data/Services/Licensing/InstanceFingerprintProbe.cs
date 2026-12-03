/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services.Licensing
{
    /// <summary>
    /// Captures the <see cref="InstanceFingerprint"/> (the seat identity) for a SQL instance.
    ///
    /// CONTRACT:
    ///   • READ-ONLY. Three SERVERPROPERTY reads (MachineName, InstanceName, ServerName) + one row from
    ///     sys.databases (master's create_date). Nothing is written.
    ///   • ONE ROUND TRIP. A single command, single result row — no per-object chatter. This runs
    ///     once per server per run, alongside DetectEngineEditionAsync (the same precedent: X-1/FM-3).
    ///   • HONEST FAILURE. Returns no fingerprint on ANY failure (unreachable, permission denied,
    ///     timeout, NULL MachineName), with the first line of the real error, so the run gate can say
    ///     why. A missing fingerprint means NOT SEATED, which means NOT REPORTED.
    ///     A fingerprint is NEVER invented, defaulted, or fabricated from a connection string —
    ///     that would let an unreachable server silently occupy a paid seat.
    ///
    /// The probe needs no elevated rights: SERVERPROPERTY is public, and sys.databases always
    /// returns the master row to any login (it is visible to all principals). So a low-privilege
    /// monitoring login still fingerprints fine.
    /// </summary>
    public static class InstanceFingerprintProbe
    {
        /// <summary>Same 10s ceiling as DetectEngineEditionAsync — a slow/blocked server must not
        /// stall the run just to be fingerprinted.</summary>
        private const int ProbeTimeoutSeconds = 10;

        /// <summary>
        /// The probe. Exactly the ruled shape (contract, 2026-07-17) — do not add columns without
        /// re-ruling: MasterCreateDate feeds the hash, so a change here re-fingerprints every
        /// seated instance in the estate and burns every swap.
        /// </summary>
        internal const string ProbeSql = @"
SELECT CAST(SERVERPROPERTY('MachineName')  AS nvarchar(256)) AS MachineName,
       CAST(SERVERPROPERTY('InstanceName') AS nvarchar(256)) AS InstanceName,
       CAST(SERVERPROPERTY('ServerName')   AS nvarchar(256)) AS ServerName,
       (SELECT create_date FROM sys.databases WHERE name = 'master') AS MasterCreateDate;";

        /// <summary>Longest failure text kept: the first line of the error, never the connection string.</summary>
        private const int MaxFailureLength = 300;

        /// <summary>The probe's answer when the server reported no identity.</summary>
        internal const string NoIdentityFailure = "the server did not report its machine name and master database date";

        /// The probe's answer: a fingerprint, or why there is none. Failure is the first line of the real error, never the
        /// connection string, so the run gate can say why (INV-U5a-9 R-a). Guard: SeatRunGateTests.Probe_timeout_on_a_fresh_install_names_the_error.
        public sealed record FingerprintProbeResult(InstanceFingerprint? Fingerprint, string? Failure);

        /// <summary>
        /// Fingerprints the instance reachable at <paramref name="connectionString"/>.
        /// On any failure the result carries no fingerprint and the first line of the error. The caller
        /// MUST treat a missing fingerprint as "not seated", never as "seat it anyway".
        /// </summary>
        public static async Task<FingerprintProbeResult> ProbeAsync(
            string connectionString, CancellationToken ct = default)
        {
            try
            {
                using var conn = new SqlConnection(connectionString);
                await conn.OpenAsync(ct);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = SqlSessionSafety.DefaultPrefix + ProbeSql;   // K10: READ UNCOMMITTED and a lock timeout, as every monitored read (SessionSafetyCensusTests)
                cmd.CommandTimeout = ProbeTimeoutSeconds;

                using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                if (!await reader.ReadAsync(ct))
                    return new FingerprintProbeResult(null, NoIdentityFailure);

                var machine = reader.IsDBNull(0) ? null : reader.GetString(0);
                var instance = reader.IsDBNull(1) ? null : reader.GetString(1);
                var serverName = reader.IsDBNull(2) ? null : reader.GetString(2);

                // MachineName and MasterCreateDate are BOTH load-bearing for the hash. If either is
                // absent the identity is not determinable, and a fingerprint built from a partial
                // read would be a fabricated identity that could collide with a real one. Refuse.
                if (string.IsNullOrWhiteSpace(machine) || reader.IsDBNull(3))
                    return new FingerprintProbeResult(null, NoIdentityFailure);

                var masterCreateDate = reader.GetDateTime(3);

                return new FingerprintProbeResult(new InstanceFingerprint
                {
                    MachineName = machine!,
                    InstanceName = instance,
                    ServerName = serverName,
                    MasterCreateDate = masterCreateDate,
                }, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Caller-initiated cancellation is not a probe failure — let it propagate so a
                // cancelled run does not look like an unfingerprintable server.
                throw;
            }
            catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct))
            {
                // K5 (W4-06; CancelledReadLoggedAsFailureCensusTests): a cancel that reaches here as a SqlException, or as the
                // InvalidOperationException of a reader the cancel closed, is still the cancel: never "no fingerprint".
                CancellationClassifier.LogCoincident(null, cancelEx);
                if (ct.IsCancellationRequested) throw new OperationCanceledException("Operation cancelled", cancelEx, ct);
                throw;
            }
            catch (Exception ex)
            {
                // Unreachable / denied / timeout / malformed. No fingerprint => not seated =>
                // not reported. The run gate states the outcome once, with the server name, at the decision point.
                // INV-LE R2-1 (lane bundle-lan-error-text): that sentence reaches every caller (pages, toasts, API, task
                // history), so it carries the FixHint or the house sentence, never the exception's text.
                return new FingerprintProbeResult(null, FailureText(ex));
            }
        }

        /// <summary>
        /// INV-LE R2-1. What a failed probe says, for EVERY caller: the FixHint (CheckRun wording) when one is known, else
        /// the house sentence with a log reference. The whole exception, SAS-redacted, goes to the log once under that
        /// reference. Since INV-RA (F14) this is the one composer, <see cref="SafeErrorText.ForResult(Exception, Microsoft.Extensions.Logging.ILogger?, FixContext, string?, string)"/>
        /// with no logger (Serilog), not a second copy of it. Guard: ProbeFailureTextTests (a refused connection through
        /// the real probe, and a certificate failure through SeatRunGate.Decide); the mutation that restores
        /// FirstLine(ex.Message) turns them red.
        /// </summary>
        internal static string FailureText(Exception ex)
            => SafeErrorText.ForResult(ex, null, FixContext.CheckRun, null, "SEATS identity probe");

        /// <summary>The first line of an error, at most 300 characters: the one helper the run gate, the probe and the
        /// CLI release verb share for error text (fix round 1, rule 2).</summary>
        internal static string FirstLine(string? message)
        {
            var line = (message ?? string.Empty).Split('\n')[0].Trim();
            return line.Length > MaxFailureLength ? line[..MaxFailureLength] : line;
        }
    }
}
