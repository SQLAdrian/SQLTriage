/* In the name of God, the Merciful, the Compassionate */

#nullable enable

namespace SQLTriage.Data.Services.Licensing;

/// <summary>
/// What the build and the licence say about a CONSULTANT-ONLY surface (lane consultant-tier,
/// 2026-10-19). Order is the order <see cref="ConsultantTierGate.Decide"/> tests them in: the
/// compile-time half first, then <see cref="FullTierGate"/>'s own states unchanged, then the claim.
/// </summary>
public enum ConsultantTierState
{
    /// <summary>This binary is not a full-PRIVATE build (<see cref="BuildModules.Consultant"/> is
    /// false). Community, client and plain full builds always land here, whatever the bundle says.</summary>
    NotThisBuild,

    /// <summary>No bundle is unlocked (<see cref="FullTierState.NoLicenceUnlocked"/>).</summary>
    NoLicenceUnlocked,

    /// <summary>The unlocked bundle is Free tier (<see cref="FullTierState.FreeTier"/>). A Free bundle
    /// carrying the claim lands here too: the free key is public, so the claim means nothing there.</summary>
    FreeTier,

    /// <summary>Full tier but a time-boxed demo mint (<see cref="FullTierState.DemoLicence"/>). A demo
    /// is never Consultant, whatever the claim says (the signer refuses to mint both).</summary>
    DemoLicence,

    /// <summary>A Full customer licence whose signed bundle does not carry the Consultant claim.</summary>
    ClaimAbsent,

    /// <summary>Full-private build AND a Full, non-demo, unlocked bundle that carries the signed claim.</summary>
    Available,
}

/// <summary>
/// The ONE place SQLTriage decides "is this the Consultant licence level?". Same static shape as
/// <see cref="FullTierGate"/>, which it composes rather than re-implements.
///
/// <para><b>INVARIANT I3 (dark unless BOTH gates hold):</b> the compile-time const
/// <see cref="BuildModules.Consultant"/> (set only by -p:SQLTriagePrivate=true outside community) AND
/// the run-time signed claim <see cref="BundleFeatures.ConsultantClaim"/>, on top of
/// <see cref="FullTierGate"/>'s own conditions (unlocked, Full, not a demo). There is no
/// <c>||</c> with any runtime flag: DevBridge, settings and environment variables are NOT consulted
/// (the <c>FeatureRegistrar</c> "DevBridgeActive || claim" shape is the precedent NOT to copy).</para>
///
/// <para><b>INVARIANT I4 (one shared gate decides):</b> <see cref="Decide"/> is the only product code
/// that reads <see cref="BundleFeatures.ConsultantClaim"/>, and <see cref="Evaluate"/> is the only
/// product caller of <see cref="Decide"/>. Every Consultant surface asks <see cref="IsAvailable"/> or
/// <see cref="Evaluate"/>. Census (product IL, structural): ConsultantClaimReaderCensusTests.</para>
///
/// <para><b>INVARIANT I1:</b> the claim comes only from the signed, GCM-authenticated manifest via
/// <see cref="BundleAccessor.Features"/>. There is deliberately NO settable test hook on this type:
/// tests reach every state through <see cref="Decide"/>'s <c>compiledIn</c> parameter.</para>
/// </summary>
public static class ConsultantTierGate
{
    /// <summary>The measured state for THIS binary. Fail-closed on a null accessor.</summary>
    public static ConsultantTierState Evaluate(IBundleAccessor? bundle) =>
        Decide(BuildModules.Consultant, bundle);

    /// <summary>True only for <see cref="ConsultantTierState.Available"/>.</summary>
    public static bool IsAvailable(IBundleAccessor? bundle) =>
        Evaluate(bundle) == ConsultantTierState.Available;

    /// <summary>
    /// The ONE decision core. <paramref name="compiledIn"/> is <see cref="BuildModules.Consultant"/> in
    /// product code (passed only by <see cref="Evaluate"/>); tests pass both values so every state is
    /// reachable on every profile. Internal so no product caller outside this assembly can feed it a
    /// literal <c>true</c>; the census pins the only in-assembly caller.
    /// </summary>
    internal static ConsultantTierState Decide(bool compiledIn, IBundleAccessor? bundle)
    {
        if (!compiledIn) return ConsultantTierState.NotThisBuild;

        switch (FullTierGate.Evaluate(bundle))
        {
            case FullTierState.NoLicenceUnlocked: return ConsultantTierState.NoLicenceUnlocked;
            case FullTierState.FreeTier: return ConsultantTierState.FreeTier;
            case FullTierState.DemoLicence: return ConsultantTierState.DemoLicence;
            case FullTierState.Available: break;
            default: return ConsultantTierState.NoLicenceUnlocked; // an unknown future state fails closed
        }

        return bundle!.Features.ConsultantClaim
            ? ConsultantTierState.Available
            : ConsultantTierState.ClaimAbsent;
    }
}
