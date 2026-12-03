/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INVARIANT (Adrian 2026-12-02, lane bundle-community-public-download A3): <b>the Community build ignores any Full
/// licence, fail closed, at ONE shared check</b>: <c>LicenseService.SafeReplace</c>, the one writer of the active bundle,
/// refuses every bundle that is not Free when the build is Community, before it touches the accessor; the free bundle
/// stays active and every reader sees FreeTier. Key-file pickup does not run in that build, so a customer's plaintext key
/// file is never consumed for a licence the build then ignores.
///
/// <para>BEHAVIOUR, one fact per shape row of the brief (section 5). The build is chosen by the
/// <c>LicenseService.CommunityBuildForTests</c> seam, so every row runs on BOTH test axes. A Lease-kind bundle cannot reach
/// SafeReplace (bundles are opened as BundleKind.Full or BundleKind.Free only); the check refuses anything not Free, so
/// it would be refused too. The structural half is CommunityIgnoresFullLicenceCensusTests.</para>
/// </summary>
public sealed class CommunityIgnoresFullLicenceTests : IDisposable
{
    private readonly LeaseHarness _h = new();
    private readonly string _free;

    public CommunityIgnoresFullLicenceTests()
    {
        _free = BundleFixtureFactory.WriteFreeBundle(Path.Combine(_h.InstallDir, "free"));
    }

    public void Dispose() => _h.Dispose();

    private (LicenseService Svc, BundleAccessor Acc, LeaseLog Log) Make(bool community)
    {
        var m = _h.Make();
        m.Svc.CommunityBuildForTests = community;
        return m;
    }

    /// <summary>A licence saved for the harness client with a WRONG key, as KeyFilePickupTests does: pickup's identity gate
    /// acts only for a customer this account already holds a licence for, and without pickup the bundle stays closed.</summary>
    private void SaveWrongKey()
    {
        var other = Enumerable.Range(0, 32).Select(i => (byte)(0xA0 + i)).ToArray();
        var wrapped = System.Security.Cryptography.ProtectedData.Protect(other, Encoding.UTF8.GetBytes("SQLTriage.License.v1"),
            System.Security.Cryptography.DataProtectionScope.CurrentUser);
        _h.Settings().SaveLicense(LeaseHarness.Client, wrapped);
    }

    private byte[]? SavedBlob() => _h.Settings().GetSavedLicense().EncryptedKey;

    /// <summary>A3's stable token (LicenseService.CommunityIgnoresFullLogToken), written out as the literal the meta
    /// preview judge's regex reads (tools/release/preview_judge.py): the token is a contract between two repos, so this
    /// class pins its exact text rather than echoing the constant back.</summary>
    private const string Token = "[Licence] CommunityIgnoresFull";

    /// <summary>The lines that carry the token. Counted by the token, never by the rest of the wording.</summary>
    private static int IgnoredLines(LeaseLog log) =>
        log.All.Count(l => l.Text.Contains(Token, StringComparison.Ordinal));

