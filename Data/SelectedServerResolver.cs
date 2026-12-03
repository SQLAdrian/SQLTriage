/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    /// <summary>
    /// ONE server out of a connection record, and the record whose credentials reach it. A page that
    /// captures one of these before a confirm prompt and builds its connection from it afterwards
    /// cannot be moved to another server while the prompt is open.
    /// </summary>
    public sealed record ServerTarget(ServerConnection Record, string Server);

    /// <summary>
    /// Which ONE server a page scoped to the current connection talks to.
    ///
    /// <para><b>THE INVARIANT.</b> A connection record's <see cref="ServerConnection.ServerNames"/> can
    /// hold a LIST of servers (newline, semicolon or comma separated). No code passes it straight into
    /// <c>GetConnectionString</c>: it goes through <see cref="ServerConnection.GetServerList"/> or through
    /// this resolver first, so each connection string names exactly one server. A two-server data source
    /// does not connect (error 26 after about 2.6 s with System.Data.SqlClient, measured 2026-09-22 by the
    /// a page that passed the raw list failed for every multi-server record. Fixing that turns DDL that
    /// failed into DDL that runs, which is why the Alerts page's Extended Events deploys and the Ola
    /// deploy name the server in a confirm step first. <c>ServerListConnectionCensusTests</c> enforces
    /// the invariant from the compiled IL, per profile.</para>
    ///
    /// <para><b>THE RULE.</b> The instance picked in <see cref="GlobalInstanceSelector"/> when it is one
    /// of the current record's servers; otherwise that record's first server; otherwise nothing. Nothing
    /// means "no server is selected", never a silent fall-back to some other record.</para>
    ///
    /// <para><b>THE CREDENTIAL BOUNDARY (lane sweep2-sec1, 2026-09-22).</b> Every SQL connection string
    /// is built from the saved record that OWNS the server it names. A record's login, password,
    /// encryption and trust settings never go to a server outside its own
    /// <see cref="ServerConnection.GetServerList"/>. When no enabled record lists a server, nothing
    /// connects to it: the caller refuses and says why. <see cref="OwnerOf"/> is the owner rule, and
    /// <see cref="TargetFor"/> and <see cref="FirstWithServer"/> are its two page forms.
    /// <c>ServerListConnectionCensusTests</c> goes red from the compiled IL when a record picked with no
    /// predicate (the FIRST enabled record, the first of any record list, or the default record) is
    /// handed a server that did not come from that same record's list. What it cannot see is listed at
    /// <c>ServerListConnectionAnalyzer</c>'s declaration. Two deliberate exceptions, both discovery:
    /// <c>SqlTopologyProbe.ProbeAsync</c> and <c>ServerReachabilityCheck.ProbeAsync</c> probe servers
    /// found FROM a seed record with that seed's login (Adrian, 2026-09-22).</para>
    ///
    /// <para><b>A twin that resolves differently, left as it is.</b> The pure <c>Resolve</c> rule below
    /// keeps to the CURRENT record, because the pages that call it label themselves with it.
    /// <c>SqlServerConnectionFactory.GetCurrentConnectionString</c> and the dashboard's server acts
    /// resolve the selected instance with <see cref="OwnerOf"/> across EVERY enabled record instead. So a
    /// dashboard panel and a page on this rule can name different servers when the selected instance
    /// belongs to another record. Each still sends only the owning record's login to the server it
    /// names.</para>
    /// </summary>
    public static class SelectedServerResolver
    {
        /// <summary>
        /// THE OWNER RULE: the record whose login may reach <paramref name="serverName"/>. It is the FIRST
        /// enabled record, in the order given, whose <see cref="ServerConnection.GetServerList"/> contains
        /// the name, ignoring case. Null when no enabled record lists it; the caller must then refuse and
        /// never borrow another record's login.
        ///
        /// <para>Two records can list the same server (a duplicate, recorded by the WP2b Ola labels
        /// finding). The first one owns it, which is the rule <c>MultiInstanceTargetResolver</c> and
        /// <c>PrincipalTraceService.PlanTargets</c> already apply. That record lists the server, so the
        /// credential boundary holds. A caller that already holds a record Id keeps that record and does
        /// not re-resolve by name.</para>
        /// </summary>
        public static ServerConnection? OwnerOf(IEnumerable<ServerConnection>? records, string? serverName)
        {
            if (records == null || string.IsNullOrWhiteSpace(serverName)) return null;
            var name = serverName.Trim();
            foreach (var record in records)
            {
                if (record == null || !record.IsEnabled) continue;
                if (record.GetServerList().Contains(name, StringComparer.OrdinalIgnoreCase)) return record;
            }
            return null;
        }

        /// <summary>
        /// The owner of <paramref name="serverName"/> paired with that record's own spelling of it, or
        /// null when no enabled record lists it. See <see cref="OwnerOf"/>.
        /// </summary>
        public static ServerTarget? TargetFor(IEnumerable<ServerConnection>? records, string? serverName)
        {
            var owner = OwnerOf(records, serverName);
            if (owner == null) return null;
            var name = serverName!.Trim();
            foreach (var declared in owner.GetServerList())
                if (string.Equals(declared, name, StringComparison.OrdinalIgnoreCase))
                    return new ServerTarget(owner, declared);
            return null;
        }

        /// <summary>
        /// The first enabled record that lists at least one server, paired with its own first server.
        /// Null when no enabled record lists a server. A record with a blank server list is skipped, so it
        /// can never hide the records after it.
        /// </summary>
        public static ServerTarget? FirstWithServer(IEnumerable<ServerConnection>? records)
        {
            if (records == null) return null;
            foreach (var record in records)
            {
                if (record == null || !record.IsEnabled) continue;
                var servers = record.GetServerList();
                if (servers.Count > 0) return new ServerTarget(record, servers[0]);
            }
            return null;
        }

        /// <summary>The pure rule, for tests and for callers that already hold the two inputs.</summary>
        public static ServerTarget? Resolve(ServerConnection? current, string? selectedInstance)
        {
            if (current == null) return null;

            var servers = current.GetServerList();
            if (servers.Count == 0) return null;

            if (!string.IsNullOrWhiteSpace(selectedInstance))
            {
                var picked = servers.FirstOrDefault(
                    s => string.Equals(s, selectedInstance.Trim(), StringComparison.OrdinalIgnoreCase));
                if (picked != null) return new ServerTarget(current, picked);
            }

            return new ServerTarget(current, servers[0]);
        }

        /// <summary>
        /// The page form: the process-wide current record and the process-wide selected instance, read
        /// once. Both are singletons, so another session can move either one at any moment. A caller that
        /// prompts before it acts must keep the returned target and must not call this again after the
        /// prompt.
        /// </summary>
        public static ServerTarget? Resolve(IServerConnectionManager connections, GlobalInstanceSelector? selector)
            => Resolve(connections.CurrentServer, selector?.SelectedInstance);

        /// <summary>
        /// The same rule for a page that holds the selected record by ID (IServerContextService.CurrentServerId)
        /// rather than through <see cref="IServerConnectionManager.CurrentServer"/>: the record is read from the
        /// work view by id, then <see cref="Resolve(ServerConnection?, string?)"/>. Null when no record is
        /// selected or it lists no server. The Remediation page's target (critic C3-M5, 2026-11-04);
        /// guarded by SelectedServerResolverTests.ResolveSelected_*.
        /// </summary>
        public static ServerTarget? ResolveSelected(IServerConnectionManager connections, string? recordId, string? selectedInstance)
        {
            if (connections == null || string.IsNullOrEmpty(recordId)) return null;
            return Resolve(connections.GetConnection(recordId), selectedInstance);
        }

        /// <summary>
        /// The page form of <see cref="ResolveSelected(IServerConnectionManager, string?, string?)"/>: the selector is read
        /// here, once, so a page never reads <see cref="GlobalInstanceSelector.SelectedInstance"/> itself
        /// (InstanceSelectionCensusTests.Every_reader_of_the_selected_instance_is_listed). The Remediation page's target.
        /// </summary>
        public static ServerTarget? ResolveSelectedFromSelector(IServerConnectionManager connections, string? recordId, GlobalInstanceSelector? selector)
            => ResolveSelected(connections, recordId, selector?.SelectedInstance);
    }
}
