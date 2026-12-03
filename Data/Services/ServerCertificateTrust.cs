/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services;

/// <summary>
/// INV-8g (U8 C10, N2 a): a new connection validates the server certificate. This class is the ONLY production code
/// that may set <see cref="ServerConnection.TrustServerCertificate"/> to a constant true, and it records why and when
/// (<see cref="ServerConnection.TrustServerCertificateReason"/>, <see cref="ServerConnection.TrustServerCertificateGrantedUtc"/>).
/// A stored true with no grant time is LEGACY (<see cref="ServerConnection.TrustIsLegacy"/>): kept, and listed once by
/// the Servers page notice.
///
/// <para>Guards: <c>TrustServerCertificateCensusTests</c> (IL over the product assembly: a constant true reaches
/// <c>set_TrustServerCertificate</c> or the property's backing field only in <see cref="Grant"/>; no connection-string
/// literal names the keyword outside this class; no literal names <c>sql.connection.encrypt</c>), and
/// <c>ServerCertificateTrustTests</c> (a decision table over the whole input space of <see cref="Grant"/>,
/// <see cref="Revoke"/>, <see cref="ApplyDialogChoice"/> and <see cref="FlagFor"/>). These four are rule-6 surfaces:
/// a fix round may only delete, move, narrow or test them.</para>
/// </summary>
public static class ServerCertificateTrust
{
    public const string ReasonAfterError = "Trusted by an operator after a certificate error";
    public const string ReasonTicked = "Ticked in the server dialog";
    public const string ReasonImported = "Imported with this setting";

    /// <summary>Trust this record's server certificate, recording why and when (UTC).</summary>
    /// <exception cref="ArgumentNullException"><paramref name="conn"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is null or blank: a grant always says why.</exception>
    public static void Grant(ServerConnection conn, string reason, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(conn);
        if (string.IsNullOrWhiteSpace(reason))
            throw new AuthoredArgumentException("A certificate-trust grant must say why.", nameof(reason));

        conn.TrustServerCertificate = true;
        conn.TrustServerCertificateReason = reason;
        conn.TrustServerCertificateGrantedUtc = AsUtc(nowUtc);
    }

    /// <summary>Validate this record's server certificate again: the flag goes false and the reason and time clear.</summary>
    public static void Revoke(ServerConnection conn)
    {
        ArgumentNullException.ThrowIfNull(conn);
        conn.TrustServerCertificate = false;
        conn.TrustServerCertificateReason = null;
        conn.TrustServerCertificateGrantedUtc = null;
    }

    /// <summary>
    /// The server dialog's save rule, called by every Servers page save path (edit, single add, multi add) before the
    /// manager call. <paramref name="target"/> carries the operator's tick; <paramref name="stored"/> is the record as
    /// stored (null for an add).
    /// <list type="bullet">
    /// <item>Unticked: <see cref="Revoke"/>.</item>
    /// <item>Ticked, and the stored record already trusts, and every server the target lists is one the stored record
    /// listed (<see cref="ServerConnection.GetServerList"/>, ordinal, case-insensitive): the stored reason and time are
    /// kept as they are (a legacy record stays legacy; the dialog never invents a grant the operator did not make).</item>
    /// <item>Ticked, and the stored record already trusts, but the target lists a server the stored record did not:
    /// <see cref="Revoke"/>. A grant covers only the hosts it was granted for, and the dialog's tick was pre-filled from
    /// the stored record, so it is not a fresh choice for the new host (U8 stage-3 gate G1-09, lane
    /// bundle-census-blind-spots ruling R1). The operator re-ticks (a fresh grant on the next save) or uses "Trust this
    /// server's certificate" after the first error (<see cref="TrustAfterError"/>).</item>
    /// <item>Ticked, and the stored record does not trust (or there is none): <see cref="Grant"/> with
    /// <see cref="ReasonTicked"/>.</item>
    /// </list>
    /// </summary>
    public static void ApplyDialogChoice(ServerConnection target, ServerConnection? stored, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (!target.TrustServerCertificate)
        {
            Revoke(target);
            return;
        }

        if (stored?.TrustServerCertificate == true)
        {
            var covered = stored.GetServerList();
            if (!target.GetServerList().All(s => covered.Contains(s, StringComparer.OrdinalIgnoreCase)))
            {
                Revoke(target);
                return;
            }

            target.TrustServerCertificateReason = stored.TrustServerCertificateReason;
            target.TrustServerCertificateGrantedUtc = stored.TrustServerCertificateGrantedUtc;
            return;
        }

        Grant(target, ReasonTicked, nowUtc);
    }