    /// <summary>Every token line is a warning and names no licence id, customer or path.</summary>
    private void AssertTokenLinesCarryNoLicenceContent(LeaseLog log)
    {
        foreach (var l in log.All.Where(l => l.Text.Contains(Token, StringComparison.Ordinal)))
        {
            Assert.Equal(LogLevel.Warning, l.Level);
            Assert.DoesNotContain(LeaseHarness.Client, l.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(LeaseHarness.Id, l.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_h.InstallDir, l.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\", l.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Community_with_a_Free_bundle_runs_Free_and_logs_nothing_about_Full()
    {
        var (svc, acc, log) = Make(community: true);
        svc.Initialize(_free, KeyFilePickupMode.Disabled);
        Assert.True(acc.IsUnlocked);
        Assert.Equal(Tier.Free, acc.Tier);
        Assert.Equal(FullTierState.FreeTier, FullTierGate.Evaluate(acc));
        Assert.Equal(0, IgnoredLines(log));
    }

    [Fact]
    public void Community_with_a_saved_Full_licence_stays_Free_names_the_reason_and_keeps_the_key()
    {
        if (!OperatingSystem.IsWindows()) return;   // DPAPI
        _h.Bundle(leaseRequired: false);
        _h.SaveKey();

        var (svc, acc, log) = Make(community: true);
        svc.Initialize(_free, KeyFilePickupMode.Disabled);

        Assert.Equal(Tier.Free, acc.Tier);
        Assert.True(acc.IsUnlocked);
        Assert.Equal(FullTierState.FreeTier, FullTierGate.Evaluate(acc));
        Assert.Equal(FullUnlockFailureReason.CommunityIgnoresFull, svc.LastFullFailure?.Reason);
        Assert.Equal(LeaseWording.CommunityIgnoresFull, svc.LastFullFailure?.Message);
        Assert.DoesNotContain(svc.LastBundleScan, b => b.State is BundleFileState.LeaseRefused or BundleFileState.InUse);
        Assert.Null(svc.LastUnlockedBundlePath);
        Assert.True(_h.KeySaved, "the stored key must not be deleted: the Community build ignores the licence, it does not revoke it");
        Assert.Equal(1, IgnoredLines(log));
        Assert.DoesNotContain(log.All, l => l.Text.Contains(LeaseHarness.Client, StringComparison.Ordinal) && l.Text.Contains("ignored", StringComparison.Ordinal));
        AssertTokenLinesCarryNoLicenceContent(log);
    }

    // ── A3 FINISH (brief section 5): the stable token, one line per unlock pass. Rows: community + saved Full -> one
    // token line per pass; community + TryActivate Full -> one token line; community + no bundle -> none; full build +
    // Full -> none (the two last are the rows above and below that count IgnoredLines as 0).

    [Fact]
    public void Community_saved_Full_licence_logs_the_token_once_per_unlock_pass_and_never_on_the_recheck_timer()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle(leaseRequired: false);
        _h.SaveKey();
        var (svc, _, log) = Make(community: true);

        svc.Initialize(_free, KeyFilePickupMode.Disabled);   // on start: one pass
        Assert.Equal(1, IgnoredLines(log));

        svc.RecheckLeaseNow();   // the card's re-scan and the hourly timer run Recheck: no pass, no line
        svc.RecheckLeaseNow();
        svc.RecheckLeaseNow();
        Assert.Equal(1, IgnoredLines(log));

        svc.Initialize(_free, KeyFilePickupMode.Disabled);   // a second pass: one more line, never two
        Assert.Equal(2, IgnoredLines(log));
        AssertTokenLinesCarryNoLicenceContent(log);
    }

    [Fact]
    public void Community_TryActivate_of_a_Full_licence_logs_the_token_once()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle(leaseRequired: false);
        var (svc, _, log) = Make(community: true);
        svc.Initialize(_free, KeyFilePickupMode.Disabled);
        Assert.Equal(0, IgnoredLines(log));   // no saved licence: nothing was ignored yet

        var result = svc.TryActivate(LeaseHarness.Client, Convert.ToBase64String(BundleFixtureFactory.TestKey));

        Assert.False(result.Success);
        Assert.Equal(1, IgnoredLines(log));
        AssertTokenLinesCarryNoLicenceContent(log);
    }

    [Fact]
    public void Community_key_file_pickup_keeps_its_own_line_and_logs_no_token_for_the_file()
    {
        if (!OperatingSystem.IsWindows()) return;
        BundleFixtureFactory.WriteFullBundleNamed(_h.InstallDir, "pair-e.aesgcm", LeaseHarness.Client, BundleFixtureFactory.TestKey);
        File.WriteAllText(Path.Combine(_h.InstallDir, "pair-e.key.txt"),
            $"Customer: {LeaseHarness.Client}\r\n{Convert.ToBase64String(BundleFixtureFactory.TestKey)}\r\n");
        var (svc, _, log) = Make(community: true);
        svc.Initialize(_free);   // pickup enabled; no saved licence
        Assert.Single(log.All, l => l.Text.Contains("[KeyFilePickup] This is the Community build, which ignores Full licences", StringComparison.Ordinal));
        Assert.Equal(0, IgnoredLines(log));
    }

    [Fact]
    public void Community_with_a_Full_licence_and_a_covering_lease_stays_Free()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle();   // leaseRequired, licence id LeaseHarness.Id
        _h.Lease("a.lease", "active", LeaseHarness.T0.AddDays(-30), LeaseHarness.T0.AddDays(150));
        _h.SaveKey();

        var (full, fullAcc, _) = Make(community: false);
        full.Initialize(_free, KeyFilePickupMode.Disabled);
        Assert.True(LeaseHarness.IsFull(fullAcc));   // HARNESS: the same licence and lease unlock a Full build

        var (svc, acc, log) = Make(community: true);
        svc.Initialize(_free, KeyFilePickupMode.Disabled);
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(Tier.Free, acc.Tier);
        Assert.Equal(FullUnlockFailureReason.CommunityIgnoresFull, svc.LastFullFailure?.Reason);
        Assert.True(_h.KeySaved);
        Assert.Equal(1, IgnoredLines(log));
    }

    [Fact]
    public void Community_TryActivate_of_a_Full_licence_is_refused_with_the_reason()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle(leaseRequired: false);
        var (svc, acc, _) = Make(community: true);
        svc.Initialize(_free, KeyFilePickupMode.Disabled);

        var result = svc.TryActivate(LeaseHarness.Client, Convert.ToBase64String(BundleFixtureFactory.TestKey));

        Assert.False(result.Success);
        Assert.NotEqual(Tier.Full, acc.Tier);
        Assert.Equal(FullUnlockFailureReason.CommunityIgnoresFull, svc.LastFullFailure?.Reason);
        Assert.Equal(LeaseWording.CommunityIgnoresFull, result.ErrorMessage);
    }

