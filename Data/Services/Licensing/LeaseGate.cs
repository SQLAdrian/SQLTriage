/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace SQLTriage.Data.Services.Licensing;

/// <summary>Why a lease decision did not grant. None = granted (or no lease is required).</summary>
public enum LeaseReason { None, NoLease, Expired, Revoked, WrongId, Invalid }

/// <summary>
/// The lease verdict for ONE bundle. <see cref="Granted"/> is what LicenseService.SafeReplace reads at the chokepoint
/// (INV-L1). <see cref="Required"/> is the bundle's signed features.leaseRequired; <see cref="LicenseId"/> is the
/// bundle's signed licence id the verdict was made for, so SafeReplace can refuse a verdict made for another bundle.
/// <see cref="WipesKeyNow"/> is true for a revocation, which removes the saved licence key at once.
/// <see cref="StartsWipeHold"/> is true for a leased licence past notAfterUtc + graceHours: Full stops at once and the
/// <see cref="CoveredInstances"/> (lane bundle-licence-seats, M3 stage 3a) is the GRANTING deciding lease's signed covered
/// list: set only when a leaseRequired bundle is granted by a v2 lease, null otherwise. Nothing decides on it in stage 3a.
/// </summary>
public sealed record LeaseDecision(
    bool Granted,
    LeaseReason Reason,
    bool Required,
    string? LicenseId,
    DateTime? EndsUtc = null,
    DateTime? StopsUtc = null,
    bool EndingSoon = false,
    IReadOnlyList<LeaseCoveredInstance>? CoveredInstances = null,
    string? InstallHost = null)
{
    /// <summary>A bundle without leaseRequired that no revocation touches: it behaves exactly as before leases.</summary>
    public static LeaseDecision NotRequired(string? licenseId) => new(true, LeaseReason.None, false, licenseId);

    /// <summary>A revocation removes the saved licence key at once.</summary>
    public bool WipesKeyNow => Reason == LeaseReason.Revoked;

    /// <summary>A LEASED bundle past its stop time starts the wipe hold. A legacy bundle never reaches Expired here: its
    /// licenseExpiryUtc lapse is LicenseService's own branch and never wipes.</summary>
    public bool StartsWipeHold => Reason == LeaseReason.Expired && Required;
}

/// <summary>
/// The lease state LicenseService publishes for the activation card (INV-L8): whether the bundle needs a lease, when the
/// deciding lease ends and stops, the one LeaseWording notice for its state, and the clock notice. Never key material.
/// </summary>
public sealed record LeaseNotice(bool Required, DateTime? EndsUtc, DateTime? StopsUtc, string? Notice, string? ClockNotice,
    bool HoldActive = false, bool HoldAcknowledged = false)
{
    public static LeaseNotice None { get; } = new(false, null, null, null, null);

    /// <summary>INV-L12: the notice says the saved licence key was removed (LeaseWording.Revoked is shown ONLY then). The
    /// card renders this notice above its failure line, even when a failure exists.</summary>
    public bool KeyRemoved => string.Equals(Notice, LeaseWording.Revoked, StringComparison.Ordinal);
}

/// <summary>A revocation the clock store keeps (sticky across restarts while the store survives; INV-L2).</summary>
public sealed record LicenceRevocation(string LicenseId, string Customer, DateTime RevokedIssuedUtc);

/// <summary>
/// INV-L1 / INV-L2 / INV-L6 (lane licence-leases-and-revocation): the PURE lease decision. No clock, no disk: the
/// caller passes the verified leases, the store's revocation records and the licence clock's effective now
/// (LicenceClock.EffectiveNowUtc, INV-L4). Guard: LeaseGateTests; through the service, LeaseUnlockTests.
///
/// <para><b>Rules.</b> Among VALID leases for one licence id (ordinal), the one with the LATEST issuedUtc decides (a tie
/// goes to revoked). A revocation record, or a deciding revoked lease, for this bundle's id, or a record for this
/// bundle's customer (the AAD client name), denies Full whether or not the bundle is leaseRequired (C-6). Otherwise a
/// bundle without leaseRequired is granted as before. A leaseRequired bundle with a blank licence id is denied (C-20).
/// An active deciding lease grants until notAfterUtc + graceHours; from then on it is Expired. A lease for a different
/// id is ignored.</para>
///
/// <para><b>Honest limits (INV-L9).</b> This is client-side enforcement: it stops honest and casual misuse, not someone
/// who patches the exe, so it is never tamper-proof. Deleting licence-clock.dat resets the clock mark to the signed
/// floor and forgets the revocation records (the key wipe and the lease end still bound it). A revoked lease acts only
/// once its FILE is placed beside the exe, so with 6-12 month leases revocation latency is up to the lease length.
/// Leases bind only builds that contain this lane: an older exe ignores leaseRequired (BundleCrypto deserialises with
/// default options) and runs the bundle until its signed licenseExpiryUtc, so a leaseRequired bundle is sent only with a
/// kit at or after this lane's build, and its licenseExpiryUtc is the hard backstop (C-5).</para>
/// </summary>
public static class LeaseGate
{
    /// <summary>Adrian Q2: the ending-soon notice starts this long before notAfterUtc.</summary>
    public static readonly TimeSpan EndingSoonWindow = TimeSpan.FromDays(7);

