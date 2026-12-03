/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Globalization;

namespace SQLTriage.Data.Services.Licensing;

/// <summary>
/// INV-L8 (lane licence-leases-and-revocation): EVERY client-visible lease, revocation and licence-clock sentence lives
/// HERE and nowhere else. LicenseService's Fail text and lease notice, the activation card's notices and bundle-file
/// labels, and the alert engine's three licence notice titles read these members; no other file writes a lease
/// sentence. Guard: LeaseWordingTests (each state's text, the UK/NZ spelling, and that the revoked text is used ONLY
/// when the saved licence key is removed: a revocation, or a leased licence past its grace).
///
/// <para>Wording status: Revoked is Adrian's text (UK/NZ spelling ruled 2026-10-21, ruling 2026-10-21-1915); since
/// for BOTH a revocation and a lapse past grace, and the separate "Lapsed" sentence is retired. EndingSoon is the
/// 1919 text. ClockBehind is the brief's draft (Q6). NoLease, WrongLicence, Invalid and LicenceIncomplete are
/// brief v3 (T-7d warning, hold start = Full off, key removed).</para>
/// </summary>
public static class LeaseWording
{
    /// <summary>Dates are shown as yyyy-MM-dd (UTC), the format the expired-licence sentence already uses.</summary>
    public static string Day(DateTime utc) => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>From <see cref="LeaseGate.EndingSoonWindow"/> before notAfterUtc until the stop date (notAfterUtc plus
    /// the signed grace), while Full still works and the key is still saved.</summary>
    public static string EndingSoon(DateTime endsUtc, DateTime stopsUtc) =>
        $"Your SQLTriage licence lease ends on {Day(endsUtc)}. Ask SQLDBA for a renewed lease file and place it beside "
        + $"SQLTriage.exe. Without it, on {Day(stopsUtc)} SQLTriage returns to Community mode and removes the saved "
        + "licence key from this PC.";

    /// <summary>Adrian's text, verbatim. Shown ONLY when the saved licence key IS removed: a revocation (at once), or a
    /// leased licence whose 24 h wipe hold ran out (ruling 2026-10-21-1919, -1931-*).</summary>
    public const string Revoked =
        "Your SQLTriage licence has expired, or SQLDBA has withdrawn this SQLTriage licence. SQLTriage is running in "
        + "Community mode, and the saved licence key has been removed from this PC. Contact SQLDBA if you think this is "
        + "a mistake.";

    /// <summary>Shown during the 24 h wipe hold (ruling 2026-10-21-1931) when the check that started it, or any
    /// check during it, saw the wall clock leap ahead of SQLTriage's running time by more than an hour.</summary>
    public const string ClockJumpHold =
        "This PC's clock seems to have leapt forward by some mystical means, past the end of your SQLTriage licence "
        + "lease. SQLTriage is running in Community mode. If the time is wrong, ask SQLDBA for a reset lease file and "
        + "place it beside SQLTriage.exe within 24 hours, or the saved licence key will be removed from this PC.";

    /// <summary>Shown during the 24 h wipe hold after a leased licence reached its stop time, with no clock leap seen.</summary>
    public const string LapseHold =
        "Your SQLTriage licence lease has ended. SQLTriage is running in Community mode. Place a renewed lease file "
        + "beside SQLTriage.exe within 24 hours, or the saved licence key will be removed from this PC.";

    /// <summary>The PC clock is more than the allowed 48 hours behind the licence clock's high-water mark.</summary>
    public static string ClockBehind(DateTime highWaterUtc) =>
        $"This PC's clock is earlier than the last time SQLTriage saw ({Day(highWaterUtc)}). SQLTriage judges the "
        + "licence by that date until the clock is corrected.";

    public const string NoLease =
        "Your SQLTriage licence needs a lease file, and none was found beside SQLTriage.exe. SQLTriage is running in "
        + "Community mode. Place the lease file from SQLDBA beside SQLTriage.exe to restore Full features.";

    public const string WrongLicence =
        "The lease files beside SQLTriage.exe are for a different SQLTriage licence. SQLTriage is running in Community "
        + "mode. Ask SQLDBA for the lease file for this licence.";

    /// <summary>Approved by Adrian 2026-10-21 (ruling 2026-10-21-2241). A lease file beside the exe failed to read or verify. ONLY that: a licence
    /// that names no id, and the SafeReplace chokepoint's refusal, are <see cref="LicenceIncomplete"/>.</summary>
    public const string Invalid =
        "A lease file beside SQLTriage.exe could not be read or did not check out, so it was not used. SQLTriage is "
        + "running in Community mode. Ask SQLDBA for a fresh lease file.";

    /// <summary>Approved by Adrian 2026-10-21 (ruling 2026-10-21-2241). A lease-required licence that names no licence id (C-20), and a Full bundle
    /// the SafeReplace chokepoint refused for want of a lease verdict that covers it. The licence itself is the defect,
    /// so no lease file can fix it.</summary>
    public const string LicenceIncomplete =
        "This SQLTriage licence is missing information SQLTriage needs. SQLTriage is running in Community mode. Contact "
        + "SQLDBA for a replacement licence.";

    /// <summary>Approved by Adrian 2026-12-02 (text T1): client-visible wording. The Community build ignores every Full licence
    /// (FullUnlockFailureReason.CommunityIgnoresFull, and key-file pickup in that build).</summary>
    public const string CommunityIgnoresFull =
        "This is the free Community edition of SQLTriage. It does not use a Full licence, so it runs as the free "
        + "edition. Your licence works with the Full edition of SQLTriage from SQLDBA.";

    /// <summary>The activation card's label for a bundle file that opened and has no current lease for its id.</summary>
    public const string BundleNoLease = "opened, no current lease for it, not used";

    /// <summary>The activation card's label for a bundle file that opened and whose licence is revoked.</summary>
    public const string BundleWithdrawn = "opened, its licence is withdrawn, not used";

    /// <summary>The alert title for the T-7d warning (LicenceNoticePhase.EndingSoon, "warning").</summary>
    public const string AlertTitleEnding = "SQLTriage licence lease ending";

    /// <summary>The alert title for the hold start, which is the instant Full goes off for a lapse
    /// (LicenceNoticePhase.HoldStarted, "critical", LapseHold or ClockJumpHold).</summary>
    public const string AlertTitleHold = "SQLTriage licence stopped: key removal pending";

    /// <summary>The alert title for the key removal (LicenceNoticePhase.Stopped, "critical", Revoked): at the wipe of a
    /// lapse, and for a revocation, where Full off and the key removal coincide and no hold notice is sent.</summary>
    public const string AlertTitleKeyRemoved = "SQLTriage licence key removed";

    /// <summary>The card's status line for a lease-required licence.</summary>
    public static string LeaseEnds(DateTime endsUtc) => $"Lease ends {Day(endsUtc)}.";
}
