/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INVARIANT (lane bundle-community-public-download A3, proof row A3-P2): <b>the BUILD decides whether key-file pickup
/// runs</b>. Built on the community axis, a Full key file in the pickup folder is left on disk byte-identical and the
/// service stays Free; built on the full axis, the same file is picked up and the service runs Full, as today.
///
/// <para>Why this class exists beside CommunityIgnoresFullLicenceTests: that class sets the
/// <c>LicenseService.CommunityBuildForTests</c> seam, which the base of the lane does not have, so it cannot compile there.
/// This class sets NO seam (the service reads <c>BuildModules.Community</c>, the compile-time switch) and binds only
/// members that exist on the base, so its red on the base (community axis: the key file is consumed and the build goes
/// Full) is a real assertion red, not a compile failure (dev gate F4).</para>
/// </summary>
public sealed class CommunityAxisKeyFilePickupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sqlt-cakfp-" + Guid.NewGuid().ToString("N"));
    private string InstallDir => Path.Combine(_root, "install");
    private string SettingsFile => Path.Combine(_root, "settings", "user-settings.json");

    public CommunityAxisKeyFilePickupTests()
    {
        Directory.CreateDirectory(InstallDir);
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        // ReadBuildNumber() reads Config\version.json from AppContext.BaseDirectory: the same synthetic file every
        // licensing suite writes, so the AAD build candidate matches the fixture.
        var configDir = Path.Combine(AppContext.BaseDirectory, "Config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "version.json"),
            $"{{\"version\":\"0.90.2\",\"buildNumber\":{BundleFixtureFactory.TestBuildNumber}}}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void The_build_decides_whether_a_Full_key_file_is_picked_up()
    {
        if (!OperatingSystem.IsWindows()) return;   // DPAPI
        var free = BundleFixtureFactory.WriteFreeBundle(Path.Combine(InstallDir, "free"));
        BundleFixtureFactory.WriteFullBundleNamed(InstallDir, "pair-p.aesgcm", BundleFixtureFactory.TestClientName,
            BundleFixtureFactory.TestKey);
        var keyPath = Path.Combine(InstallDir, "pair-p.key.txt");
        var keyBytes = Encoding.UTF8.GetBytes(
            $"Customer: {BundleFixtureFactory.TestClientName}\r\n{Convert.ToBase64String(BundleFixtureFactory.TestKey)}\r\n");
        File.WriteAllBytes(keyPath, keyBytes);

        // Pickup's identity gate acts only for a customer this account already holds a licence for: save one with a
        // WRONG key, as KeyFilePickupTests does.
        var settings = new UserSettingsService(SettingsFile);
        var other = Enumerable.Range(0, 32).Select(i => (byte)(0xA0 + i)).ToArray();
        settings.SaveLicense(BundleFixtureFactory.TestClientName, System.Security.Cryptography.ProtectedData.Protect(other,
            Encoding.UTF8.GetBytes("SQLTriage.License.v1"), System.Security.Cryptography.DataProtectionScope.CurrentUser));

        var acc = new BundleAccessor();
        var svc = new LicenseService(NullLogger<LicenseService>.Instance, settings, acc)
        {
            // NO build seam: the compile-time switch decides.
            SigningKeysForTests = BundleFixtureFactory.TestSigningKeys,
            InstallDirOverrideForTests = InstallDir,
        };
        svc.Initialize(free);   // pickup enabled, as every shipped host boots

        if (ProductBuildProfile.IsCommunity)
        {
            Assert.True(File.Exists(keyPath), "community axis: the Full key file was consumed by pickup");
            Assert.Equal(keyBytes, File.ReadAllBytes(keyPath));
            Assert.NotEqual(Tier.Full, acc.Tier);
        }
        else
        {
            Assert.Equal(KeyFilePickupKind.Activated, svc.LastKeyFilePickup?.Kind);
            Assert.Equal(Tier.Full, acc.Tier);
        }
    }
}
