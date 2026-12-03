// In the name of God, the Merciful, the Compassionate
// Read-only per-server topology probe: discovers replication / AG / mirroring / log-shipping / linked-server
// neighbours + an aggregate client count. NEVER writes. Each source is independently guarded so a missing
// feature (no AG, no distributor, no msdb log-shipping tables) never fails the probe.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services.Discovery
{
    public sealed class SqlTopologyProbe
    {
        private readonly ILogger<SqlTopologyProbe>? _log;
        public SqlTopologyProbe(ILogger<SqlTopologyProbe>? log = null) => _log = log;

        /// <summary>
        /// Connects to <paramref name="serverName"/> with <paramref name="seed"/>'s login and reads its
        /// topology edges.
        ///
        /// <para><b>A named exception to the credential boundary</b> stated at <c>SelectedServerResolver</c>
        /// (Adrian, 2026-09-22, lane sweep2-sec1): <paramref name="serverName"/> is a server found FROM the
        /// seed, and the seed record need not list it. The caller is
        /// <c>EnvironmentDiscoveryService.DiscoverAsync</c>, which says why. <c>ServerListConnectionCensusTests</c>
        /// does not flag this call, because the seed is a parameter (the analyser's blind spot 1), and its
        /// test <c>Discovery_exception_sites_are_seen_and_not_flagged</c> goes red if that ever changes.</para>
        /// </summary>
        public async Task<ProbeResult> ProbeAsync(ServerConnection seed, string serverName, int timeoutSeconds, CancellationToken ct)
        {
            var result = new ProbeResult { Server = serverName };
            var connectionWasOpen = false;
            var step = ReadTopology;
            Exception? failure = null;
            try
            {
                var connStr = seed.GetConnectionString(serverName, "master");
                using var conn = new SqlConnection(connStr);
                await conn.OpenAsync(ct).ConfigureAwait(false);
                connectionWasOpen = true;   // from here on, a refusal or a statement error is an answer

                using (var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + TopologySql, conn) { CommandTimeout = timeoutSeconds })
                using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var target = reader.IsDBNull(0) ? "" : reader.GetString(0);
                        var kindStr = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        var detail = reader.IsDBNull(2) ? "" : reader.GetString(2);
                        if (string.IsNullOrWhiteSpace(target)) continue;
                        if (TryMapKind(kindStr, out var kind))
                            result.Edges.Add((target.Trim(), kind, detail ?? ""));
                    }
                }

                step = ReadClientCount;
                using (var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + ClientCountSql, conn) { CommandTimeout = timeoutSeconds })
                using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                {
                    if (await reader.ReadAsync(ct).ConfigureAwait(false))
                        ApplyClientCount(result, reader.IsDBNull(0) ? null : reader.GetValue(0), reader.IsDBNull(1) ? null : reader.GetValue(1));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(_log, cancelEx); throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
            catch (Exception ex)
            {
                failure = ex;
                _log?.LogDebug(ex, "Topology probe for {Server} ended early (connection opened: {Opened})", serverName, connectionWasOpen);
            }
            ApplyProbeOutcome(result, connectionWasOpen, failure, step);
            _log?.LogDebug("Topology probe done: {Server} reachable={Reachable} unmeasured={Unmeasured}",
                serverName, result.Reachable ? "true" : "false", result.Unmeasured ?? "none");
            return result;
        }

        internal const string ReadTopology = "the topology read (linked servers, replication, AG, mirroring, log shipping)";
        internal const string ReadClientCount = "the client count (sys.dm_exec_sessions)";

        /// <summary>The <see cref="ProbeResult.Unmeasured"/> sentence for a login without VIEW SERVER STATE (lane
        /// gemini-tables-build batch 3, critic B3-D4, ruled 2026-11-05). DiscoveredServerTriage shows it as the candidate's
        /// Reason. Pinned by TopologyClientCountTests.</summary>
        internal const string ClientCountNeedsViewServerStateText =
            "Connected, but the client count needs VIEW SERVER STATE, so it was not measured.";

        /// <summary>
        /// The client count read's two columns (critic B3-D13): the count, and the VIEW SERVER STATE bit read in the SAME
        /// batch (1 on Azure SQL Database, EngineEdition 5, as guard G4 treats it). Without that permission SQL Server
        /// FILTERS sys.dm_exec_sessions to the login's own session (measured: 96/1/96 on .\OLD2017, AlertServerStateGuardCensusTests'
        /// ServerStateObjects), so the count is not a measurement: <see cref="ProbeResult.ClientCount"/> stays null and
        /// <see cref="ProbeResult.ClientCountNeedsViewServerState"/> is set, which <see cref="ApplyProbeOutcome"/> turns into
        /// <see cref="ClientCountNeedsViewServerStateText"/>. A NULL or 0 bit is not held. Pinned by TopologyClientCountTests.
        /// </summary>
        internal static void ApplyClientCount(ProbeResult result, object? count, object? viewServerState)
        {
            var held = viewServerState != null && Convert.ToInt32(viewServerState) == 1;
            result.ClientCountNeedsViewServerState = !held;
            result.ClientCount = held ? Convert.ToInt32(count ?? 0) : null;
        }

        /// <summary>The /environment toolbar's " (M not measured)" after its hosts sum, or empty when every count was measured
        /// (critic B3-D4): the sum skips a null count, never reads it as 0. Here, not on the page, because the page is
        /// compiled only with the operations module and its test must compile in every profile. Pinned by TopologyClientCountTests.</summary>
        internal static string NotMeasuredSuffix(IEnumerable<int?> counts)
        {
            var m = counts.Count(c => c == null);
            return m > 0 ? $" ({m} not measured)" : "";
        }

        /// <summary>
        /// THE reachability decision for a topology probe, in ONE place, and the ONLY writer of
        /// <see cref="ProbeResult.Reachable"/> (census: RefusedQueryReachabilityCensusTests; table:
        /// RefusedQueryReachabilityTests). Defect class refused-query-marks-server-offline (meta), the same table as
        /// <c>HealthCheckService.ApplyPollOutcome</c>:
        /// <list type="table">
        /// <item>before open, any failure -&gt; not reachable, the failure is the error.</item>
        /// <item>after open, no failure -&gt; reachable.</item>
        /// <item>after open, everything <see cref="ServerAnswerClassifier.ServerAnswered(Exception?, bool)"/> calls an
        /// answer (refusals 229/262/297/300, user errors, any statement error under severity 20), a command timeout (-2)
        /// and a non-SQL exception from our reader -&gt; reachable, and the step that did not finish is named in
        /// <see cref="ProbeResult.Unmeasured"/>. The timeout departs from the classifier on purpose, as in
        /// ApplyPollOutcome, so the only no-answer after open is <see cref="ServerAnswerClassifier.ConnectionLost"/>.</item>
        /// <item>after open, severity 20+ -&gt; not reachable: a broken connection is not an answer.</item>
        /// </list>
        /// </summary>
        internal static void ApplyProbeOutcome(ProbeResult result, bool connectionWasOpen, Exception? failure, string step)
        {
            bool reachable;
            if (!connectionWasOpen)
                reachable = failure == null;
            else
                reachable = !ServerAnswerClassifier.ConnectionLost(failure);   // refusals, statement errors, -2 timeout: reachable

            result.Reachable = reachable;
            if (!reachable)
            {
                result.Error = failure is null ? "the probe did not connect" : SafeErrorText.ForSharedStore(failure, null);
                result.Unmeasured = null;
            }
            else if (failure != null)
            {
                result.Error = null;
                result.Unmeasured = $"Connected, but {step} did not finish: {SafeErrorText.ForSharedStore(failure, null)}";
            }
            else
            {
                result.Error = null;
                // Everything was read; a client count read without VIEW SERVER STATE is still not a measurement.
                result.Unmeasured = result.ClientCountNeedsViewServerState ? ClientCountNeedsViewServerStateText : null;
            }
        }

        private static bool TryMapKind(string s, out EdgeKind kind)
        {
            switch (s)
            {
                case "linked-server":          kind = EdgeKind.LinkedServer; return true;
                case "replication-publisher":  kind = EdgeKind.ReplicationPublisher; return true;
                case "replication-subscriber": kind = EdgeKind.ReplicationSubscriber; return true;
                case "ag-replica":             kind = EdgeKind.AgReplica; return true;
                case "mirror-partner":         kind = EdgeKind.MirrorPartner; return true;
                case "logship-primary":        kind = EdgeKind.LogShipPrimary; return true;
                case "logship-secondary":      kind = EdgeKind.LogShipSecondary; return true;
                default:                        kind = EdgeKind.LinkedServer; return false;
            }
        }

        // Distinct client hosts currently connected (aggregate only — never per-client nodes), and the VIEW SERVER STATE
        // bit from the same batch (critic B3-D13; ApplyClientCount reads both). The DMV is read whatever the bit says, so a
        // login refused the read outright (DENY SELECT, Msg 229) still takes the refusal path in ApplyProbeOutcome.
        internal const string ClientCountSql =
            "SET NOCOUNT ON; " +
            "DECLARE @vss int = CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN 1 " +
            "ELSE ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW SERVER STATE'), 0) END; " +
            "SELECT COUNT(DISTINCT host_name) AS client_count, @vss AS view_server_state FROM sys.dm_exec_sessions " +
            "WHERE is_user_process = 1 AND host_name IS NOT NULL AND host_name <> '';";

        // Read-only. Returns (TargetServer, Kind, Detail). Each source guarded by TRY/CATCH.
        private const string TopologySql = @"
