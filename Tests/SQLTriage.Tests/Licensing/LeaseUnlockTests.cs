/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-L1 / INV-L2 / INV-L6 through LicenseService.Initialize with fixture bundles and leases (lane
/// licence-leases-and-revocation). The 24 h wipe hold of a lapse is LeaseWipeHoldTests.
/// </summary>
public sealed class LeaseUnlockTests : IDisposable
{
    private readonly LeaseHarness _h = new();
    private static readonly DateTime T0 = LeaseHarness.T0;
    public void Dispose() => _h.Dispose();

    private void ActiveLease(string file = "a.lease", DateTime? issued = null, DateTime? notAfter = null) =>
        _h.Lease(file, "active", issued ?? T0.AddDays(-30), notAfter ?? T0.AddDays(150));

    [Fact]
    public void Legacy_bundle_is_unchanged()
    {
        _h.Bundle(leaseRequired: null);
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.True(LeaseHarness.IsFull(acc));
        Assert.False(svc.LeaseState.Required);
        Assert.Null(svc.LastFullFailure);
    }

    [Fact]
    public void Lease_required_with_no_lease_is_Community_and_the_key_kept()
    {
        _h.Bundle();
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(FullUnlockFailureReason.LeaseMissing, svc.LastFullFailure!.Reason);
        Assert.Equal(LeaseWording.NoLease, svc.LastFullFailure.Message);
        Assert.Equal(BundleFileState.LeaseRefused, svc.LastBundleScan.Single().State);
        Assert.True(_h.KeySaved);
    }

    [Fact]
    public void Lease_required_with_an_active_lease_is_Full()
    {
        _h.Bundle();
        ActiveLease();
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.True(LeaseHarness.IsFull(acc));
        Assert.True(svc.LeaseState.Required);
        Assert.Equal(T0.AddDays(150), svc.LeaseState.EndsUtc);
        Assert.Null(svc.LeaseState.Notice);
        Assert.True(acc.Features.LeaseRequired);
    }

    [Fact]
    public void Revoked_lease_is_Community_and_the_saved_licence_is_gone_at_once()
    {
        _h.Bundle();
        ActiveLease();
        _h.Lease("b-revoked.lease", "revoked", T0.AddDays(-1), T0.AddDays(150));
        _h.SaveKey();
        var (svc, acc, log) = _h.Boot();
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(FullUnlockFailureReason.LeaseRevoked, svc.LastFullFailure!.Reason);
        Assert.Equal(LeaseWording.Revoked, svc.LastFullFailure.Message);
        Assert.False(_h.KeySaved);
        Assert.Contains(log.All, l => l.Text.Contains("saved licence key removed (revoked lease " + LeaseHarness.Id));
        Assert.Equal(BundleFileState.Revoked, svc.LastBundleScan.Single().State);
    }

    [Fact]
    public void Revoked_customer_blocks_a_legacy_bundle_of_the_same_customer()
    {
        var leased = _h.Bundle();
        var revoked = _h.Lease("r.lease", "revoked", T0.AddDays(-1), T0.AddDays(150));
        _h.SaveKey();
        _h.Boot();
        Assert.False(_h.KeySaved);

        // The client goes back to an older legacy bundle and re-enters its key phrase: still no Full.
        File.Delete(leased);
        File.Delete(revoked);
        _h.Bundle(licenseId: LeaseHarness.OtherId, leaseRequired: null, fileName: "legacy.aesgcm");
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(FullUnlockFailureReason.LeaseRevoked, svc.LastFullFailure!.Reason);
        // Row 14 (fix brief v3): a customer-wide revocation wipes the LEGACY key too.
        Assert.False(_h.KeySaved);
    }

    [Fact]
    public void A_later_active_lease_clears_a_revocation()
    {
        _h.Bundle();
        ActiveLease();
        var revoked = _h.Lease("r.lease", "revoked", T0.AddDays(-1), T0.AddDays(150));
        _h.SaveKey();
        _h.Boot();
        Assert.False(_h.KeySaved);

        _h.Lease("z-renewed.lease", "active", T0, T0.AddDays(180));
        _h.SaveKey();   // the key was wiped, so the client re-enters the phrase
        var (svc, acc, _) = _h.Boot();
        Assert.True(LeaseHarness.IsFull(acc), svc.LastFullFailure?.Message);
        Assert.True(File.Exists(revoked));
    }

    [Fact]
    public void A_lease_for_another_licence_is_ignored()
    {
        _h.Bundle();
        _h.Lease("other.lease", "active", T0.AddDays(-1), T0.AddDays(100), licenseId: LeaseHarness.OtherId, customer: "OTHER");
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(LeaseWording.WrongLicence, svc.LastFullFailure!.Message);
        Assert.True(_h.KeySaved);

        // And another licence's REVOCATION does not touch this one.
        ActiveLease();
        _h.Lease("other-r.lease", "revoked", T0, T0.AddDays(100), licenseId: LeaseHarness.OtherId, customer: "OTHER");
        Assert.True(LeaseHarness.IsFull(_h.Boot().Acc));
        Assert.True(_h.KeySaved);
    }

    [Fact]
    public void Inside_grace_is_Full_with_the_ending_soon_notice_and_the_key_kept()
    {
        _h.Bundle();
        ActiveLease(notAfter: T0.AddDays(-2));   // grace 168 h: stops T0 + 5 d
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.True(LeaseHarness.IsFull(acc));
        Assert.Equal(LeaseWording.EndingSoon(T0.AddDays(-2), T0.AddDays(5)), svc.LeaseState.Notice);
        Assert.True(_h.KeySaved);
    }

    [Fact]
    public void Legacy_licence_expiry_lapse_never_wipes()
    {
        _h.Bundle(leaseRequired: null, expiryUtc: BundleFixtureFactory.Iso(T0.AddDays(-1)));
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(FullUnlockFailureReason.Expired, svc.LastFullFailure!.Reason);
        Assert.True(_h.KeySaved);
    }

    [Fact]
    public void A_new_lease_and_RecheckLeaseNow_is_Full_again()
    {
        _h.Bundle();
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.False(LeaseHarness.IsFull(acc));
        ActiveLease();
        Assert.True(svc.RecheckLeaseNow());
        Assert.True(LeaseHarness.IsFull(acc));
    }

    // ── Stage 2 A: the lease cache (INV-L10) ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_deleted_lease_file_keeps_Full_through_the_cache_until_its_stop_then_the_hold_and_the_wipe()
    {
        _h.Bundle();
        var lease = _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(10), graceHours: 0);
        _h.SaveKey();
        Assert.True(LeaseHarness.IsFull(_h.Boot().Acc));

        File.Delete(lease);
        var (svc, acc, _) = _h.Boot();   // a restart with the lease file gone
        Assert.True(LeaseHarness.IsFull(acc), svc.LastFullFailure?.Message);
        Assert.Equal(T0.AddDays(10), svc.LeaseState.EndsUtc);

        _h.Time.Advance(TimeSpan.FromDays(10) + TimeSpan.FromHours(1));   // past the cached lease's stop time
        Assert.True(svc.RecheckLeaseNow());
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.True(svc.LeaseState.HoldActive);
        Assert.Equal(LeaseWording.LapseHold, svc.LastFullFailure!.Message);
        Assert.True(_h.KeySaved);

        _h.Time.Advance(TimeSpan.FromHours(24));
        Assert.True(svc.RecheckLeaseNow());
        Assert.False(_h.KeySaved);
        Assert.Equal(LeaseWording.Revoked, svc.LastFullFailure!.Message);
    }

    [Fact]
    public void Deleting_a_newer_active_lease_file_does_not_let_an_older_revoked_file_decide()
    {
        _h.Bundle();
        _h.Lease("r.lease", "revoked", T0.AddDays(-10), T0.AddDays(150));
        var renewed = _h.Lease("z.lease", "active", T0.AddDays(-1), T0.AddDays(180));
        _h.SaveKey();
        Assert.True(LeaseHarness.IsFull(_h.Boot().Acc));

        File.Delete(renewed);
        var (svc, acc, _) = _h.Boot();
        Assert.True(LeaseHarness.IsFull(acc), svc.LastFullFailure?.Message);
        Assert.True(_h.KeySaved);
        Assert.Equal(T0.AddDays(180), svc.LeaseState.EndsUtc);
        // And again: the older revoked file on disk never displaces the newer cached lease.
        Assert.True(LeaseHarness.IsFull(_h.Boot().Acc));
        Assert.True(_h.KeySaved);
    }

    [Fact]
    public void A_tampered_cache_entry_is_ignored_and_logged()
    {
        _h.Bundle();
        var lease = _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(150));
        _h.SaveKey();
        Assert.True(LeaseHarness.IsFull(_h.Boot().Acc));

        // The test seam: the store's own Load/Save, with one byte of the cached envelope flipped.
        var store = new LicenceClockStore(_h.SettingsDir);
        var state = store.Load();
        var entry = Assert.Single(state.Cached!);
        Assert.Equal(LeaseHarness.Id, entry.LicenseId);
        var bytes = (byte[])entry.Envelope.Clone();
        bytes[bytes.Length / 2] ^= 0x01;
        Assert.True(store.Save(state with { Cached = new[] { entry with { Envelope = bytes } } }, resetApplied: false));

        File.Delete(lease);
        var (svc, acc, log) = _h.Boot();
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(FullUnlockFailureReason.LeaseMissing, svc.LastFullFailure!.Reason);
        Assert.Contains(log.All, l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                                      && l.Text.Contains("The cached lease for licence " + LeaseHarness.Id + " did not check out"));
        Assert.Empty(store.Load().Cached ?? Array.Empty<CachedLease>());   // dropped on that check's write
        Assert.True(_h.KeySaved);
    }

    // ── Stage 2 B: a revocation retires older lease files ───────────────────────────────────────────────────────

    [Fact]
    public void Revocation_renames_older_active_files()
    {
        _h.Bundle();
        var older = _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(150));
        var sameCustomer = _h.Lease("c.lease", "active", T0.AddDays(-20), T0.AddDays(150), licenseId: LeaseHarness.OtherId);
        var newerSameCustomer = _h.Lease("n.lease", "active", T0, T0.AddDays(180), licenseId: LeaseHarness.OtherId);
        var other = _h.Lease("o.lease", "active", T0.AddDays(-20), T0.AddDays(150),
            licenseId: "33333333-aaaa-bbbb-cccc-000000000003", customer: "OTHER");
        var revoked = _h.Lease("r.lease", "revoked", T0.AddDays(-1), T0.AddDays(150));
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.False(LeaseHarness.IsFull(acc));

        Assert.False(File.Exists(older));
        Assert.True(File.Exists(older + ".revoked"));
        Assert.False(File.Exists(sameCustomer));
        Assert.True(File.Exists(sameCustomer + ".revoked"));
        Assert.True(File.Exists(newerSameCustomer));   // issued after the revocation: untouched
        Assert.True(File.Exists(other));               // another id AND another customer: untouched
        Assert.True(File.Exists(revoked));             // the revocation itself stays
        Assert.Equal(new[] { "n.lease", "o.lease", "r.lease" },
            Directory.GetFiles(_h.InstallDir, "*.lease").Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void A_rename_that_fails_is_a_warning_never_a_crash()
    {
        _h.Bundle();
        var older = _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(150));
        Directory.CreateDirectory(older + ".revoked");   // the rename target is a folder, so the move fails
        _h.Lease("r.lease", "revoked", T0.AddDays(-1), T0.AddDays(150));
        _h.SaveKey();
        var (svc, acc, log) = _h.Boot();
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(FullUnlockFailureReason.LeaseRevoked, svc.LastFullFailure!.Reason);
        Assert.True(File.Exists(older));
        Assert.Contains(log.All, l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                                      && l.Text.Contains("Renaming the revoked-out lease file a.lease failed"));
    }

    /// <summary>SafeReplace returns the refusal since lane bundle-community-public-download A3: accepted is None.</summary>
    private static bool Accepted(object? refusal) => (SafeReplaceRefusal)refusal! == SafeReplaceRefusal.None;

    [Fact]
    public void SafeReplace_with_no_decision_stays_Free()
    {
        var (svc, acc, _) = _h.Make();
        var safeReplace = typeof(LicenseService).GetMethod("SafeReplace", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var leased = VerifiedBundle.ForTests(BundleFixtureFactory.MakeFullManifest(licenseId: LeaseHarness.Id, leaseRequired: true), Tier.Full);
        Assert.False(Accepted(safeReplace.Invoke(svc, new object?[] { leased, null })));
        Assert.False(LeaseHarness.IsFull(acc));
        // A verdict granted for ANOTHER licence id does not cover this bundle.
        Assert.False(Accepted(safeReplace.Invoke(svc, new object?[] { leased,
            new LeaseDecision(true, LeaseReason.None, true, LeaseHarness.OtherId) })));
        Assert.False(LeaseHarness.IsFull(acc));
        // A leaseRequired bundle with a blank id is denied even with a "granted" verdict for blank (C-20).
        var blank = VerifiedBundle.ForTests(BundleFixtureFactory.MakeFullManifest(licenseId: " ", leaseRequired: true), Tier.Full);
        Assert.False(Accepted(safeReplace.Invoke(svc, new object?[] { blank, new LeaseDecision(true, LeaseReason.None, true, " ") })));
        // The verdict for this id does.
        Assert.True(Accepted(safeReplace.Invoke(svc, new object?[] { leased,
            new LeaseDecision(true, LeaseReason.None, true, LeaseHarness.Id) })));
        Assert.True(LeaseHarness.IsFull(acc));
    }

    // ── Fix brief v3: INV-L11 (a correct key before its lease is kept) and INV-L12 (the wipe reason survives) ──────────

    private static string Key => Convert.ToBase64String(BundleFixtureFactory.TestKey);

    private static string WrongKey()
    {
        var k = (byte[])BundleFixtureFactory.TestKey.Clone();
        k[5] ^= 0xFF;
        return Convert.ToBase64String(k);
    }

    private LicenceWipeRecord? WipeRecord() => new LicenceClockStore(_h.SettingsDir).Load().Wiped;

    [Fact]
    public void A_key_activated_before_its_lease_is_kept_and_a_later_lease_gives_Full()
    {
        _h.Bundle();
        var (svc, acc, _) = _h.Make();
        var result = svc.TryActivate(LeaseHarness.Client, Key);
        Assert.False(result.Success);
        Assert.Equal(LeaseWording.NoLease, result.ErrorMessage);
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(FullUnlockFailureReason.LeaseMissing, svc.LastFullFailure!.Reason);
        Assert.Equal(LeaseWording.NoLease, svc.LastFullFailure.Message);
        Assert.True(_h.KeySaved);

        ActiveLease();
        Assert.True(svc.RecheckLeaseNow());
        Assert.True(LeaseHarness.IsFull(acc), svc.LastFullFailure?.Message);
    }

    /// <summary>INV-L11 v2 (fix round 2): the keep-before-lease rule must not overwrite a WORKING licence. A client on Full
    /// types the renewal key (same customer, new key, new licence id) before the renewal's lease arrives. Before the
    /// narrowing, the new key was kept and the client dropped from Full to Community; now the previous licence is restored
    /// exactly as before fix 1 and the new key is not saved.</summary>
    [Fact]
    public void A_renewal_key_typed_before_its_lease_with_a_working_previous_licence_keeps_the_previous_licence_Full_and_does_not_save_the_new_key()
    {
        _h.Bundle();
        ActiveLease();
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.True(LeaseHarness.IsFull(acc), svc.LastFullFailure?.Message);
        var savedBefore = _h.Settings().GetSavedLicense();
        Assert.NotNull(savedBefore.EncryptedKey);

        // The renewal: same customer, a different key, a new licence id, lease required, and no lease for it yet.
        var renewalKey = Convert.FromBase64String(WrongKey());
        BundleFixtureFactory.WriteFullBundle(_h.InstallDir, key: renewalKey, licenseId: LeaseHarness.OtherId,
            leaseRequired: true, createdUtc: "2026-09-01T00:00:00Z", fileName: "renewal.aesgcm");

        var result = svc.TryActivate(LeaseHarness.Client, WrongKey());

        Assert.False(result.Success);
        Assert.True(LeaseHarness.IsFull(acc), result.ErrorMessage);
        Assert.Equal(Tier.Full, result.ResolvedTier);
        Assert.EndsWith(LicenseService.PreviousLicenceKeptMessage, result.ErrorMessage);
        var savedAfter = _h.Settings().GetSavedLicense();
        Assert.Equal(LeaseHarness.Client, savedAfter.ClientName);
        Assert.Equal(savedBefore.EncryptedKey, savedAfter.EncryptedKey);
    }

    [Fact]
    public void A_wrong_key_is_still_rolled_back()
    {
        _h.Bundle();
        var (svc, acc, _) = _h.Make();
        var result = svc.TryActivate(LeaseHarness.Client, WrongKey());
        Assert.False(result.Success);
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(FullUnlockFailureReason.NoBundleDecrypted, svc.LastFullFailure!.Reason);
        Assert.False(_h.KeySaved);
    }

    [Fact]
    public void A_leased_licence_with_no_id_is_LicenceIncomplete_and_its_key_is_not_kept()
    {
        _h.Bundle(licenseId: null);
        var (svc, acc, _) = _h.Make();
        var result = svc.TryActivate(LeaseHarness.Client, Key);
        Assert.False(result.Success);
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(LeaseWording.LicenceIncomplete, svc.LastFullFailure!.Message);
        Assert.False(_h.KeySaved);
    }

    [Fact]
    public void Activating_a_revoked_id_is_refused_and_not_saved()
    {
        _h.Bundle();
        _h.Lease("r.lease", "revoked", T0.AddDays(-1), T0.AddDays(150));
        var (svc, acc, _) = _h.Make();
        var result = svc.TryActivate(LeaseHarness.Client, Key);
        Assert.False(result.Success);
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.False(_h.KeySaved);
        Assert.Equal(FullUnlockFailureReason.LeaseRevoked, svc.LastFullFailure!.Reason);
        Assert.Equal(LeaseWording.Revoked, svc.LeaseState.Notice);
        Assert.Equal(LicenceWipeReason.Revoked, WipeRecord()!.Reason);
    }

    [Fact]
    public void After_a_lapse_wipe_and_a_restart_the_card_notice_is_the_removed_key_sentence()
    {
        _h.Bundle();
        _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(10), graceHours: 0);
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();
        Assert.True(LeaseHarness.IsFull(acc));
        _h.Time.Advance(TimeSpan.FromDays(10) + TimeSpan.FromHours(1));
        Assert.True(svc.RecheckLeaseNow());
        Assert.True(svc.LeaseState.HoldActive);
        _h.Time.Advance(TimeSpan.FromHours(24));
        Assert.True(svc.RecheckLeaseNow());
        Assert.False(_h.KeySaved);

        var (svc2, acc2, _) = _h.Boot();   // a restart: the in-memory state is gone, the store is not
        Assert.False(LeaseHarness.IsFull(acc2));
        Assert.Equal(FullUnlockFailureReason.NoSavedLicense, svc2.LastFullFailure!.Reason);
        Assert.Equal(LeaseWording.Revoked, svc2.LeaseState.Notice);
        Assert.True(svc2.LeaseState.KeyRemoved);
        var rec = WipeRecord()!;
        Assert.Equal((LeaseHarness.Id, LeaseHarness.Client, LicenceWipeReason.Lapsed), (rec.LicenseId, rec.Customer, rec.Reason));

        // A successful activation clears it.
        _h.Lease("z.lease", "active", T0.AddDays(11), T0.AddDays(200));
        Assert.True(svc2.TryActivate(LeaseHarness.Client, Key).Success);
        Assert.Null(WipeRecord());
        Assert.False(svc2.LeaseState.KeyRemoved);
    }

    [Fact]
    public void After_a_revocation_and_a_restart_the_card_notice_is_the_removed_key_sentence()
    {
        _h.Bundle();
        ActiveLease();
        _h.Lease("r.lease", "revoked", T0.AddDays(-1), T0.AddDays(150));
        _h.SaveKey();
        _h.Boot();
        Assert.False(_h.KeySaved);

        var (svc2, acc2, _) = _h.Boot();
        Assert.False(LeaseHarness.IsFull(acc2));
        Assert.Equal(FullUnlockFailureReason.NoSavedLicense, svc2.LastFullFailure!.Reason);
        Assert.Equal(LeaseWording.Revoked, svc2.LeaseState.Notice);
        Assert.True(svc2.LeaseState.KeyRemoved);
        Assert.Equal(LicenceWipeReason.Revoked, WipeRecord()!.Reason);
    }
}
