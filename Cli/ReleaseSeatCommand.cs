/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Services.Licensing;

namespace SQLTriage.Cli;

/// <summary>
/// `--audit --release-seat <name>` (V3-06): frees the seat held under a name, so a headless install can move its
/// one audited instance. The release is one decision in the register's store transaction (INV-U5a-13), so a running
/// service or desktop sees it at its next decision. Exit 0 = freed, or nothing was held; 3 = the name, or another
/// name for the same instance, is on Manage Servers (FC-03), the Manage Servers list could not be read (G1-02), a Full licence file is installed that this account cannot read (V-02), the instance seats are locked (AC-04), or the register
/// failed or stayed busy. Guard: CliReleaseSeatTests.
/// </summary>
internal static class ReleaseSeatCommand
{
    /// key for this Windows account (NoSavedLicense or SavedKeyUnreadable) while the install folder holds a Full licence
    /// file (both branches publish the folder's *.aesgcm files as LastBundleScan, LicenseService.ScanNotTried). A
    /// deterrent, not a boundary: renaming the file turns it off. Guard: CliReleaseSeatTests.Free_process_refuses_a_paid_store.
    internal static bool FullLicenceUnreadable(LicenseService licence) =>
        licence.LastFullFailure?.Reason is FullUnlockFailureReason.NoSavedLicense or FullUnlockFailureReason.SavedKeyUnreadable
        && licence.LastBundleScan.Count > 0;

    /// The CLI's entry (INV-U5a-15): reads the Manage Servers list itself and refuses when the file exists and did not
    /// load (G1-02), so an unreadable list is never read as "nothing is listed". Writes nothing on that refusal
    /// (INV-U5a-14).
    /// It also refuses, writing nothing, when the edition is free and a Full licence file is installed that this account cannot read (V-02 (a)).
    /// Guards: CliReleaseSeatTests.Unreadable_connections_file_refuses,
    /// CliReleaseSeatTests.Cli_entry_refuses_a_listed_name, EditionWiringTests.Cli_release_seat_reads_the_manage_servers_list,
    /// CliReleaseSeatTests.Free_process_refuses_a_paid_store.
    /// Row 7 (lane bundle-community-public-download A7, builder's ruling): the free edition holds no instance seats (it is
    /// unlimited, CommunityInstanceCap.EffectiveSeats), so in a free process the verb releases nothing, writes nothing and
    /// says so (exit 0); the V-02 refusal above it still protects a paid store this account cannot read.
    /// <paramref name="freeEdition"/> is CommunityInstanceCap.IsCodeOwned for this process's bundle.
    internal static int Run(ISeatRegister seats, ServerConnectionManager connections, bool fullLicenceUnreadable, bool freeEdition, string name, TextWriter @out, TextWriter err)
    {
        if (connections.IsStoreDamaged)
        {
            err.WriteLine($"ERROR: --release-seat: {name} was not released. The Manage Servers list (server-connections.json) exists and could not be read. Make it readable or restore it, then run --release-seat again.");
            return 3;
        }
        if (fullLicenceUnreadable && freeEdition)
        {
            err.WriteLine($"ERROR: --release-seat: {name} was not released. This install holds a Full Audit licence file, and this Windows account has no readable licence key. Run --release-seat under the Windows account that activated the licence, or activate the licence on this account first.");
            return 3;
        }
        if (freeEdition)
        {
            // TEXT T3, approved by Adrian 2026-12-03
            @out.WriteLine($"--release-seat: nothing was released. The free edition holds no instance seats, so {name} needs none.");
            return 0;
        }
        return Run(seats, connections.ConfiguredServerStrings(), name, @out, err);
    }

    internal static int Run(ISeatRegister seats, IReadOnlyCollection<string> configured, string name, TextWriter @out, TextWriter err)
    {
        if (configured.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            err.WriteLine($"ERROR: --release-seat: {name} is on the Manage Servers page. Remove it there to free its seat.");
            return 3;
        }
        SeatDecision d;
        try
        {
            d = seats.ReleaseInstance(name, configured, honourLock: true);
        }
        catch (Exception ex)
        {
            // A busy or faulted register (INV-U5a-13): nothing was released.
            err.WriteLine($"ERROR: --release-seat: {InstanceFingerprintProbe.FirstLine(ex.Message)}");
            return 3;
        }
        if (!d.Allowed)
        {
            err.WriteLine($"ERROR: --release-seat: {d.Reason}");   // the lock (AC-04)
            return 3;
        }
        if (d.Reason == SeatRegister.NothingHeld && d.KeptBy is { } listed)
        {
            err.WriteLine($"ERROR: --release-seat: {name} is the same instance as {listed} on the Manage Servers page. Remove {listed} there to free its seat.");
            return 3;
        }
        // One line, computed from the post-release state d.Promoted carries (AC-03). "No seat was held" is true when the
        // name reached only OverAllocated rows, which are released and freed no seat (AC-12 (2)).
        @out.WriteLine(
            d.Reason == SeatRegister.NothingHeld ? $"No seat was held under {name}."
            : d.Promoted.Count == 1 ? $"Seat released: {name}. {d.Promoted[0]} now holds the seat; it was audited earlier on this install."
            : d.Promoted.Count > 1 ? $"Seat released: {name}. {string.Join(", ", d.Promoted)} now hold the freed seats; they were audited earlier on this install."
            : $"Seat released: {name}. The next instance you audit takes the seat.");
        return 0;
    }
}
