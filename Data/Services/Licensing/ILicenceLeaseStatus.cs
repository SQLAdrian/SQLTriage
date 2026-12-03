/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;

namespace SQLTriage.Data.Services.Licensing;

/// <summary>
/// The leased licence's state after the last unlock pass, for the alert engine's licence notices. Never key material.
/// <see cref="HoldStartedUtc"/> is set while the 24 h wipe hold runs (and after it ran out); <see cref="KeyRemoved"/>
/// means the lease path removed the saved licence key (a revocation, or a hold that ran out); then
/// <see cref="KeyRemovedUtc"/> is the store's wipe record time (INV-L12), the key the key-removed notice is claimed by,
/// so the snapshot made at the wipe and the one rebuilt from the record after a restart claim the SAME notice.
/// </summary>
public sealed record LicenceLeaseSnapshot(
    string LicenseId,
    DateTime NotAfterUtc,
    DateTime StopsUtc,
    DateTime? HoldStartedUtc,
    bool JumpSeen,
    bool KeyRemoved,
    DateTime? KeyRemovedUtc = null)
{
    /// <summary>INV-L12: the key-removed snapshot, built from the store's wipe record and from nothing else.</summary>
    public static LicenceLeaseSnapshot FromWipe(string licenseId, LicenceWipeRecord wiped) =>
        new(licenseId, wiped.AtUtc, wiped.AtUtc, null, false, true, wiped.AtUtc);
}

/// <summary>
/// INV (lane licence-leases-and-revocation, stage 2 C): what AlertEvaluationService.NotifyLicence reads. LicenseService
/// implements it (registered in ServiceCollectionExtensions); the engine takes it as an OPTIONAL constructor parameter
/// and does nothing when it is null. Each of the three transitions (ending soon, stopped, wipe hold started) is sent
/// once, across restarts, because <see cref="TryClaimNotice"/> persists a sent marker in LicenceClockStore first.
/// Guard: LicenceNoticeTests.
/// </summary>
public interface ILicenceLeaseStatus
{
    /// <summary>The current leased licence's state, or null when no leased licence was judged.</summary>
    LicenceLeaseSnapshot? Current { get; }

    /// <summary>The licence clock's effective now (INV-L4): the instant every licence decision uses.</summary>
    DateTime EffectiveNowUtc { get; }

    /// <summary>True only the FIRST time (licence id, phase, key) is claimed; the marker is written before it returns.</summary>
    bool TryClaimNotice(string licenseId, LicenceNoticePhase phase, DateTime keyUtc);

    /// <summary>
    /// M3 stage 3a (lane bundle-licence-seats): the signed covered-instance list of the DECIDING lease of the Full bundle
    /// in force (LeaseDecision.CoveredInstances), or null when no v2 lease grants the bundle in force (a v1 lease, a bundle
    /// with no lease requirement, Free). NOTHING reads it to decide in stage 3a (R3); stage 2 enforces it in the seat rule.
    /// Default null so a test double that does not care stays unchanged. Guard: LeaseFileReaderV2Tests
    /// (A_v2_lease_publishes_its_covered_list_through_the_lease_status).
    /// </summary>
    IReadOnlyList<LeaseCoveredInstance>? CoveredInstances => null;
}
