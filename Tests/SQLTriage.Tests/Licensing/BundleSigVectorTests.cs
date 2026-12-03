/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// The ONE committed vector that holds the mint side (corpus BundleSignerVectorTests) and the app side (here) in step
/// (INV-U4b-6, plan E-D8). Fixtures/bundle-sig-vector-v1.json is a BYTE-IDENTICAL copy of the corpus file
/// tools/CorpusEncryptor.Tests/Fixtures/bundle-sig-vector-v1.json at corpus lane tip adf1f85c (sha256 2c696113...,
/// git blob 51561813...). The source SHA is recorded here, not in the file, because a comment would change its bytes.
/// A CI test cannot see the corpus, so the gate checks the two hashes are equal.
/// </summary>
public sealed class BundleSigVectorTests
{
    private static JsonElement Vector()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName,
            "Tests", "SQLTriage.Tests", "Licensing", "Fixtures", "bundle-sig-vector-v1.json");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement;
    }

    private static BundleSigningKey VectorKey(JsonElement v) =>
        new(v.GetProperty("keyIdHex").GetString()!, v.GetProperty("spkiBase64").GetString()!,
            new System.Collections.Generic.HashSet<BundleKind> { BundleKind.Full, BundleKind.Free });

    [Fact]
    public void Corpus_vector_verifies_and_decrypts()
    {
        var v = Vector();
        var spki = Convert.FromBase64String(v.GetProperty("spkiBase64").GetString()!);
        Assert.Equal(v.GetProperty("keyIdHex").GetString(), BundleEnvelope.KeyIdHex(spki));
        var keys = new[] { VectorKey(v) };

        // Full: the mint's envelope verifies here and its inner decrypts with the app's own codec.
        var full = v.GetProperty("full");
        var fullFile = Convert.FromBase64String(full.GetProperty("envelopeBase64").GetString()!);
        Assert.Equal(full.GetProperty("sha256").GetString(), Convert.ToHexString(SHA256.HashData(fullFile)).ToLowerInvariant());
        Assert.True(BundleEnvelope.TryOpenVerified(fullFile, BundleKind.Full, keys, out var fenv, out var fwhy), fwhy.ToString());
        var aad = AadBuilder.Build(v.GetProperty("client").GetString()!, "Full",
            v.GetProperty("aadBundleVersion").GetInt32(), v.GetProperty("aadBuildNumber").GetInt32());
        var clientKey = Convert.FromBase64String(v.GetProperty("clientKeyBase64").GetString()!);
        var fb = VerifiedBundle.Open(fenv!, inner => BundleCrypto.DecryptManifest(inner, clientKey, aad));
        Assert.Equal(Tier.Full, fb.Tier);
        Assert.Equal(full.GetProperty("tier").GetString(), fb.Manifest.Tier);
        Assert.Equal(full.GetProperty("licenseId").GetString(), fb.Manifest.Features.LicenseId);

        // Free: the mint's free frame is generation 2, which is THIS app's generation (E-D9), so it opens unforced.
        var free = v.GetProperty("free");
        var freeFile = Convert.FromBase64String(free.GetProperty("envelopeBase64").GetString()!);
        Assert.Equal(free.GetProperty("sha256").GetString(), Convert.ToHexString(SHA256.HashData(freeFile)).ToLowerInvariant());
        Assert.True(BundleEnvelope.TryOpenVerified(freeFile, BundleKind.Free, keys, out var genv, out var gwhy), gwhy.ToString());
        Assert.Equal(free.GetProperty("generation").GetInt32(), FreeBundleCodec.Generation);
        int gen = 0;
        var gb = VerifiedBundle.Open(genv!, inner => FreeBundleCodec.Unpack(inner, out gen));
        Assert.Equal(free.GetProperty("generation").GetInt32(), gen);
        Assert.Equal(Tier.Free, gb.Tier);
        Assert.Equal(free.GetProperty("tier").GetString(), gb.Manifest.Tier);

        // And the domain prefix is part of what was signed: one edited byte anywhere is a refusal.
        var edited = (byte[])fullFile.Clone();
        edited[edited.Length / 2] ^= 0x01;
        Assert.False(BundleEnvelope.TryOpenVerified(edited, BundleKind.Full, keys, out _, out var ewhy));
        Assert.Equal(BundleEnvelopeRefusal.BadSignature, ewhy);
    }

    [Fact]
    public void Vector_key_is_not_a_production_key()
    {
        var v = Vector();
        var id = v.GetProperty("keyIdHex").GetString()!;
        Assert.DoesNotContain(BundleEnvelope.ProductionKeySet,
            k => string.Equals(k.KeyIdHex, id, StringComparison.OrdinalIgnoreCase));
        // And with the production set the vector is refused as an unknown key, the way a throwaway key is.
        var fullFile = Convert.FromBase64String(v.GetProperty("full").GetProperty("envelopeBase64").GetString()!);
        Assert.False(BundleEnvelope.TryOpenVerified(fullFile, BundleKind.Full, out _, out var why));
        Assert.Equal(BundleEnvelopeRefusal.UnknownKey, why);
    }
}