    /// <summary>
    /// The ONE trust lookup for a caller that knows only a server name or a record Id (the dbatools callers). It
    /// resolves the record exactly as <c>DbatoolsRemediationExecutor.ResolveConnectionString</c> does: the record
    /// with that Id, else the FIRST stored record whose <see cref="ServerConnection.GetServerList"/> contains the
    /// name (ordinal, case-insensitive). Its flag; false when the manager is null, the name is blank, or no record
    /// matches.
    /// </summary>
    public static bool FlagFor(IServerConnectionManager? mgr, string? serverNameOrId)
    {
        if (mgr is null || string.IsNullOrWhiteSpace(serverNameOrId)) return false;
        var key = serverNameOrId.Trim();
        var record = mgr.GetConnection(key)
                     ?? mgr.GetConnections()
                         .FirstOrDefault(c => c.GetServerList().Contains(key, StringComparer.OrdinalIgnoreCase));
        return record?.TrustServerCertificate == true;
    }

    /// <summary>
    /// The Servers page's "Trust this server's certificate" handler (C11.3): reload the record by Id, grant with
    /// <see cref="ReasonAfterError"/>, save, audit. Returns the saved record, or null when the caller may not change
    /// server records, the record is gone, or the save was refused (the record is then left as it was).
    /// </summary>
    internal static ServerConnection? TrustAfterError(
        IServerConnectionManager mgr, string? connectionId, bool canManageServers, DateTime nowUtc,
        Action<string?, string?>? audit)
    {
        ArgumentNullException.ThrowIfNull(mgr);
        if (!canManageServers || string.IsNullOrEmpty(connectionId)) return null;

        var conn = mgr.GetRegisteredConnection(connectionId);   // M2: a write-back reads the whole live record, never a view
        if (conn is null) return null;

        var before = (conn.TrustServerCertificate, conn.TrustServerCertificateReason, conn.TrustServerCertificateGrantedUtc);
        Grant(conn, ReasonAfterError, nowUtc);
        var result = mgr.UpdateConnection(conn);
        if (!result.Succeeded)
        {
            (conn.TrustServerCertificate, conn.TrustServerCertificateReason, conn.TrustServerCertificateGrantedUtc) = before;
            return null;
        }

        audit?.Invoke(before.TrustServerCertificate ? "true" : "false", "true");
        return conn;
    }

    /// <summary>The legacy records the notice lists: legacy trust, and not acknowledged by Id.</summary>
    internal static List<ServerConnection> LegacyNoticeList(
        IEnumerable<ServerConnection> connections, IEnumerable<string>? ackedIds)
    {
        var acked = new HashSet<string>(ackedIds ?? Array.Empty<string>(), StringComparer.Ordinal);
        return connections.Where(c => c.TrustIsLegacy && !acked.Contains(c.Id)).ToList();
    }

    /// <summary>
    /// The notice's "Got it" handler (C10.3, SB-20): records the listed Ids as acknowledged. Refused (false, nothing
    /// written) when the caller may not change server records.
    /// </summary>
    internal static bool AcknowledgeLegacyNotice(
        UserSettingsService settings, IEnumerable<ServerConnection> listed, bool canManageServers)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!canManageServers) return false;
        var ids = listed.Select(c => c.Id).Where(id => !string.IsNullOrEmpty(id)).ToList();
        if (ids.Count == 0) return false;
        settings.AddLegacyCertificateTrustNoticeAckedIds(ids);
        return true;
    }

    private static DateTime AsUtc(DateTime t) => t.Kind switch
    {
        DateTimeKind.Utc => t,
        DateTimeKind.Local => t.ToUniversalTime(),
        _ => DateTime.SpecifyKind(t, DateTimeKind.Utc),
    };
}