    [Fact]
    public void Community_leaves_a_Full_key_file_on_disk_and_stores_nothing()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bundle = BundleFixtureFactory.WriteFullBundleNamed(_h.InstallDir, "pair-c.aesgcm", LeaseHarness.Client, BundleFixtureFactory.TestKey);
        var keyPath = Path.Combine(_h.InstallDir, "pair-c.key.txt");
        var keyBytes = Encoding.UTF8.GetBytes($"Customer: {LeaseHarness.Client}\r\n{Convert.ToBase64String(BundleFixtureFactory.TestKey)}\r\n");
        File.WriteAllBytes(keyPath, keyBytes);
        SaveWrongKey();
        var before = SavedBlob();

        var (svc, acc, log) = Make(community: true);
        svc.Initialize(_free);   // pickup enabled, as every shipped host boots

        Assert.True(File.Exists(keyPath), "the key file must be left on disk: the Community build never consumes a key it then ignores");
        Assert.Equal(keyBytes, File.ReadAllBytes(keyPath));
        Assert.True(File.Exists(bundle));
        Assert.Equal(before, SavedBlob());   // nothing stored from the key file: the saved pair is byte-identical
        Assert.Equal(KeyFilePickupKind.NotRun, svc.LastKeyFilePickup?.Kind);
        Assert.Equal(KeyFileConsumeState.NotApplicable, svc.LastKeyFilePickup?.Consume);
        Assert.Equal(Tier.Free, acc.Tier);
        Assert.Single(log.All, l => l.Text.Contains("key-file pickup did not run", StringComparison.Ordinal));
    }

    [Fact]
    public void Community_with_no_bundle_at_all_is_unlocked_nowhere_as_today()
    {
        var (svc, acc, log) = Make(community: true);
        svc.Initialize(Path.Combine(_h.InstallDir, "no-such-free-bundle.dat"), KeyFilePickupMode.Disabled);
        Assert.False(acc.IsUnlocked);
        Assert.Equal(FullTierState.NoLicenceUnlocked, FullTierGate.Evaluate(acc));
        Assert.Equal(0, IgnoredLines(log));
    }

    [Fact]
    public void A_Full_build_with_the_same_saved_licence_unlocks_Full_as_today()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle(leaseRequired: false);
        _h.SaveKey();
        var (svc, acc, log) = Make(community: false);
        svc.Initialize(_free, KeyFilePickupMode.Disabled);
        Assert.True(LeaseHarness.IsFull(acc));
        Assert.Null(svc.LastFullFailure);
        Assert.Equal(0, IgnoredLines(log));
    }

    // ── A3 EARLY REFUSAL (dev gate F1): the lease and expiry judgement runs in TryUnlockFull BEFORE SafeReplace, so the
    // Community build refuses a saved Full licence at the top of TryUnlockFull. One fact per shape row of brief section 5
    // 'A3 early refusal'; each Full-build row beside it is the control that the same fixture reaches that branch today.

    private static readonly DateTime T0 = LeaseHarness.T0;

    /// <summary>The Community refusal, with nothing left behind: the reason and its wording, no lease or hold notice,
    /// the saved key kept, and no clock store written (so no wipe record, no hold).</summary>
    private void AssertIgnoredUntouched(LicenseService svc, BundleAccessor acc, string row)
    {
        Assert.Equal(Tier.Free, acc.Tier);
        Assert.True(acc.IsUnlocked, row + ": the free bundle stays active");
        Assert.True(svc.LastFullFailure?.Reason == FullUnlockFailureReason.CommunityIgnoresFull,
            $"{row}: reason {svc.LastFullFailure?.Reason}, message [{svc.LastFullFailure?.Message}]");
        Assert.Equal(LeaseWording.CommunityIgnoresFull, svc.LastFullFailure?.Message);
        Assert.Null(svc.LeaseState.Notice);
        Assert.False(svc.LeaseState.HoldActive, row + ": no hold notice");
        Assert.True(_h.KeySaved, row + ": the saved key must be kept");
        Assert.False(File.Exists(_h.ClockFile), row + ": the Community build writes no clock store (no wipe record, no hold)");
    }

    private (LicenseService Svc, BundleAccessor Acc, LeaseLog Log) Boot(bool community)
    {
        var m = Make(community);
        m.Svc.Initialize(_free, KeyFilePickupMode.Disabled);
        return m;
    }

    [Fact]
    public void Community_lease_required_key_with_no_lease_is_ignored_with_no_lease_wording()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle(); _h.SaveKey();
        var (svc, acc, log) = Boot(community: true);
        AssertIgnoredUntouched(svc, acc, "no lease");
        Assert.Equal(1, IgnoredLines(log));
    }

    [Fact]
    public void Full_build_lease_required_key_with_no_lease_says_LeaseMissing_as_today()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle(); _h.SaveKey();
        var (svc, acc, _) = Boot(community: false);
        Assert.False(LeaseHarness.IsFull(acc));
        Assert.Equal(FullUnlockFailureReason.LeaseMissing, svc.LastFullFailure?.Reason);
        Assert.True(_h.KeySaved);
    }

    [Fact]
    public void Community_revoked_lease_wipes_nothing_and_renames_no_lease_file()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle();
        var older = _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(150));
        _h.Lease("r.lease", "revoked", T0.AddDays(-1), T0.AddDays(150));
        _h.SaveKey();
        var (svc, acc, log) = Boot(community: true);
        AssertIgnoredUntouched(svc, acc, "revoked lease");
        Assert.True(File.Exists(older) && !File.Exists(older + ".revoked"), "the Community build renamed a lease file");
        Assert.DoesNotContain(log.All, l => l.Text.Contains("saved licence key removed", StringComparison.Ordinal));
        svc.RecheckLeaseNow();   // the card's re-scan: still nothing renamed or wiped
        AssertIgnoredUntouched(svc, acc, "revoked lease, after a recheck");
        Assert.True(File.Exists(older));
    }

    [Fact]
    public void Full_build_revoked_lease_wipes_the_key_and_renames_the_older_file_as_today()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle();
        var older = _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(150));
        _h.Lease("r.lease", "revoked", T0.AddDays(-1), T0.AddDays(150));
        _h.SaveKey();
        var (svc, _, _) = Boot(community: false);
        Assert.Equal(FullUnlockFailureReason.LeaseRevoked, svc.LastFullFailure?.Reason);
        Assert.False(_h.KeySaved);
        Assert.True(File.Exists(older + ".revoked"));
    }

    [Fact]
    public void Community_lapsed_lease_past_stop_and_past_the_hold_writes_no_hold_and_keeps_the_key()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle(); _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(10), graceHours: 0); _h.SaveKey();
        var (svc, acc, _) = Boot(community: true);
        AssertIgnoredUntouched(svc, acc, "lapse, boot");
        _h.Time.Advance(TimeSpan.FromDays(10) + TimeSpan.FromHours(1));
        svc.RecheckLeaseNow();
        AssertIgnoredUntouched(svc, acc, "lapse, past stop");
        _h.Time.Advance(TimeSpan.FromHours(25));
        svc.RecheckLeaseNow();
        AssertIgnoredUntouched(svc, acc, "lapse, past the 24 h hold");
        var (again, againAcc, _) = Boot(community: true);   // a restart past the hold
        AssertIgnoredUntouched(again, againAcc, "lapse, restart past the hold");
    }

    [Fact]
    public void Full_build_lapsed_lease_past_stop_starts_the_hold_as_today()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle(); _h.Lease("a.lease", "active", T0.AddDays(-30), T0.AddDays(10), graceHours: 0); _h.SaveKey();
        var (svc, _, _) = Boot(community: false);
        _h.Time.Advance(TimeSpan.FromDays(10) + TimeSpan.FromHours(1));
        svc.RecheckLeaseNow();
        Assert.True(svc.LeaseState.HoldActive);
        Assert.True(_h.KeySaved);
    }

    [Theory]
    [InlineData("2026-01-01T00:00:00Z")]   // expired
    [InlineData("not-a-date")]             // present but unreadable: treated as expired
    public void Community_expired_legacy_licence_is_ignored_with_no_expiry_wording(string expiry)
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle(leaseRequired: null, expiryUtc: expiry); _h.SaveKey();
        var (svc, acc, _) = Boot(community: true);
        AssertIgnoredUntouched(svc, acc, "legacy expiry " + expiry);
        Assert.Null(svc.FullExpiredOn);
    }

    [Fact]
    public void Full_build_expired_legacy_licence_says_Expired_as_today()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle(leaseRequired: null, expiryUtc: "2026-01-01T00:00:00Z"); _h.SaveKey();
        var (svc, _, _) = Boot(community: false);
        Assert.Equal(FullUnlockFailureReason.Expired, svc.LastFullFailure?.Reason);
    }

    [Theory]
    [InlineData(true)]    // a bundle the saved key does not open
    [InlineData(false)]   // no .aesgcm at all
    public void Community_saved_key_with_no_bundle_it_opens_is_ignored_and_untouched(bool wrongKeyBundle)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (wrongKeyBundle) { _h.Bundle(); SaveWrongKey(); } else _h.SaveKey();
        var before = SavedBlob();
        var (svc, acc, _) = Boot(community: true);
        AssertIgnoredUntouched(svc, acc, wrongKeyBundle ? "wrong key" : "no bundle");
        Assert.Equal(before, SavedBlob());
    }

    [Fact]
    public void Community_TryActivate_of_a_lease_required_key_before_its_lease_keeps_no_key()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle();
        var (svc, acc, _) = Boot(community: true);
        var r = svc.TryActivate(LeaseHarness.Client, Convert.ToBase64String(BundleFixtureFactory.TestKey));
        Assert.False(r.Success);
        Assert.Equal(LeaseWording.CommunityIgnoresFull, r.ErrorMessage);
        Assert.Equal(FullUnlockFailureReason.CommunityIgnoresFull, svc.LastFullFailure?.Reason);
        Assert.False(_h.KeySaved, "the key typed before its lease must not be kept in the Community build");
        Assert.Equal(Tier.Free, acc.Tier);
        Assert.False(File.Exists(_h.ClockFile));
    }

    [Fact]
    public void Community_TryActivate_before_the_lease_restores_the_prior_pair()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle();
        SaveWrongKey();
        var before = SavedBlob();
        var (svc, _, _) = Boot(community: true);
        var r = svc.TryActivate(LeaseHarness.Client, Convert.ToBase64String(BundleFixtureFactory.TestKey));
        Assert.False(r.Success);
        Assert.Equal(before, SavedBlob());
    }

    [Fact]
    public void Full_build_TryActivate_before_the_lease_keeps_the_key_as_today()
    {
        if (!OperatingSystem.IsWindows()) return;
        _h.Bundle();
        var (svc, _, _) = Boot(community: false);
        var r = svc.TryActivate(LeaseHarness.Client, Convert.ToBase64String(BundleFixtureFactory.TestKey));
        Assert.False(r.Success);
        Assert.True(_h.KeySaved);
        Assert.Equal(FullUnlockFailureReason.LeaseMissing, svc.LastFullFailure?.Reason);
    }

    [Fact]
    public void A_Full_build_picks_up_a_key_file_as_today()
    {
        if (!OperatingSystem.IsWindows()) return;
        BundleFixtureFactory.WriteFullBundleNamed(_h.InstallDir, "pair-d.aesgcm", LeaseHarness.Client, BundleFixtureFactory.TestKey);
        File.WriteAllText(Path.Combine(_h.InstallDir, "pair-d.key.txt"),
            $"Customer: {LeaseHarness.Client}\r\n{Convert.ToBase64String(BundleFixtureFactory.TestKey)}\r\n");
        SaveWrongKey();
        var (svc, acc, _) = Make(community: false);
        svc.Initialize(_free);
        Assert.Equal(KeyFilePickupKind.Activated, svc.LastKeyFilePickup?.Kind);
        Assert.Equal(Tier.Full, acc.Tier);
    }
}