SET NOCOUNT ON;
DECLARE @me sysname = @@SERVERNAME;
DECLARE @r TABLE (TargetServer nvarchar(256), Kind varchar(32), Detail nvarchar(256));

BEGIN TRY
  INSERT INTO @r (TargetServer, Kind, Detail)
  SELECT name, 'linked-server', ISNULL(provider, '') FROM sys.servers WHERE is_linked = 1 AND name <> @me;
END TRY BEGIN CATCH END CATCH;

BEGIN TRY
  INSERT INTO @r (TargetServer, Kind, Detail)
  SELECT name, 'replication-publisher', 'sys.servers is_publisher' FROM sys.servers WHERE is_publisher = 1 AND name <> @me;
END TRY BEGIN CATCH END CATCH;

BEGIN TRY
  INSERT INTO @r (TargetServer, Kind, Detail)
  SELECT name, 'replication-subscriber', 'sys.servers is_subscriber' FROM sys.servers WHERE is_subscriber = 1 AND name <> @me;
END TRY BEGIN CATCH END CATCH;

BEGIN TRY
  INSERT INTO @r (TargetServer, Kind, Detail)
  SELECT DISTINCT ar.replica_server_name, 'ag-replica', ag.name
  FROM sys.availability_replicas ar
  JOIN sys.availability_groups ag ON ag.group_id = ar.group_id
  WHERE ar.replica_server_name <> @me;
