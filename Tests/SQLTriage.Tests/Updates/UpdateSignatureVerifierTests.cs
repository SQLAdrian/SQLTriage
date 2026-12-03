/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.IO;
using System.Security.Cryptography;
using System.Text;
using SQLTriage.Data.Services.Updates;

namespace SQLTriage.Tests.Updates;

/// <summary>
/// Tests the update artifact signature verifier. The internal VerifyBytes seam
/// (exposed via InternalsVisibleTo) lets us exercise real RSA/ECDSA verification with
/// ephemeral test keys; the public VerifyFile path is tested against the embedded
/// PLACEHOLDER key, which must fail closed.
/// </summary>
public class UpdateSignatureVerifierTests
{
    private static readonly byte[] Artifact =
        Encoding.UTF8.GetBytes("the quick brown fox jumps over the lazy dog — SQLTriage update payload");

    // ── RSA ──────────────────────────────────────────────────────────────────

    [Fact]
    public void VerifyBytes_RsaValidSignature_ReturnsTrue()
    {
        using var rsa = RSA.Create(3072);
        var pem = rsa.ExportSubjectPublicKeyInfoPem();
        var sig = rsa.SignData(Artifact, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        Assert.True(UpdateSignatureVerifier.VerifyBytes(Artifact, sig, pem));
    }

    [Fact]
    public void VerifyBytes_RsaTamperedArtifact_ReturnsFalse()
    {
        using var rsa = RSA.Create(3072);
        var pem = rsa.ExportSubjectPublicKeyInfoPem();
        var sig = rsa.SignData(Artifact, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var tampered = (byte[])Artifact.Clone();
        tampered[0] ^= 0xFF;

        Assert.False(UpdateSignatureVerifier.VerifyBytes(tampered, sig, pem));
    }

    [Fact]
    public void VerifyBytes_RsaWrongKey_ReturnsFalse()
    {
        using var signer = RSA.Create(3072);
        using var other = RSA.Create(3072);
        var sig = signer.SignData(Artifact, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        Assert.False(UpdateSignatureVerifier.VerifyBytes(Artifact, sig, other.ExportSubjectPublicKeyInfoPem()));
    }

    // ── ECDSA ────────────────────────────────────────────────────────────────

    [Fact]
    public void VerifyBytes_EcdsaValidSignature_ReturnsTrue()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = ecdsa.ExportSubjectPublicKeyInfoPem();
        var sig = ecdsa.SignData(Artifact, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        Assert.True(UpdateSignatureVerifier.VerifyBytes(Artifact, sig, pem));
    }

    [Fact]
    public void VerifyBytes_EcdsaTamperedArtifact_ReturnsFalse()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = ecdsa.ExportSubjectPublicKeyInfoPem();
        var sig = ecdsa.SignData(Artifact, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        var tampered = (byte[])Artifact.Clone();
        tampered[^1] ^= 0x01;

        Assert.False(UpdateSignatureVerifier.VerifyBytes(tampered, sig, pem));
    }

    // ── Malformed inputs ──────────────────────────────────────────────────────

    [Fact]
    public void VerifyBytes_GarbageSignature_ReturnsFalse()
    {
        using var rsa = RSA.Create(3072);
        var pem = rsa.ExportSubjectPublicKeyInfoPem();
        var garbage = new byte[64];
        RandomNumberGenerator.Fill(garbage);

        Assert.False(UpdateSignatureVerifier.VerifyBytes(Artifact, garbage, pem));
    }

    [Fact]
    public void VerifyBytes_NotAKeyPem_ReturnsFalse()
    {
        using var rsa = RSA.Create(3072);
        var sig = rsa.SignData(Artifact, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        Assert.False(UpdateSignatureVerifier.VerifyBytes(Artifact, sig, "not a pem key"));
    }

    // ── VerifyFile (file plumbing) with a real ephemeral key ─────────────────

    [Fact]
    public void VerifyBytes_AcceptsBase64RoundTrip_ThroughFiles()
    {
        // Mirrors what VerifyFile does internally: base64 signature on disk + raw artifact.
        using var rsa = RSA.Create(3072);
        var pem = rsa.ExportSubjectPublicKeyInfoPem();
        var sig = rsa.SignData(Artifact, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var b64 = Convert.ToBase64String(sig);
        var decoded = Convert.FromBase64String(b64.Replace("\n", "").Replace("\r", ""));

        Assert.True(UpdateSignatureVerifier.VerifyBytes(Artifact, decoded, pem));
    }

    // ── Embedded placeholder must fail closed ─────────────────────────────────

    [Fact]
    public void VerifyFile_WithPlaceholderKey_FailsClosed()
    {
        // The build ships a PLACEHOLDER public key until the real cert is dropped in.
        // While that placeholder is embedded, no real key is configured and every
        // verification must fail — the updater is inert by design.
        var verifier = new UpdateSignatureVerifier();

        if (verifier.IsTrustedKeyConfigured)
        {
            // A real key has been dropped in (post-cert). Placeholder-specific assertion
            // no longer applies; nothing to prove here.
            return;
        }

        var tmpZip = Path.GetTempFileName();
        var tmpSig = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(tmpZip, Artifact);
            File.WriteAllText(tmpSig, Convert.ToBase64String(new byte[64]));

            Assert.False(verifier.IsTrustedKeyConfigured);
            Assert.False(verifier.VerifyFile(tmpZip, tmpSig));
        }
        finally
        {
            File.Delete(tmpZip);
            File.Delete(tmpSig);
        }
    }

    [Fact]
    public void VerifyFile_MissingFiles_ReturnsFalse()
    {
        var verifier = new UpdateSignatureVerifier();
        Assert.False(verifier.VerifyFile("does-not-exist.zip", "does-not-exist.sig"));
    }

    // ── VerifyBytes(artifact, signatureFileBytes) (U8 C13.7a, SB-24 (i)): rule 6 surface ─────
    // The signed script manifest is verified over the bytes it then parses and persists. The public
    // instance method and VerifyFile share ONE path, VerifySignatureFileBytes (same key load, same
    // base64-or-raw signature parse). Its whole input space, as a decision table:

    public enum SigForm { Base64, Base64Wrapped, Raw, Garbage, Empty, Null }
    public enum KeyForm { Signer, Other, NotAPem, Null }
    public enum ArtifactForm { Signed, Tampered, Empty, Null }

    [Theory]
    [InlineData(SigForm.Base64, KeyForm.Signer, ArtifactForm.Signed, true)]
    [InlineData(SigForm.Base64Wrapped, KeyForm.Signer, ArtifactForm.Signed, true)]
    [InlineData(SigForm.Raw, KeyForm.Signer, ArtifactForm.Signed, true)]
    [InlineData(SigForm.Base64, KeyForm.Signer, ArtifactForm.Tampered, false)]
    [InlineData(SigForm.Base64, KeyForm.Signer, ArtifactForm.Empty, false)]
    [InlineData(SigForm.Base64, KeyForm.Signer, ArtifactForm.Null, false)]
    [InlineData(SigForm.Base64, KeyForm.Other, ArtifactForm.Signed, false)]
    [InlineData(SigForm.Base64, KeyForm.NotAPem, ArtifactForm.Signed, false)]
    [InlineData(SigForm.Base64, KeyForm.Null, ArtifactForm.Signed, false)]
    [InlineData(SigForm.Raw, KeyForm.Other, ArtifactForm.Signed, false)]
    [InlineData(SigForm.Garbage, KeyForm.Signer, ArtifactForm.Signed, false)]
    [InlineData(SigForm.Empty, KeyForm.Signer, ArtifactForm.Signed, false)]
    [InlineData(SigForm.Null, KeyForm.Signer, ArtifactForm.Signed, false)]
    public void VerifySignatureFileBytes_decision_table(SigForm sigForm, KeyForm keyForm, ArtifactForm artifactForm, bool expected)
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var raw = signer.SignData(Artifact, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var b64 = Convert.ToBase64String(raw);

        byte[]? sigFile = sigForm switch
        {
            SigForm.Base64 => Encoding.ASCII.GetBytes(b64),
            SigForm.Base64Wrapped => Encoding.ASCII.GetBytes(" " + b64[..20] + "\r\n" + b64[20..40] + "\n\t" + b64[40..] + "\r\n"),
            SigForm.Raw => raw,
            SigForm.Garbage => Encoding.ASCII.GetBytes("not a signature at all"),
            SigForm.Empty => Array.Empty<byte>(),
            _ => null,
        };
        string? pem = keyForm switch
        {
            KeyForm.Signer => signer.ExportSubjectPublicKeyInfoPem(),
            KeyForm.Other => other.ExportSubjectPublicKeyInfoPem(),
            KeyForm.NotAPem => "not a pem key",
            _ => null,
        };
        byte[]? artifact = artifactForm switch
        {
            ArtifactForm.Signed => Artifact,
            ArtifactForm.Tampered => Artifact.Select((b, i) => i == 0 ? (byte)(b ^ 0xFF) : b).ToArray(),
            ArtifactForm.Empty => Array.Empty<byte>(),
            _ => null,
        };

        Assert.Equal(expected, UpdateSignatureVerifier.VerifySignatureFileBytes(artifact, sigFile, pem));
    }

    [Fact]
    public void VerifyBytes_with_the_embedded_placeholder_key_refuses_a_valid_signature()
    {
        var verifier = new UpdateSignatureVerifier();
        if (verifier.IsTrustedKeyConfigured)
            return; // a real key is embedded; the placeholder-specific claim no longer applies

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var sigFile = Encoding.ASCII.GetBytes(Convert.ToBase64String(
            key.SignData(Artifact, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)));

        // The same bytes verify under the signer's own key, so the refusal below is the key's doing.
        Assert.True(UpdateSignatureVerifier.VerifySignatureFileBytes(Artifact, sigFile, key.ExportSubjectPublicKeyInfoPem()));
        Assert.False(verifier.VerifyBytes(Artifact, sigFile));
    }

    [Fact]
    public void VerifyBytes_never_throws_on_null_input()
    {
        var verifier = new UpdateSignatureVerifier();
        Assert.False(verifier.VerifyBytes(null!, null!));
        Assert.False(verifier.VerifyBytes(Artifact, null!));
    }
}
