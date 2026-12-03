/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;

namespace SQLTriage.Tests.Licensing.Fixtures;

/// <summary>
/// Produces in-process test bundles using the SQLTriage-side BundleCrypto.
/// Used by LicenseServiceTests to create .aesgcm fixtures in a temp directory.
///
/// NEVER_USE_IN_PROD: These keys and bundles are for testing only.
/// </summary>
public static class BundleFixtureFactory
{
    // Fixed 32-byte test key — deterministic, never used in production
    public static readonly byte[] TestKey = new byte[]
    {
        0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08,
        0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x10,
        0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18,
        0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F, 0x20
    };

    public const string TestClientName = "TEST_CLIENT_NEVER_PROD";
    public const int TestBuildNumber = 1903;

    // Free tier zero key — matches LicenseService.FreeKey exactly
    public static readonly byte[] FreeKey = new byte[BundleCrypto.KeySize];

    /// <summary>Creates a Full-tier test manifest with minimal corpus + files.</summary>
    /// <param name="licenseExpiryUtc">B1: ISO-8601 UTC license expiry; null = perpetual.</param>
    /// <param name="licenseId">B2: opaque per-issue license id; null = unidentified.</param>
    /// <param name="createdUtc">
    /// The AUTHENTICATED mint date. Default keeps the long-standing fixture value, so every existing
    /// caller is byte-for-byte unchanged. Overridden by the bundle-precedence tests, which need two
    /// bundles that differ ONLY in this field.
    /// </param>
    /// <param name="consultant">The signed Consultant claim; null (default) = omitted from the wire.</param>
    public static BundleManifest MakeFullManifest(
        string clientName = TestClientName,
        string? licenseExpiryUtc = null,
        string? licenseId = null,
        string createdUtc = "2026-05-23T00:00:00Z",
        bool? consultant = null,
        bool? leaseRequired = null)
    {
        return new BundleManifest
        {
            BundleVersion = 1,
            BuildNumber = TestBuildNumber,
            CreatedUtc = createdUtc,
            ClientName = clientName,
            Tier = "Full",
            Features = new ManifestFeatures
            {
                RagEnabled = true,
                SpBlitzImport = true,
                FullCorpus = true,
                CheckIds = new List<int>(),  // empty = all checks permitted on Full tier
                LicenseExpiryUtc = licenseExpiryUtc,
                LicenseId = licenseId,
                // The Consultant claim (wire name "consultant"; 3-site contract, LicenseFieldContractTests).
                // Default null = omitted, so every existing caller's manifest is unchanged.
                Consultant = consultant,
                // features.leaseRequired (lane licence-leases-and-revocation). Default null = omitted (legacy).
                LeaseRequired = leaseRequired
            },
            Files = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Config/control_mappings.json"] = "{\"test\":true}",
                ["Config/governance-weights.json"] = "{\"test\":true}",
            },
            Corpus = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["check_001_test.yaml"] = "id: 1\ntitle: Test Check",
                ["check_001_test.sql"] = "SELECT 1 AS Result",
                ["check_002_test.yaml"] = "id: 2\ntitle: Test Check 2",
            }
        };
    }

    /// <summary>Creates a Free-tier test manifest.</summary>
    public static BundleManifest MakeFreeManifest()
    {
        return new BundleManifest
        {
            BundleVersion = 1,
            BuildNumber = TestBuildNumber,
            CreatedUtc = "2026-05-23T00:00:00Z",
            ClientName = "FREE",
            Tier = "Free",
            Features = new ManifestFeatures
            {
                RagEnabled = false,
                SpBlitzImport = true,
                FullCorpus = false,
                CheckIds = new List<int> { 1, 2, 3 }
            },
            Files = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Config/control_mappings.json"] = "{\"free\":true}",
            },
            Corpus = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["check_001_test.yaml"] = "id: 1\ntitle: Free Check",
                ["check_001_test.sql"] = "SELECT 1 AS Result",
            }
        };
    }

    /// <summary>
    /// Writes a Full-tier .aesgcm bundle to <paramref name="dir"/> and returns the file path.
    /// </summary>
    public static string WriteFullBundle(string dir, string? clientName = null, byte[]? key = null,
        string? licenseExpiryUtc = null, string? licenseId = null, bool? leaseRequired = null,
        string createdUtc = "2026-05-23T00:00:00Z", string fileName = "test-bundle.aesgcm")
    {
        clientName ??= TestClientName;
        key ??= TestKey;

        var manifest = MakeFullManifest(clientName, licenseExpiryUtc, licenseId, createdUtc, leaseRequired: leaseRequired);
        var aad = AadBuilder.Build(clientName, "Full", 1, TestBuildNumber);
        var wireBytes = SignFull(BundleCrypto.EncryptManifest(manifest, key, aad));

        var path = Path.Combine(dir, fileName);
        File.WriteAllBytes(path, wireBytes);
        return path;
    }

    /// <summary>
    /// <see cref="WriteFullBundle"/> with the file NAME chosen by the caller.
    ///
    /// <para>Key-file pickup pairs a bundle to its key file by exact base name
    /// (<c>X.aesgcm</c> ↔ <c>X.key.txt</c>) and orders several pairs by
    /// <see cref="StringComparer.Ordinal"/> on the path, so a suite that exercises pairing and
    /// precedence needs two bundles whose names differ. The single fixed name above cannot express
    /// either. Same crypto, same manifest, same AAD — only the file name moves.</para>
    /// </summary>
    public static string WriteFullBundleNamed(
        string dir, string fileName, string? clientName = null, byte[]? key = null,
        string? licenseExpiryUtc = null, string createdUtc = "2026-05-23T00:00:00Z")
    {
        clientName ??= TestClientName;
        key ??= TestKey;

        var manifest = MakeFullManifest(clientName, licenseExpiryUtc, licenseId: null, createdUtc: createdUtc);
        var aad = AadBuilder.Build(clientName, "Full", 1, TestBuildNumber);
        var wireBytes = SignFull(BundleCrypto.EncryptManifest(manifest, key, aad));

        var path = Path.Combine(dir, fileName);
        File.WriteAllBytes(path, wireBytes);
        return path;
    }

    /// <summary>
    /// Writes the Free-tier bundle to <paramref name="dir"/> and returns the path.
    /// Matches the LicenseService's expected path: Config/free-bundle.dat
    /// Uses the HARDENED FreeBundleCodec format (derived key + generation rotation) — the legacy
    /// zero-key format is no longer produced or accepted.
    /// </summary>
    public static string WriteFreeBundle(string dir)
    {
        var manifest = MakeFreeManifest();
        var wireBytes = SignFree(FreeBundleCodec.Pack(manifest));

        // LicenseService looks in Config sub-dir first, then install dir directly
        var configDir = Path.Combine(dir, "Config");
        Directory.CreateDirectory(configDir);
        var path = Path.Combine(configDir, "free-bundle.dat");
        File.WriteAllBytes(path, wireBytes);
        return path;
    }

    // ── Signing (lane licence-bundle-signing, E-D6) ─────────────────────────────────────────────

    /// <summary>A P-256 key made fresh per test run. Never a production key; its private half never leaves memory.</summary>
    public static readonly ECDsa TestSigningKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>The pinned set holding <see cref="TestSigningKey"/> (Full and Free). Every LicenseService a test builds
    /// over these fixtures sets <c>SigningKeysForTests</c> to this.</summary>
    /// <summary>TestSigningKey pinned for {Full, Free, Lease} (lane licence-leases-and-revocation). A test that needs a
    /// key without Lease uses PinFor(key, Full, Free).</summary>
    public static readonly IReadOnlyList<BundleSigningKey> TestSigningKeys =
        new[] { PinFor(TestSigningKey, BundleKind.Full, BundleKind.Free, BundleKind.Lease) };

    /// <summary>The lease JSON (schema sqltriage-lease-v1) with every field, in the mint's order and date format.</summary>
    public static string LeaseJson(string licenseId, string customer, string status, DateTime issuedUtc,
        DateTime notAfterUtc, int graceHours = 168, bool resetClockMark = false) =>
        "{\"schema\":\"sqltriage-lease-v1\",\"licenseId\":\"" + licenseId + "\",\"customer\":\"" + customer
        + "\",\"status\":\"" + status + "\",\"issuedUtc\":\"" + Iso(issuedUtc) + "\",\"notAfterUtc\":\"" + Iso(notAfterUtc)
        + "\",\"graceHours\":" + graceHours + ",\"resetClockMark\":" + (resetClockMark ? "true" : "false") + "}";

    /// <summary>
    /// A v2 lease JSON (lane bundle-licence-seats, M3 stage 3a): the v1 fields in the mint's order, then coveredInstances
    /// exactly as given (NOT sorted here, so a test can build an unsorted list), then installHost when given. Values are
    /// written raw: pass only JSON-safe text.
    /// </summary>
    public static string LeaseJsonV2(string licenseId, string customer, string status, DateTime issuedUtc,
        DateTime notAfterUtc, IEnumerable<(string Fingerprint, string Label)> covered, string? installHost = null,
        int graceHours = 168, bool resetClockMark = false)
    {
        var v1 = LeaseJson(licenseId, customer, status, issuedUtc, notAfterUtc, graceHours, resetClockMark)
            .Replace("sqltriage-lease-v1", "sqltriage-lease-v2");
        var list = string.Join(",", covered.Select(c => "{\"fingerprint\":\"" + c.Fingerprint + "\",\"label\":\"" + c.Label + "\"}"));
        return v1.TrimEnd('}') + ",\"coveredInstances\":[" + list + "]"
            + (installHost is null ? "" : ",\"installHost\":\"" + installHost + "\"") + "}";
    }

    /// <summary>A 64-lower-hex fingerprint derived from <paramref name="seed"/> (SHA-256 of its UTF-8), for v2 fixtures.</summary>
    public static string FingerprintOf(string seed) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed))).ToLowerInvariant();

    /// <summary>Writes a signed lease file over <paramref name="json"/> into <paramref name="dir"/>.</summary>
    public static string WriteLeaseJson(string dir, string fileName, string json)
    {
        var path = Path.Combine(dir, fileName);
        File.WriteAllBytes(path, SignLease(json));
        return path;
    }

    public static string Iso(DateTime utc) =>
        utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A signed Lease envelope over <paramref name="json"/>, signed by TestSigningKey (or <paramref name="key"/>).</summary>
    public static byte[] SignLease(string json, ECDsa? key = null) =>
        Sign(System.Text.Encoding.UTF8.GetBytes(json), BundleKind.Lease, key ?? TestSigningKey);

    /// <summary>Writes a signed lease file <paramref name="fileName"/> into <paramref name="dir"/>.</summary>
    public static string WriteLease(string dir, string fileName, string licenseId, string customer, string status,
        DateTime issuedUtc, DateTime notAfterUtc, int graceHours = 168, bool resetClockMark = false)
    {
        var path = Path.Combine(dir, fileName);
        File.WriteAllBytes(path, SignLease(LeaseJson(licenseId, customer, status, issuedUtc, notAfterUtc, graceHours, resetClockMark)));
        return path;
    }

    /// <summary>A pinned-key entry for <paramref name="key"/>, allowed to sign <paramref name="allowed"/> (default both).</summary>
    public static BundleSigningKey PinFor(ECDsa key, params BundleKind[] allowed)
    {
        var spki = key.ExportSubjectPublicKeyInfo();
        var id = Convert.ToHexString(SHA256.HashData(spki).AsSpan(0, 8)).ToLowerInvariant();
        return new BundleSigningKey(id, Convert.ToBase64String(spki),
            new HashSet<BundleKind>(allowed.Length == 0 ? new[] { BundleKind.Full, BundleKind.Free } : allowed));
    }

    /// <summary>Wraps a v1 SLBN wire in a v2 envelope signed by <see cref="TestSigningKey"/>.</summary>
    public static byte[] SignFull(byte[] inner) => Sign(inner, BundleKind.Full, TestSigningKey);

    /// <summary>Wraps a free frame in a v2 envelope signed by <see cref="TestSigningKey"/>.</summary>
    public static byte[] SignFree(byte[] inner) => Sign(inner, BundleKind.Free, TestSigningKey);

    /// <summary>
    /// The test-side signer. It builds the envelope and the signed message ITSELF (layout and domain prefix spelled out
    /// here, not borrowed from BundleEnvelope), so a product change to either goes red against it.
    /// </summary>
    public static byte[] Sign(byte[] inner, BundleKind kind, ECDsa key)
    {
        var spki = key.ExportSubjectPublicKeyInfo();
        var keyId = SHA256.HashData(spki).AsSpan(0, 8).ToArray();
        var file = new byte[80 + inner.Length];
        "SLBN"u8.CopyTo(file);
        file[4] = 2; file[5] = 0;          // u16 LE envelope version 2
        file[6] = (byte)kind;
        file[7] = 0;
        keyId.CopyTo(file, 8);
        inner.CopyTo(file, 80);
        var prefix = "SQLTriage-bundle-sig-v1\0"u8.ToArray();
        var msg = new byte[prefix.Length + 16 + inner.Length];
        prefix.CopyTo(msg, 0);
        Array.Copy(file, 0, msg, prefix.Length, 16);
        inner.CopyTo(msg, prefix.Length + 16);
        var sig = key.SignData(msg, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        sig.CopyTo(file, 16);
        return file;
    }

    /// <summary>The old, UNSIGNED v1 Full bundle (what every bundle was before this lane), for refusal tests.</summary>
    public static string WriteUnsignedFullBundle(string dir, string fileName = "unsigned-bundle.aesgcm")
    {
        var manifest = MakeFullManifest(TestClientName);
        var aad = AadBuilder.Build(TestClientName, "Full", 1, TestBuildNumber);
        var path = Path.Combine(dir, fileName);
        File.WriteAllBytes(path, BundleCrypto.EncryptManifest(manifest, TestKey, aad));
        return path;
    }
}
