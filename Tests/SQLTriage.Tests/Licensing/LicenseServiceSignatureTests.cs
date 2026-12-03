/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using SQLTriage.Data;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-U4b-1/3 through LicenseService (lane licence-bundle-signing, plan U4b section 6): every load path refuses a
/// bundle the vendor did not sign, says so, and never activates it. The key-file cell lives in KeyFilePickupTests
/// (Key_file_pickup_with_an_unsigned_bundle_leaves_the_key_file), beside the pickup harness it needs.
/// </summary>
public sealed class LicenseServiceSignatureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sqlt-sig-" + Guid.NewGuid().ToString("N"));
    private string InstallDir => Path.Combine(_root, "install");
    private string SettingsDir => Path.Combine(_root, "settings");

    public LicenseServiceSignatureTests()
    {
        Directory.CreateDirectory(InstallDir);
        Directory.CreateDirectory(SettingsDir);
        // ReadBuildNumber() reads Config\version.json from AppContext.BaseDirectory; same synthetic file every
        // licensing suite writes, so the AAD build candidate matches the fixtures.
        var configDir = Path.Combine(AppContext.BaseDirectory, "Config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "version.json"),
            $"{{\"version\":\"0.90.2\",\"buildNumber\":{BundleFixtureFactory.TestBuildNumber}}}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    // ── Harness ──────────────────────────────────────────────────────────────

    private sealed class Lines : ILogger<LicenseService>
    {
        private readonly List<string> _lines = new();
        public IReadOnlyList<string> All { get { lock (_lines) return _lines.ToList(); } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add(formatter(state, exception));
        }
    }

    private (LicenseService Svc, BundleAccessor Acc, Lines Log) Make(bool testKeys = true, string? client = null)
    {
        var settings = new UserSettingsService(Path.Combine(SettingsDir, "user-settings.json"));
        if (client is not null && OperatingSystem.IsWindows())
        {
            var wrapped = ProtectedData.Protect((byte[])BundleFixtureFactory.TestKey.Clone(),
                Encoding.UTF8.GetBytes("SQLTriage.License.v1"), DataProtectionScope.CurrentUser);
            settings.SaveLicense(client, wrapped);
        }
        var acc = new BundleAccessor();
        var log = new Lines();
        var svc = new LicenseService(log, settings, acc)
        { CommunityBuildForTests = false /* the Full-build licence rules on both test axes; the Community build: CommunityIgnoresFullLicenceTests */,
            InstallDirOverrideForTests = InstallDir,
            SigningKeysForTests = testKeys ? BundleFixtureFactory.TestSigningKeys : null,
        };
        return (svc, acc, log);
    }

    /// <summary>BundleManifest is a class with init-only members, so an edit goes through its own JSON shape.</summary>
    private static BundleManifest Mutate(BundleManifest m, Action<JsonObject> edit)
    {
        var node = JsonSerializer.SerializeToNode(m)!.AsObject();
        edit(node);
        return node.Deserialize<BundleManifest>()!;
    }

    private static byte[] FullWire(string client, Action<JsonObject>? edit = null)
    {
        var m = BundleFixtureFactory.MakeFullManifest(client, licenseExpiryUtc: DateTime.UtcNow.AddDays(30).ToString("o"));
        if (edit is not null) m = Mutate(m, edit);
        var aad = AadBuilder.Build(client, "Full", 1, BundleFixtureFactory.TestBuildNumber);
        return BundleCrypto.EncryptManifest(m, BundleFixtureFactory.TestKey, aad);
    }

    private string Put(string name, byte[] bytes)
    {
        var p = Path.Combine(InstallDir, name);
        File.WriteAllBytes(p, bytes);
        return p;
    }

    private string PutFree(byte[] bytes)
    {
        var p = Path.Combine(_root, "free", "free-bundle.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, bytes);
        return p;
    }

    private BundleFileState StateOf(LicenseService svc, string path) =>
        svc.LastBundleScan.Single(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)).State;

    /// <summary>The signed file with its inner bytes replaced and the OLD 64 signature bytes kept.</summary>
    private static byte[] Resplice(byte[] signedFile, byte[] newInner)
    {
        var f = new byte[BundleEnvelope.HeaderSize + newInner.Length];
        Array.Copy(signedFile, f, BundleEnvelope.HeaderSize);
        newInner.CopyTo(f, BundleEnvelope.HeaderSize);
        return f;
    }

    // ── Full ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Unsigned_full_file_is_reported_and_not_used()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "SIG_UNSIGNED";
        var path = Put("old.aesgcm", FullWire(client));
        var (svc, acc, log) = Make(client: client);

        svc.Initialize(PutFree(BundleFixtureFactory.SignFree(FreeBundleCodec.Pack(BundleFixtureFactory.MakeFreeManifest()))),
            KeyFilePickupMode.Disabled);

        Assert.Equal(BundleFileState.Unsigned, StateOf(svc, path));
        Assert.Equal(Tier.Free, acc.Tier);
        Assert.Contains(log.All, l => l.Contains("old.aesgcm: refused-Unsigned", StringComparison.Ordinal));
    }

    [Fact]
    public void A_signed_full_file_opens_beside_an_unsigned_one()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "SIG_POSITIVE";
        Put("a-old.aesgcm", FullWire(client));
        var good = Put("b-new.aesgcm", BundleFixtureFactory.SignFull(FullWire(client)));
        var (svc, acc, _) = Make(client: client);

        svc.Initialize(null, KeyFilePickupMode.Disabled);

        Assert.Equal(Tier.Full, acc.Tier);
        Assert.Equal(good, svc.LastUnlockedBundlePath);
        Assert.Equal(BundleFileState.InUse, StateOf(svc, good));
    }

    [Fact]
    public void Tampered_expiry_with_reused_signature_is_refused()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "SIG_TAMPER_EXPIRY";
        var signed = BundleFixtureFactory.SignFull(FullWire(client));
        // The holder of the client key decrypts, moves the expiry by one day, re-encrypts with the SAME key, and keeps
        // the old signature. GCM is happy (the right key made it); the signature is not.
        var aad = AadBuilder.Build(client, "Full", 1, BundleFixtureFactory.TestBuildNumber);
        var m = BundleCrypto.DecryptManifest(signed[BundleEnvelope.HeaderSize..], BundleFixtureFactory.TestKey, aad);
        var later = DateTime.Parse(m.Features.LicenseExpiryUtc!, null, System.Globalization.DateTimeStyles.RoundtripKind)
            .AddDays(1).ToString("o");
        var edited = Mutate(m, j => j["features"]!["licenseExpiryUtc"] = later);
        Assert.Equal(later, edited.Features.LicenseExpiryUtc);
        var path = Put("tampered.aesgcm", Resplice(signed, BundleCrypto.EncryptManifest(edited, BundleFixtureFactory.TestKey, aad)));
        var (svc, acc, log) = Make(client: client);

        svc.Initialize(null, KeyFilePickupMode.Disabled);

        Assert.Equal(BundleFileState.BadSignature, StateOf(svc, path));
        Assert.NotEqual(Tier.Full, acc.Tier);
        Assert.Contains(log.All, l => l.Contains("tampered.aesgcm: refused-BadSignature", StringComparison.Ordinal));
    }

    [Fact]
    public void Dropped_demo_flag_is_refused()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "SIG_TAMPER_DEMO";
        var demo = DateTime.UtcNow.AddDays(7).ToString("o");
        var signed = BundleFixtureFactory.SignFull(FullWire(client, j => j["features"]!["demoExpiryUtc"] = demo));
        var aad = AadBuilder.Build(client, "Full", 1, BundleFixtureFactory.TestBuildNumber);
        var m = BundleCrypto.DecryptManifest(signed[BundleEnvelope.HeaderSize..], BundleFixtureFactory.TestKey, aad);
        Assert.Equal(demo, m.Features.DemoExpiryUtc);
        var edited = Mutate(m, j => j["features"]!.AsObject().Remove("demoExpiryUtc"));
        Assert.Null(edited.Features.DemoExpiryUtc);
        var path = Put("undemo.aesgcm", Resplice(signed, BundleCrypto.EncryptManifest(edited, BundleFixtureFactory.TestKey, aad)));
        var (svc, acc, _) = Make(client: client);

        svc.Initialize(null, KeyFilePickupMode.Disabled);

        Assert.Equal(BundleFileState.BadSignature, StateOf(svc, path));
        Assert.NotEqual(Tier.Full, acc.Tier);
    }

    [Fact]
    public void Throwaway_key_is_refused_by_the_production_set()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "SIG_THROWAWAY";
        var path = Put("throwaway.aesgcm", BundleFixtureFactory.SignFull(FullWire(client)));
        var (svc, acc, log) = Make(testKeys: false, client: client);

        svc.Initialize(null, KeyFilePickupMode.Disabled);

        Assert.Equal(BundleFileState.BadSignature, StateOf(svc, path));
        Assert.NotEqual(Tier.Full, acc.Tier);
        Assert.Contains(log.All, l => l.Contains("throwaway.aesgcm: refused-UnknownKey", StringComparison.Ordinal));
    }

    [Fact]
    public void Install_refuses_unsigned_with_a_reason()
    {
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(src);
        var (svc, _, _) = Make();

        var unsigned = Path.Combine(src, "unsigned.aesgcm");
        File.WriteAllBytes(unsigned, FullWire("SIG_INSTALL"));
        var r1 = svc.InstallBundleFile(unsigned);
        Assert.False(r1.Success);
        Assert.Contains("not signed by SQLDBA", r1.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(InstallDir, "unsigned.aesgcm")));

        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var forged = Path.Combine(src, "forged.aesgcm");
        File.WriteAllBytes(forged, BundleFixtureFactory.Sign(FullWire("SIG_INSTALL"), BundleKind.Full, stranger));
        var r2 = svc.InstallBundleFile(forged);
        Assert.False(r2.Success);
        Assert.Contains(BundleRefusalWording.Because(BundleEnvelopeRefusal.UnknownKey), r2.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(InstallDir, "forged.aesgcm")));

        // The signed one installs, and the bytes that land are exactly the bytes that verified.
        var good = Path.Combine(src, "good.aesgcm");
        var bytes = BundleFixtureFactory.SignFull(FullWire("SIG_INSTALL"));
        File.WriteAllBytes(good, bytes);
        var r3 = svc.InstallBundleFile(good);
        Assert.True(r3.Success, r3.Message);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(InstallDir, "good.aesgcm")));
    }

    // ── Free ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Forged_free_bundle_is_not_loaded()
    {
        var (svc, acc, log) = Make();
        svc.Initialize(PutFree(FreeBundleCodec.Pack(BundleFixtureFactory.MakeFreeManifest())), KeyFilePickupMode.Disabled);

        Assert.False(acc.IsUnlocked);
        Assert.Contains(log.All, l => l.Contains("Free bundle refused: Unsigned", StringComparison.Ordinal));
        Assert.DoesNotContain(log.All, l => l.Contains("Free bundle decrypted", StringComparison.Ordinal));
    }

    [Fact]
    public void Free_generation_is_read_from_the_inner_frame()
    {
        var (svc, acc, _) = Make();
        var newer = FreeBundleCodec.Pack(BundleFixtureFactory.MakeFreeManifest(), generation: FreeBundleCodec.Generation + 1);
        svc.Initialize(PutFree(BundleFixtureFactory.SignFree(newer)), KeyFilePickupMode.Disabled);

        Assert.False(acc.IsUnlocked);
        Assert.True(svc.FreeBundleNeedsNewerApp);
    }

    [Fact]
    public void Generation_2_free_bundle_opens_and_generation_1_is_refused()
    {
        var (svc2, acc2, _) = Make();
        svc2.Initialize(PutFree(BundleFixtureFactory.SignFree(
            FreeBundleCodec.Pack(BundleFixtureFactory.MakeFreeManifest(), generation: 2))), KeyFilePickupMode.Disabled);
        Assert.True(acc2.IsUnlocked);
        Assert.Equal(Tier.Free, acc2.Tier);

        var (svc1, acc1, log1) = Make();
        svc1.Initialize(PutFree(BundleFixtureFactory.SignFree(
            FreeBundleCodec.Pack(BundleFixtureFactory.MakeFreeManifest(), generation: 1))), KeyFilePickupMode.Disabled);
        Assert.False(acc1.IsUnlocked);
        Assert.False(svc1.FreeBundleNeedsNewerApp);
        Assert.DoesNotContain(log1.All, l => l.Contains("Free bundle decrypted", StringComparison.Ordinal));
    }


    [Fact]
    public void A_signed_bundle_without_createdUtc_is_refused_by_Open()
    {
        var envFile = BundleFixtureFactory.SignFree(FreeBundleCodec.Pack(
            Mutate(BundleFixtureFactory.MakeFreeManifest(), j => j["createdUtc"] = "")));
        Assert.True(BundleEnvelope.TryOpenVerified(envFile, BundleKind.Free, BundleFixtureFactory.TestSigningKeys, out var env, out _));
        Assert.Throws<InvalidDataException>(() => VerifiedBundle.Open(env!, inner => FreeBundleCodec.Unpack(inner, out _)));

        var garbled = BundleFixtureFactory.SignFree(FreeBundleCodec.Pack(
            Mutate(BundleFixtureFactory.MakeFreeManifest(), j => j["createdUtc"] = "not a date")));
        Assert.True(BundleEnvelope.TryOpenVerified(garbled, BundleKind.Free, BundleFixtureFactory.TestSigningKeys, out var genv, out _));
        Assert.Throws<InvalidDataException>(() => VerifiedBundle.Open(genv!, inner => FreeBundleCodec.Unpack(inner, out _)));

        // Through the loader it is a refusal, never a load.
        var (svc, acc, _) = Make();
        svc.Initialize(PutFree(envFile), KeyFilePickupMode.Disabled);
        Assert.False(acc.IsUnlocked);
    }

    // ── M1 (lane bundle-licence-hardening): every refusal says its own reason ──

    /// <summary>C-04: when every installed file was refused, nothing was tried with the saved key, so the failure
    /// names the refusal and never blames the customer name, the key or the authentication tag.</summary>
    [Fact]
    public void Only_refused_bundles_fail_with_their_own_reason()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "SIG_ONLY_REFUSED";
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Put("pair-a.aesgcm", BundleFixtureFactory.Sign(FullWire(client), BundleKind.Full, stranger));
        var (svc, acc, log) = Make(client: client);

        svc.Initialize(null, KeyFilePickupMode.Disabled);

        Assert.NotEqual(Tier.Full, acc.Tier);
        Assert.Equal(FullUnlockFailureReason.NoBundleUsable, svc.LastFullFailure!.Reason);
        var because = BundleRefusalWording.Because(BundleEnvelopeRefusal.UnknownKey);
        Assert.Contains(because, svc.LastFullFailure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Three causes", svc.LastFullFailure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(log.All, l => l.Contains("authentication tag", StringComparison.Ordinal));
        Assert.Contains(log.All, l => l.Contains("pair-a.aesgcm: refused-UnknownKey: " + because, StringComparison.Ordinal));
    }

    [Fact]
    public void Install_refusals_never_show_an_enum_name()
    {
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(src);
        var (svc, _, _) = Make();

        // A Free-signed file offered as a licence bundle: KindNotAllowed.
        var kind = Path.Combine(src, "pair-b.aesgcm");
        File.WriteAllBytes(kind, BundleFixtureFactory.SignFree(FullWire("SIG_INSTALL_KIND")));
        var r1 = svc.InstallBundleFile(kind);
        Assert.False(r1.Success);
        Assert.Contains(BundleRefusalWording.Because(BundleEnvelopeRefusal.KindNotAllowed), r1.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("KindNotAllowed", r1.Message, StringComparison.Ordinal);

        // A v2 header with a non-zero reserved byte: Malformed.
        var bad = new byte[100];
        "SLBN"u8.CopyTo(bad); bad[4] = 2; bad[6] = 1; bad[7] = 1;
        var mal = Path.Combine(src, "pair-c.aesgcm");
        File.WriteAllBytes(mal, bad);
        var r2 = svc.InstallBundleFile(mal);
        Assert.False(r2.Success);
        Assert.Contains(BundleRefusalWording.Because(BundleEnvelopeRefusal.Malformed), r2.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Malformed", r2.Message, StringComparison.Ordinal);
    }

    // ── VR2-07 (lane bundle-licence-hardening M4): short *.aesgcm files never stop startup ─────────────────────

    /// <summary>VR2-07 premise (a zero-byte file crashes startup) was refuted at dev 27116a53: the signature check
    /// fronts the decrypt. This pins it: 0..5 bytes (Malformed), 6 bytes of a v1 header (Unsigned) and an 80-byte v2
    /// header with no inner part (Malformed) are each refused with a reason, and a good bundle beside them is used.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(80)]
    public void ShortBundleFile_does_not_stop_startup(int length)
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "SIG_SHORT_FILE";
        var bytes = new byte[length];
        if (length == 6) { "SLBN"u8.CopyTo(bytes); bytes[4] = 1; }
        if (length == 80) { "SLBN"u8.CopyTo(bytes); bytes[4] = 2; bytes[6] = 1; }
        var shortPath = Put("a-short.aesgcm", bytes);
        var good = Put("b-good.aesgcm", BundleFixtureFactory.SignFull(FullWire(client)));
        var (svc, acc, log) = Make(client: client);

        svc.Initialize(null, KeyFilePickupMode.Disabled);

        Assert.Equal(Tier.Full, acc.Tier);
        Assert.Equal(BundleFileState.InUse, StateOf(svc, good));
        Assert.NotEqual(BundleFileState.InUse, StateOf(svc, shortPath));
        Assert.Contains(log.All, l => l.Contains("a-short.aesgcm: refused-", StringComparison.Ordinal));
    }

    /// <summary>C-14: a correctly signed envelope whose inner part is too short to be a bundle is a FORMAT error
    /// (InvalidDataException from BundleCrypto.DecryptManifest), so it is reported as did-not-open and never thrown
    /// out of Initialize. Red at dev 27116a53, where DecryptManifest threw ArgumentException past the catch.</summary>
    [Fact]
    public void Signed_bundle_with_a_short_inner_does_not_crash_startup()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "SIG_SHORT_INNER";
        var path = Put("short-inner.aesgcm", BundleFixtureFactory.SignFull(new byte[10]));
        var (svc, acc, _) = Make(client: client);

        var ex = Record.Exception(() => svc.Initialize(null, KeyFilePickupMode.Disabled));

        Assert.Null(ex);
        Assert.NotEqual(Tier.Full, acc.Tier);
        Assert.Equal(BundleFileState.DidNotOpen, StateOf(svc, path));
    }

    [Fact]
    public void DecryptManifest_reports_a_short_wire_as_a_format_error()
    {
        var aad = AadBuilder.Build("X", "Full", 1, BundleFixtureFactory.TestBuildNumber);
        Assert.Throws<InvalidDataException>(() => BundleCrypto.DecryptManifest(new byte[10], BundleFixtureFactory.TestKey, aad));
    }
}
