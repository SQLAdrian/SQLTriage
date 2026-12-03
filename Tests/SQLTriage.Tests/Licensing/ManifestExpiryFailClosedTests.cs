/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using SQLTriage.Data.Services.Licensing.Crypto;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-8b (lane service-first-u8, ruled 2026-09-28): a manifest date that is PRESENT but unreadable is treated as
/// expired; only an ABSENT date is perpetual; one parser, <see cref="ManifestDate.Read"/>, serves every expiry
/// (licence and demo). Per critic A-04 the unreadable licence gets its own Expired arm with a TRUE sentence: the
/// reason is never NoBundleDecrypted and the text never says the bundle did not open with the saved customer name.
/// The structural half (every expiry read goes through ManifestDate.Read) is ManifestExpiryReadCensusTests, a
/// separate class because it reads product IL and pins no number (a [PinsNoProductNumber] mark for ProductCountGuardCensusTests).
///
/// <para>The licence cases write real bundles into <c>AppContext.BaseDirectory</c> and unwrap a DPAPI key, like
/// LicenseServiceTests, so they are Windows-only in the same way (the test assembly runs collections serially).</para>
/// </summary>
public sealed class ManifestExpiryFailClosedTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _installDir = AppContext.BaseDirectory;
    private readonly string _settingsDir = Path.Combine(Path.GetTempPath(), "sqlt-expiry-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _created = new();

    public ManifestExpiryFailClosedTests(ITestOutputHelper output)
    {
        _out = output;
        var configDir = Path.Combine(_installDir, "Config");
        Directory.CreateDirectory(configDir);
        // The same synthetic version.json LicenseServiceTests writes, so the AAD build number matches the fixture.
        File.WriteAllText(Path.Combine(configDir, "version.json"),
            $"{{\"version\":\"0.90.2\",\"buildNumber\":{BundleFixtureFactory.TestBuildNumber}}}");
    }

    public void Dispose()
    {
        foreach (var f in _created) { try { if (File.Exists(f)) File.Delete(f); } catch { } }
        try { if (Directory.Exists(_settingsDir)) Directory.Delete(_settingsDir, true); } catch { }
    }

    // ── the reader ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, ManifestDateKind.Absent)]
    [InlineData("", ManifestDateKind.Absent)]
    [InlineData("   ", ManifestDateKind.Absent)]
    [InlineData("2026-01-01T00:00:00Z", ManifestDateKind.Parsed)]
    [InlineData("not-a-date", ManifestDateKind.Unreadable)]
    [InlineData("2026-13-45T00:00:00Z", ManifestDateKind.Unreadable)]
    public void ManifestDate_reads_absent_parsed_and_unreadable(string? iso, ManifestDateKind kind)
    {
        var d = ManifestDate.Read(iso);
        d.Kind.Should().Be(kind);
        (d.Utc is not null).Should().Be(kind == ManifestDateKind.Parsed);
        var now = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        d.IsExpiredAt(now).Should().Be(kind != ManifestDateKind.Absent,
            "Absent never expires; Unreadable always is; this Parsed date is before 'now'");
    }

    // ── the licence ──────────────────────────────────────────────────────────

    [Fact]
    public void Unreadable_licence_expiry_is_expired()
    {
        if (!OperatingSystem.IsWindows()) return; // DPAPI required, as LicenseServiceTests

        var bundle = WriteFullBundle("not-a-date");
        var (svc, acc) = MakeService();
        svc.Initialize();

        acc.Tier.Should().Be(Tier.Free, "the Free bundle still loads; Full did not unlock");
        svc.FullExpiredOn.Should().BeNull("there is no readable date to show");
        var row = svc.LastBundleScan.Single(s => Path.GetFileName(s.Path) == Path.GetFileName(bundle));
        row.State.Should().Be(BundleFileState.Expired);
        row.ExpiredOn.Should().BeNull();

        var failure = svc.LastFullFailure;
        failure.Should().NotBeNull();
        _out.WriteLine(failure!.Message);
        failure.Reason.Should().Be(FullUnlockFailureReason.Expired);
        failure.Reason.Should().NotBe(FullUnlockFailureReason.NoBundleDecrypted);
        failure.Message.Should().Contain("licence date cannot be read").And.Contain("treats the licence as expired");
        failure.Message.Should().NotContainEquivalentOf("did not open with the saved customer name");
    }

    [Fact]
    public void Absent_licence_expiry_stays_perpetual()
    {
        if (!OperatingSystem.IsWindows()) return;

        WriteFullBundle(null);
        var (svc, acc) = MakeService();
        svc.Initialize();

        acc.IsUnlocked.Should().BeTrue();
        acc.Tier.Should().Be(Tier.Full);
        svc.FullExpiredOn.Should().BeNull();
        svc.LastFullFailure.Should().BeNull();
    }

    // ── the demo allocation ──────────────────────────────────────────────────

    [Fact]
    public void Unreadable_demo_expiry_clamps_allocation_to_one()
    {
        var unreadable = Accessor(new ManifestFeatures { DemoExpiryUtc = "x", DemoCorpusInstancesPer24h = 5 });
        unreadable.Features.DemoCorpusInstancesPer24h.Should().Be(1, "an unreadable demo date is an expired demo (INV-8b)");
        unreadable.IsDemo.Should().BeTrue();
        unreadable.Features.DemoExpiryUtc.Should().BeNull("Features exposes only a readable date");

        // The controls that make the clamp mean something: a readable future date and no date at all keep 5.
        var future = DateTime.UtcNow.AddDays(7).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        Accessor(new ManifestFeatures { DemoExpiryUtc = future, DemoCorpusInstancesPer24h = 5 })
            .Features.DemoCorpusInstancesPer24h.Should().Be(5);
        Accessor(new ManifestFeatures { DemoCorpusInstancesPer24h = 5 })
            .Features.DemoCorpusInstancesPer24h.Should().Be(5);
    }

    // ── fixtures ─────────────────────────────────────────────────────────────

    private static BundleAccessor Accessor(ManifestFeatures features)
    {
        var a = new BundleAccessor();
        a.Replace(VerifiedBundle.ForTests(new BundleManifest { Features = features }, Tier.Full));
        return a;
    }

    private string WriteFullBundle(string? licenseExpiryUtc)
    {
        var path = BundleFixtureFactory.WriteFullBundleNamed(_installDir, $"test-expiry-{Guid.NewGuid():N}.aesgcm",
            licenseExpiryUtc: licenseExpiryUtc);
        _created.Add(path);
        _created.Add(BundleFixtureFactory.WriteFreeBundle(_installDir));
        return path;
    }

    private (LicenseService Svc, BundleAccessor Acc) MakeService()
    {
        var settings = new UserSettingsService(Path.Combine(_settingsDir, "user-settings.json"));
        settings.ClearLicense();
        var entropy = System.Text.Encoding.UTF8.GetBytes("SQLTriage.License.v1");
        var wrapped = System.Security.Cryptography.ProtectedData.Protect(
            BundleFixtureFactory.TestKey, entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        settings.SaveLicense(BundleFixtureFactory.TestClientName, wrapped);
        var acc = new BundleAccessor();
        return (new LicenseService(NullLogger<LicenseService>.Instance, settings, acc) { CommunityBuildForTests = false /* the Full-build licence rules on both test axes; the Community build: CommunityIgnoresFullLicenceTests */, SigningKeysForTests = BundleFixtureFactory.TestSigningKeys }, acc);
    }
}