END TRY BEGIN CATCH END CATCH;

BEGIN TRY
  INSERT INTO @r (TargetServer, Kind, Detail)
  SELECT DISTINCT mirroring_partner_instance, 'mirror-partner', ISNULL(DB_NAME(database_id), '')
  FROM sys.database_mirroring
  WHERE mirroring_partner_instance IS NOT NULL;
END TRY BEGIN CATCH END CATCH;

BEGIN TRY
  INSERT INTO @r (TargetServer, Kind, Detail)
  SELECT DISTINCT secondary_server, 'logship-secondary', ISNULL(secondary_database, '')
  FROM msdb.dbo.log_shipping_primary_secondaries;
END TRY BEGIN CATCH END CATCH;

BEGIN TRY
  INSERT INTO @r (TargetServer, Kind, Detail)
  SELECT DISTINCT primary_server, 'logship-primary', ISNULL(primary_database, '')
  FROM msdb.dbo.log_shipping_secondary;
END TRY BEGIN CATCH END CATCH;

-- Replication subscribers from the distribution database (best-effort; schema varies by version).
BEGIN TRY
  IF EXISTS (SELECT 1 FROM sys.databases WHERE is_distributor = 1)
  BEGIN
    DECLARE @dist sysname = (SELECT TOP 1 name FROM sys.databases WHERE is_distributor = 1);
    DECLARE @sql nvarchar(max) = N'
      SELECT DISTINCT s.srvname, ''replication-subscriber'', ISNULL(p.publication, '''')
      FROM ' + QUOTENAME(@dist) + N'.dbo.MSsubscriptions sub
      JOIN ' + QUOTENAME(@dist) + N'.dbo.MSpublications p ON p.publication_id = sub.publication_id
      JOIN master.sys.sysservers s ON s.srvid = sub.subscriber_id
      WHERE s.srvname <> @me';
    INSERT INTO @r (TargetServer, Kind, Detail) EXEC sys.sp_executesql @sql, N'@me sysname', @me = @me;
  END
END TRY BEGIN CATCH END CATCH;

SELECT TargetServer, Kind, Detail FROM @r
WHERE TargetServer IS NOT NULL AND LTRIM(RTRIM(TargetServer)) <> '';";
    }
}
