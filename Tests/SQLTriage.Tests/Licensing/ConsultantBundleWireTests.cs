/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using SQLTriage.Data;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// The Consultant claim on the WIRE (lane consultant-tier). INVARIANT I1: a Consultant grant exists only
/// inside a validly signed bundle; INVARIANT I5: an ordinary Full bundle's plaintext manifest is
/// byte-identical to one minted before the claim existed; INVARIANT I2 (today's half): the verify path
/// reads a signed bundle with the claim as Tier.Full, and the claim is only ever additive.
/// Every bundle here is signed by the FIXTURE key (BundleFixtureFactory.TestSigningKey); no production key
/// is named or used.
/// </summary>
public sealed class ConsultantBundleWireTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sqlt-consultant-" + Guid.NewGuid().ToString("N"));
    private string InstallDir => Path.Combine(_root, "install");
    private string SettingsDir => Path.Combine(_root, "settings");

    public ConsultantBundleWireTests()
    {
        Directory.CreateDirectory(InstallDir);
        Directory.CreateDirectory(SettingsDir);
        // Same synthetic version.json every licensing suite writes, so the AAD build candidate matches the fixtures.
        var configDir = Path.Combine(AppContext.BaseDirectory, "Config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "version.json"),
            $"{{\"version\":\"0.90.2\",\"buildNumber\":{BundleFixtureFactory.TestBuildNumber}}}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    // ── Harness (the LicenseServiceSignatureTests shape) ─────────────────────

    private sealed class NullLog : ILogger<LicenseService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) { }
    }

    private (LicenseService Svc, BundleAccessor Acc) Make(string client)
    {
        var settings = new UserSettingsService(Path.Combine(SettingsDir, "user-settings.json"));
        if (OperatingSystem.IsWindows())
        {
            var wrapped = ProtectedData.Protect((byte[])BundleFixtureFactory.TestKey.Clone(),
                Encoding.UTF8.GetBytes("SQLTriage.License.v1"), DataProtectionScope.CurrentUser);
            settings.SaveLicense(client, wrapped);
        }
        var acc = new BundleAccessor();
        var svc = new LicenseService(new NullLog(), settings, acc)
        { CommunityBuildForTests = false /* the Full-build licence rules on both test axes; the Community build: CommunityIgnoresFullLicenceTests */,
            InstallDirOverrideForTests = InstallDir,
            SigningKeysForTests = BundleFixtureFactory.TestSigningKeys,
        };
        return (svc, acc);
    }

    private static byte[] Aad(string client) => AadBuilder.Build(client, "Full", 1, BundleFixtureFactory.TestBuildNumber);

    private static byte[] InnerWire(string client, bool? consultant) =>
        BundleCrypto.EncryptManifest(
            BundleFixtureFactory.MakeFullManifest(client, licenseExpiryUtc: DateTime.UtcNow.AddDays(30).ToString("o"), consultant: consultant),
            BundleFixtureFactory.TestKey, Aad(client));

    private static BundleManifest Mutate(BundleManifest m, Action<JsonObject> edit)
    {
        var node = JsonSerializer.SerializeToNode(m)!.AsObject();
        edit(node);
        return node.Deserialize<BundleManifest>()!;
    }

    private static byte[] Resplice(byte[] signedFile, byte[] newInner)
    {
        var f = new byte[BundleEnvelope.HeaderSize + newInner.Length];
        Array.Copy(signedFile, f, BundleEnvelope.HeaderSize);
        newInner.CopyTo(f, BundleEnvelope.HeaderSize);
        return f;
    }

    private string Put(string name, byte[] bytes)
    {
        var p = Path.Combine(InstallDir, name);
        File.WriteAllBytes(p, bytes);
        return p;
    }

    private static BundleFileState StateOf(LicenseService svc, string path) =>
        svc.LastBundleScan.Single(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)).State;

    /// <summary>The raw manifest JSON inside an inner v1 wire (AES-GCM open + gunzip), with no deserialiser involved.</summary>
    internal static byte[] Plaintext(byte[] wire, byte[] key, byte[] aad)
    {
        var nonce = wire.AsSpan(8, BundleCrypto.NonceSize);
        var tag = wire.AsSpan(8 + BundleCrypto.NonceSize, BundleCrypto.TagSize);
        var ct = wire.AsSpan(BundleCrypto.HeaderSize);
        var gz = new byte[ct.Length];
        using (var aes = new AesGcm(key, BundleCrypto.TagSize)) aes.Decrypt(nonce, ct, tag, gz, aad);
        using var src = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress);
        using var dst = new MemoryStream();
        src.CopyTo(dst);
        return dst.ToArray();
    }

    /// <summary>
    /// Serialiser options that see ManifestFeatures as it was BEFORE this lane (the "consultant" member removed),
    /// otherwise identical to BundleCrypto.EncryptManifest's options. This is the 4696 (dev bb3e3c9c) shape.
    /// </summary>
    internal static JsonSerializerOptions PreLaneOptions(bool writeOptions)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(ti =>
        {
            if (ti.Type != typeof(ManifestFeatures)) return;
            var p = ti.Properties.FirstOrDefault(x => x.Name == "consultant");
            if (p is not null) ti.Properties.Remove(p);
        });
        return writeOptions
            ? new JsonSerializerOptions { WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, TypeInfoResolver = resolver }
            : new JsonSerializerOptions { TypeInfoResolver = resolver };   // default read options, as BundleCrypto.DecryptManifest uses
    }

    // ── I5: plaintext identity (C-3) ─────────────────────────────────────────

    [Fact]
    public void Ordinary_Full_manifest_plaintext_is_byte_identical_to_the_pre_lane_shape()
    {
        // Same options, fixed createdUtc (the fixture default). The AES-GCM nonce is random, so identity is
        // proved on the PLAINTEXT, never on bundle bytes.
        var client = BundleFixtureFactory.TestClientName;
        var manifest = BundleFixtureFactory.MakeFullManifest(client);
        var plain = Plaintext(BundleCrypto.EncryptManifest(manifest, BundleFixtureFactory.TestKey, Aad(client)),
            BundleFixtureFactory.TestKey, Aad(client));
        var preLane = JsonSerializer.SerializeToUtf8Bytes(manifest, PreLaneOptions(writeOptions: true));

        Assert.Equal(preLane, plain);
        Assert.DoesNotContain("\"consultant\"", Encoding.UTF8.GetString(plain), StringComparison.Ordinal);
    }

    [Fact]
    public void Consultant_manifest_plaintext_differs_only_by_the_one_claim()
    {
        var client = BundleFixtureFactory.TestClientName;
        var with = Encoding.UTF8.GetString(Plaintext(
            BundleCrypto.EncryptManifest(BundleFixtureFactory.MakeFullManifest(client, consultant: true), BundleFixtureFactory.TestKey, Aad(client)),
            BundleFixtureFactory.TestKey, Aad(client)));
        var without = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(
            BundleFixtureFactory.MakeFullManifest(client), PreLaneOptions(writeOptions: true)));

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(with, "\"consultant\":true"));
        Assert.Equal(without, with.Replace(",\"consultant\":true", "", StringComparison.Ordinal));
        Assert.Contains("\"tier\":\"Full\"", with, StringComparison.Ordinal);   // D1: the tier string stays Full
    }

    // ── I2 (today's half): the claim is additive; the pre-lane reader reads Full ─────

    [Fact]
    public void Pre_lane_default_deserialiser_skips_the_claim_and_reads_Full()
    {
        var client = BundleFixtureFactory.TestClientName;
        var plain = Plaintext(
            BundleCrypto.EncryptManifest(BundleFixtureFactory.MakeFullManifest(client, consultant: true), BundleFixtureFactory.TestKey, Aad(client)),
            BundleFixtureFactory.TestKey, Aad(client));
        var old = JsonSerializer.Deserialize<BundleManifest>(plain, PreLaneOptions(writeOptions: false))!;
        Assert.Equal("Full", old.Tier);
        Assert.Null(old.Features.Consultant);          // the member does not exist in that shape: skipped, no throw
        Assert.True(old.Features.FullCorpus);
    }

    [Fact]
    public void Signed_bundle_with_the_claim_opens_as_Full_and_the_gate_reads_it()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "CONSULTANT_SIGNED";
        var path = Put("consultant.aesgcm", BundleFixtureFactory.SignFull(InnerWire(client, consultant: true)));
        var (svc, acc) = Make(client);

        svc.Initialize(null, KeyFilePickupMode.Disabled);

        Assert.Equal(BundleFileState.InUse, StateOf(svc, path));
        Assert.Equal(Tier.Full, acc.Tier);
        Assert.True(acc.IsUnlocked);
        Assert.False(acc.IsDemo);
        Assert.True(acc.Features.ConsultantClaim);
        Assert.Equal(ConsultantTierState.Available, ConsultantTierGate.Decide(true, acc));
        Assert.Equal(ConsultantTierState.NotThisBuild, ConsultantTierGate.Decide(false, acc));
    }

    [Fact]
    public void Signed_bundle_without_the_claim_is_ClaimAbsent()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "CONSULTANT_ABSENT";
        Put("full.aesgcm", BundleFixtureFactory.SignFull(InnerWire(client, consultant: null)));
        var (svc, acc) = Make(client);

        svc.Initialize(null, KeyFilePickupMode.Disabled);

        Assert.Equal(Tier.Full, acc.Tier);
        Assert.False(acc.Features.ConsultantClaim);
        Assert.Equal(ConsultantTierState.ClaimAbsent, ConsultantTierGate.Decide(true, acc));
    }

    // ── I1: forged, unsigned, flipped ────────────────────────────────────────

    [Fact]
    public void Claim_added_under_a_reused_signature_is_refused()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "CONSULTANT_FORGED";
        var signed = BundleFixtureFactory.SignFull(InnerWire(client, consultant: null));
        // The holder of the client key decrypts a plain Full bundle, adds the claim, re-encrypts with the SAME key and
        // keeps the old signature. GCM opens it (the right key made it); the signature does not.
        var m = BundleCrypto.DecryptManifest(signed[BundleEnvelope.HeaderSize..], BundleFixtureFactory.TestKey, Aad(client));
        var forged = Mutate(m, j => j["features"]!["consultant"] = true);
        Assert.True(forged.Features.Consultant);
        var path = Put("forged.aesgcm", Resplice(signed, BundleCrypto.EncryptManifest(forged, BundleFixtureFactory.TestKey, Aad(client))));
        var (svc, acc) = Make(client);

        svc.Initialize(null, KeyFilePickupMode.Disabled);

        Assert.Equal(BundleFileState.BadSignature, StateOf(svc, path));
        Assert.NotEqual(Tier.Full, acc.Tier);
        Assert.False(acc.Features.ConsultantClaim);
        Assert.NotEqual(ConsultantTierState.Available, ConsultantTierGate.Decide(true, acc));
    }

    [Fact]
    public void Claim_signed_by_a_stranger_key_is_refused()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "CONSULTANT_STRANGER";
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = Put("stranger.aesgcm", BundleFixtureFactory.Sign(InnerWire(client, consultant: true), BundleKind.Full, stranger));
        var (svc, acc) = Make(client);

        svc.Initialize(null, KeyFilePickupMode.Disabled);

        Assert.Equal(BundleFileState.BadSignature, StateOf(svc, path));
        Assert.False(acc.Features.ConsultantClaim);
        Assert.NotEqual(ConsultantTierState.Available, ConsultantTierGate.Decide(true, acc));
    }

    [Fact]
    public void Unsigned_v1_bundle_carrying_the_claim_is_refused()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "CONSULTANT_UNSIGNED";
        var path = Put("v1.aesgcm", InnerWire(client, consultant: true));   // the bare v1 SLBN wire, no envelope
        var (svc, acc) = Make(client);

        svc.Initialize(null, KeyFilePickupMode.Disabled);

        Assert.Equal(BundleFileState.Unsigned, StateOf(svc, path));
        Assert.NotEqual(Tier.Full, acc.Tier);
        Assert.False(acc.Features.ConsultantClaim);
        Assert.NotEqual(ConsultantTierState.Available, ConsultantTierGate.Decide(true, acc));
    }

    [Fact]
    public void Claim_removed_or_bytes_flipped_under_the_signature_is_refused()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string client = "CONSULTANT_FLIPPED";
        var signed = BundleFixtureFactory.SignFull(InnerWire(client, consultant: true));

        // (a) one ciphertext byte flipped under the signature.
        var flipped = (byte[])signed.Clone();
        flipped[^1] ^= 0x01;
        var pFlip = Put("flipped.aesgcm", flipped);

        // (b) the claim REMOVED and re-encrypted under the old signature (the downgrade direction).
        var m = BundleCrypto.DecryptManifest(signed[BundleEnvelope.HeaderSize..], BundleFixtureFactory.TestKey, Aad(client));
        var dropped = Mutate(m, j => j["features"]!.AsObject().Remove("consultant"));
        Assert.Null(dropped.Features.Consultant);
        var pDrop = Put("dropped.aesgcm", Resplice(signed, BundleCrypto.EncryptManifest(dropped, BundleFixtureFactory.TestKey, Aad(client))));
        var (svc, acc) = Make(client);

        svc.Initialize(null, KeyFilePickupMode.Disabled);

        Assert.Equal(BundleFileState.BadSignature, StateOf(svc, pFlip));
        Assert.Equal(BundleFileState.BadSignature, StateOf(svc, pDrop));
        Assert.NotEqual(Tier.Full, acc.Tier);
    }

    // ── C-11 (a): the probe input for the old-reader runs ────────────────────

    /// <summary>
    /// Writes <c>consultant-inner.slbn</c>: the inner v1 wire from THIS tree's BundleCrypto.EncryptManifest, with the
    /// fixture key, client and AAD, carrying the claim. The old-reader probes (dev bb3e3c9c = 4696 and 2bc4d725 =
    /// 4612) open these bytes. ARMED by SQLT_CONSULTANT_PROBE_DIR (the orchestrator sets it for the lane-check run);
    /// unarmed it is skipped, so LiveHarnessArmingIlCensusTests holds.
    /// </summary>
    [LiveFact("SQLT_CONSULTANT_PROBE_DIR")]
    public void Probe_bytes_for_the_old_readers()
    {
        var dir = LiveFactAttribute.RequireArmed("SQLT_CONSULTANT_PROBE_DIR");
        var client = BundleFixtureFactory.TestClientName;
        var inner = BundleCrypto.EncryptManifest(
            BundleFixtureFactory.MakeFullManifest(client, consultant: true), BundleFixtureFactory.TestKey, Aad(client));
        Assert.True(BundleCrypto.DecryptManifest(inner, BundleFixtureFactory.TestKey, Aad(client)).Features.Consultant);
        Assert.Contains("\"consultant\":true", Encoding.UTF8.GetString(Plaintext(inner, BundleFixtureFactory.TestKey, Aad(client))),
            StringComparison.Ordinal);

        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "consultant-inner.slbn"), inner);
        File.WriteAllText(Path.Combine(dir, "consultant-inner.txt"),
            $"client={client}\nbuild={BundleFixtureFactory.TestBuildNumber}\nkey=BundleFixtureFactory.TestKey\nsha256={Convert.ToHexString(SHA256.HashData(inner))}\n");
    }
}
