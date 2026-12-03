/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SQLTriage.Data;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>INV-L5 (lane licence-leases-and-revocation): the licence clock store.</summary>
public sealed class LicenceClockStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sqlt-clock-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime T0 = LeaseHarness.T0;

    public LicenceClockStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void Absent_is_empty_and_a_round_trip_keeps_every_field()
    {
        var store = new LicenceClockStore(_dir);
        Assert.Equal(LicenceClockState.Empty, store.Load());
        var state = new LicenceClockState(T0, T0.AddDays(-1), new[] { new LicenceRevocation("id", "ACME", T0.AddHours(-3)) });
        Assert.True(store.Save(state, resetApplied: false));
        var back = store.Load();
        Assert.Equal(T0, back.MarkUtc);
        Assert.Equal(T0.AddDays(-1), back.LastResetIssuedUtc);
        var r = Assert.Single(back.Revoked);
        Assert.Equal(("id", "ACME", T0.AddHours(-3)), (r.LicenseId, r.Customer, r.RevokedIssuedUtc));
    }

    [Fact]
    public void The_mark_only_goes_up_unless_a_reset_was_applied()
    {
        var store = new LicenceClockStore(_dir);
        store.Save(LicenceClockState.Empty with { MarkUtc = T0 }, resetApplied: false);
        store.Save(LicenceClockState.Empty with { MarkUtc = T0.AddDays(-10) }, resetApplied: false);
        Assert.Equal(T0, store.Load().MarkUtc);
        store.Save(LicenceClockState.Empty with { MarkUtc = null }, resetApplied: false);
        Assert.Equal(T0, store.Load().MarkUtc);
        store.Save(LicenceClockState.Empty with { MarkUtc = T0.AddDays(-10) }, resetApplied: true);
        Assert.Equal(T0.AddDays(-10), store.Load().MarkUtc);
    }

    [Fact]
    public void Written_atomically_and_DPAPI_wrapped()
    {
        var store = new LicenceClockStore(_dir);
        store.Save(LicenceClockState.Empty with { MarkUtc = T0, Revoked = new[] { new LicenceRevocation("id-zz", "ACME", T0) } }, false);
        Assert.Equal(new[] { LicenceClockStore.FileName }, Directory.GetFiles(_dir).Select(Path.GetFileName).ToArray());
        var raw = File.ReadAllBytes(store.FilePath);
        var text = Encoding.UTF8.GetString(raw);
        Assert.DoesNotContain("markUtc", text);
        Assert.DoesNotContain("id-zz", text);
        // CurrentUser DPAPI with the store's own entropy: unwrapping with no entropy fails.
        Assert.ThrowsAny<CryptographicException>(() => ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser));
    }

    [Fact]
    public void Unreadable_or_foreign_blob_is_absent_and_warns()
    {
        var log = new LeaseLog();
        var store = new LicenceClockStore(_dir, log);
        File.WriteAllBytes(store.FilePath, new byte[] { 1, 2, 3, 4 });
        Assert.Equal(LicenceClockState.Empty, store.Load());
        // A blob wrapped with another entropy (another SQLTriage DPAPI store) does not read as this one.
        File.WriteAllBytes(store.FilePath, ProtectedData.Protect(Encoding.UTF8.GetBytes("{\"v\":1,\"markUtc\":\"2030-01-01T00:00:00Z\"}"),
            Encoding.UTF8.GetBytes("SQLTriage.License.v1"), DataProtectionScope.CurrentUser));
        Assert.Equal(LicenceClockState.Empty, store.Load());
        Assert.Equal(2, log.All.Count(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning && l.Text.Contains("could not be read")));
    }

    [Fact]
    public void The_store_sits_beside_an_overridden_settings_file()
    {
        using var h = new LeaseHarness();
        h.Bundle(leaseRequired: false);
        h.SaveKey();
        h.Boot();
        Assert.True(File.Exists(h.ClockFile), "licence-clock.dat beside the overridden user-settings.json");
        Assert.Equal(LeaseHarness.T0, new LicenceClockStore(h.SettingsDir).Load().MarkUtc);
    }

    [Fact]
    public void The_real_profile_is_refused_under_a_test_host()
    {
        var real = Path.GetDirectoryName(UserSettingsService.DefaultSettingsFilePath())!;
        Assert.Throws<InvalidOperationException>(() => new LicenceClockStore(real));
    }
}
