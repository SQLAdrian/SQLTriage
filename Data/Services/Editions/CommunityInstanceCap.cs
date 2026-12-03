/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using SQLTriage.Data.Services.Licensing;

namespace SQLTriage.Data.Services.Editions;

/// <summary>
/// <para>INVARIANT (A7): in any build with no customer licence (no bundle, or the Free bundle), no code path refuses, hides
/// or degrades an audit, Full Diagnostics, MS Assessment, a results view, the work view (alerts, dashboards) or an upload
/// for instance count or recency. Free is UNLIMITED here, at the producer, so every seat reader follows: SeatRegister reads
/// <see cref="EffectiveSeats"/> as null (unlimited) and admits, shows and works on every instance. A paid licence keeps its
/// signed InstanceSeats exactly as before. Guard: FreeEditionUnlimitedTests.</para>
/// </summary>
public static class CommunityInstanceCap
{
    /// <summary>True while no paid licence is in force: licence state FreeTier or NoLicenceUnlocked, in either build. It
    /// limits nothing (A7); it only means "the bundle's seat number does not apply".</summary>
    public static bool IsCodeOwned(IBundleAccessor? b) =>
        FullTierGate.Evaluate(b) is FullTierState.FreeTier or FullTierState.NoLicenceUnlocked;

    /// <summary>null = unlimited. Free (code-owned) is unlimited (A7); a paid licence reads its signed InstanceSeats.</summary>
    public static int? EffectiveSeats(IBundleAccessor b) => IsCodeOwned(b) ? null : b.Features.InstanceSeats;
}