    public static LeaseDecision Evaluate(
        string? bundleLicenseId,
        string? bundleClientName,
        bool leaseRequired,
        IReadOnlyList<LeaseReadResult> leases,
        IReadOnlyList<LicenceRevocation> storeRecords,
        DateTime effectiveNowUtc)
    {
        leases ??= Array.Empty<LeaseReadResult>();
        storeRecords ??= Array.Empty<LicenceRevocation>();
        var hasId = !string.IsNullOrWhiteSpace(bundleLicenseId);
        var valid = leases.Where(l => l.Lease is not null).Select(l => l.Lease!).ToList();

        // INV-L2, C-6: a revocation reaches the licence id AND the customer, leased or legacy.
        var decider = hasId ? Decider(valid, bundleLicenseId!) : null;
        if (decider is { Status: LeaseStatus.Revoked }
            || storeRecords.Any(r => (hasId && string.Equals(r.LicenseId, bundleLicenseId, StringComparison.Ordinal))
                                  || (!string.IsNullOrWhiteSpace(bundleClientName)
                                      && string.Equals(r.Customer, bundleClientName, StringComparison.Ordinal))))
            return new LeaseDecision(false, LeaseReason.Revoked, leaseRequired, bundleLicenseId);

        if (!leaseRequired) return LeaseDecision.NotRequired(bundleLicenseId);

        if (!hasId) return new LeaseDecision(false, LeaseReason.Invalid, true, bundleLicenseId);   // C-20

        if (decider is null)
        {
            var reason = valid.Count > 0 ? LeaseReason.WrongId
                       : leases.Count > 0 ? LeaseReason.Invalid
                       : LeaseReason.NoLease;
            return new LeaseDecision(false, reason, true, bundleLicenseId);
        }

        var stops = decider.StopsUtc;
        if (effectiveNowUtc >= stops)
            return new LeaseDecision(false, LeaseReason.Expired, true, bundleLicenseId, decider.NotAfterUtc, stops);

        var endingSoon = effectiveNowUtc >= decider.NotAfterUtc - EndingSoonWindow;
        return new LeaseDecision(true, LeaseReason.None, true, bundleLicenseId, decider.NotAfterUtc, stops, endingSoon,
            decider.CoveredInstances, decider.InstallHost);
    }

    /// <summary>The latest-issued valid lease for <paramref name="licenseId"/> (ordinal); a tie goes to revoked.</summary>
    internal static LeaseFile? Decider(IEnumerable<LeaseFile> valid, string licenseId) =>
        valid.Where(l => string.Equals(l.LicenseId, licenseId, StringComparison.Ordinal))
             .OrderByDescending(l => l.IssuedUtc)
             .ThenByDescending(l => l.Status == LeaseStatus.Revoked)
             .FirstOrDefault();

    /// <summary>
    /// INV-L2: the store's revocation records after seeing <paramref name="leases"/>. For each licence id whose deciding
    /// lease is revoked, the record is added (or moved to the later revocation). Then every record that a LATER-issued
    /// active lease for the same id or the same customer post-dates is cleared: that is how a mistaken revocation is
    /// undone. An older active lease never clears a newer revocation.
    /// </summary>
    public static IReadOnlyList<LicenceRevocation> UpdateRevocations(
        IReadOnlyList<LicenceRevocation> current, IReadOnlyList<LeaseReadResult> leases)
    {
        var list = (current ?? Array.Empty<LicenceRevocation>()).ToList();
        var valid = (leases ?? Array.Empty<LeaseReadResult>()).Where(l => l.Lease is not null).Select(l => l.Lease!).ToList();

        foreach (var id in valid.Select(l => l.LicenseId).Distinct(StringComparer.Ordinal))
        {
            var decider = Decider(valid, id)!;
            if (decider.Status != LeaseStatus.Revoked) continue;
            var existing = list.FirstOrDefault(r => string.Equals(r.LicenseId, id, StringComparison.Ordinal));
            if (existing is not null && existing.RevokedIssuedUtc >= decider.IssuedUtc) continue;
            if (existing is not null) list.Remove(existing);
            list.Add(new LicenceRevocation(id, decider.Customer, decider.IssuedUtc));
        }

        foreach (var active in valid.Where(l => l.Status == LeaseStatus.Active))
            list.RemoveAll(r => (string.Equals(r.LicenseId, active.LicenseId, StringComparison.Ordinal)
                                 || string.Equals(r.Customer, active.Customer, StringComparison.Ordinal))
                                && active.IssuedUtc > r.RevokedIssuedUtc);

        return list;
    }
}
