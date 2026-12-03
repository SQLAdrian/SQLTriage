/* In the name of God, the Merciful, the Compassionate */

using System;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    /// <summary>
    /// Turns a requested server (a server name, or a connection record's id) into ONE server and the
    /// record that owns it, for code that acts on a server it was asked for: the remediation executor,
    /// the missing-index and sizing reads, and the deferred verification re-check.
    ///
    /// <para><b>THE INVARIANT</b> (lane gemini-tables-build batch 2, item
    /// multi-server-record-acts-on-first-server, finding C3-M3): code that resolves a server from a
    /// multi-server connection record acts on the server it was asked for, or refuses with a sentence; it
    /// never silently takes the first. Guarded by <c>ServerRecordResolverTests</c> (the rule) and by SHAPE 4
    /// of <c>ServerListConnectionCensusTests</c> (no product method finds a record by a server name and then
    /// connects to that record's first server; read from the compiled IL on each profile).</para>
    ///
    /// <para><b>THE RULE.</b> A record id resolves to the record's one server, or is refused when the record
    /// holds more than one (or none): an id alone cannot say which server was meant. A server name resolves
    /// to the first record, in the work view's order, whose <see cref="ServerConnection.GetServerList"/>
    /// lists it (ignoring case), in THAT record's spelling, so the connection string names the instance as
    /// it was configured. Lifted from MissingIndexService's prefer-the-match form, with the silent
    /// first-server fallback on the id path replaced by the refusal.</para>
    ///
    /// <para><b>THE SEAT RULE (finding C3-L1, read 2026-11-04).</b> The input is
    /// <see cref="IServerConnectionManager.GetConnection"/> and <see cref="IServerConnectionManager.GetConnections"/>,
    /// which are the WORK view (ConnectionManager.cs: a record holding a refused server comes back as a
    /// trimmed view listing only the admitted ones). So this resolver can only ever return a server the seat
    /// rule admits; a refused server is "not registered" here, exactly as before.</para>
    /// </summary>
    public static class ServerRecordResolver
    {
        /// <summary>
        /// The outcome: a target, or a refusal sentence, or neither (nothing registered under that name or id;
        /// callers keep their own "No connection registered" sentence for that).
        /// </summary>
        public sealed record Resolution(ServerTarget? Target, string? Refusal);

        public static Resolution Resolve(IServerConnectionManager connections, string? serverNameOrId)
        {
            if (connections == null || string.IsNullOrWhiteSpace(serverNameOrId)) return new(null, null);
            var asked = serverNameOrId.Trim();

            var byId = connections.GetConnection(asked);
            if (byId != null)
            {
                var servers = byId.GetServerList();
                foreach (var s in servers)
                    if (string.Equals(s, asked, StringComparison.OrdinalIgnoreCase))
                        return new(new ServerTarget(byId, s), null);
                if (servers.Count == 1) return new(new ServerTarget(byId, servers[0]), null);
                return new(null, servers.Count == 0
                    ? $"Connection '{byId.Id}' lists no server, so no server was acted on."
                    : $"Connection '{byId.Id}' holds {servers.Count} servers ({string.Join(", ", servers)}); " +
                      "name the server to act on. Nothing was run.");
            }

            foreach (var record in connections.GetConnections())
                foreach (var s in record.GetServerList())
                    if (string.Equals(s, asked, StringComparison.OrdinalIgnoreCase))
                        return new(new ServerTarget(record, s), null);

            return new(null, null);
        }

        /// <summary>
        /// The connection string for the resolved server, or null when nothing resolved. A refusal is handed
        /// to <paramref name="onRefusal"/> (callers log it) and returns null, so a caller's existing
        /// "could not resolve" path refuses too.
        /// </summary>
        public static string? ConnectionString(IServerConnectionManager connections, string? serverNameOrId,
            string? database = "master", Action<string>? onRefusal = null)
        {
            var r = Resolve(connections, serverNameOrId);
            if (r.Refusal != null) onRefusal?.Invoke(r.Refusal);
            return r.Target?.Record.GetConnectionString(r.Target.Server,
                string.IsNullOrWhiteSpace(database) ? "master" : database);
        }
    }
}
