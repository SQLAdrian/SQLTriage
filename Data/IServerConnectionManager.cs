/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    /// <summary>
    /// Outcome of a connection mutation. Returned (never thrown) so the FOUR call sites that mutate
    /// connections — Servers.razor, EnvironmentView.razor, Onboarding.razor and Settings.razor.cs
    /// (config import) — can render an honest reason instead of the operator
    /// watching a click do nothing.
    ///
    /// A refusal is NEVER a silent no-op: <see cref="Reason"/> is always populated when
    /// <see cref="Succeeded"/> is false.
    /// </summary>
    public sealed record ConnectionChangeResult(bool Succeeded, string? Reason)
    {
        public static readonly ConnectionChangeResult Ok = new(true, null);
        public static ConnectionChangeResult Refused(string reason) => new(false, reason);
    }

    /// <summary>One registered server the seat rule admits for work, with the connection record that owns it.</summary>
    public sealed record WorkableServer(ServerConnection Connection, string Server);

    /// <summary>
    /// Abstraction over ServerConnectionManager — enables testing without live SQL connections.
    ///
    /// <para><b>M2 (lane bundle-licence-seats): the four enumerators are the WORK view.</b> GetConnections,
    /// GetEnabledConnections, GetEnabledServerNames and GetConnection return only what the seat rule admits for work
    /// (ISeatRegister.WorkableOf, through <see cref="GetWorkableServers"/>): on a paid licence everything, exactly as
    /// before; on Free only the seated instance (or, with no seat held, the first enabled server). A record that holds
    /// both an admitted and a refused server is returned as a TRIMMED VIEW (ServerConnection.IsMonitoringView), which
    /// AddConnection and UpdateConnection refuse, so a view is never written back. Management surfaces (the Servers page,
    /// add/edit/remove, settings export/import, the config API routes, certificate trust, the licence request) read the
    /// whole register through <see cref="GetRegisteredConnections"/> / <see cref="GetRegisteredConnection"/>, and every
    /// such caller is on the allow-list of ServerEnumerationCensusTests with its reason.</para>
    /// </summary>
    public interface IServerConnectionManager
    {
        event Action? OnConnectionChanged;

        List<ServerConnection> GetConnections();
        List<ServerConnection> GetEnabledConnections();
        string[] GetEnabledServerNames();
        ServerConnection? GetConnection(string id);

        /// <summary>M2: every (record, server) pair the seat rule admits for work, enabled records only, in list order.
        /// The default is for test doubles (every enabled server); ServerConnectionManager asks the seat register.</summary>
        IReadOnlyList<WorkableServer> GetWorkableServers() =>
            GetEnabledConnections().SelectMany(c => c.GetServerList().Select(s => new WorkableServer(c, s))).ToList();

        /// <summary>M2: the WHOLE register, unfiltered, the live records (management only: ServerEnumerationCensusTests).</summary>
        List<ServerConnection> GetRegisteredConnections() => GetConnections();

        /// <summary>M2: one record by id, unfiltered, the live record (management and write-back only).</summary>
        ServerConnection? GetRegisteredConnection(string id) => GetConnection(id);
        ServerConnection? GetDefaultConnection();
        ServerConnection? CurrentServer { get; }

        // These return a result rather than void so a licence refusal reaches the operator. Existing
        // callers that ignore the return value still compile unchanged (C# allows discarding a
        // return), which is why this was a safe signature change across all five surfaces.
        ConnectionChangeResult AddConnection(ServerConnection connection);
        ConnectionChangeResult UpdateConnection(ServerConnection connection);
        ConnectionChangeResult RemoveConnection(string id);
        /// <summary>
        /// Retargets the PROCESS-WIDE current server. Every screen open in this process reads it,
        /// so the write needs a <see cref="ConnectionRetargetGrant"/> saying who is asking — see
        /// that type for why the decision is a parameter rather than a guard at the call sites.
        /// Returns the outcome; it never throws and it is never a silent no-op.
        /// </summary>
        ConnectionRetargetOutcome SetCurrentServer(string? serverId, ConnectionRetargetGrant grant);
        void UpdateSuccessfulServers(string connectionId, List<string> successfulServers);

        bool DiscoveryCompleted { get; }

        (string[] instances,
         Dictionary<string, string> instanceToConnId,
         HashSet<string> connectionsWithSqlWatch) GetDiscoveryCache();

        void CacheDiscoveryResults(
            string[] instances,
            Dictionary<string, string> instanceToConnId,
            HashSet<string> connectionsWithSqlWatch);
    }
}
