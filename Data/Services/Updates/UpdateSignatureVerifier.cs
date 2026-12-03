/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace SQLTriage.Data.Services.Updates;

/// <summary>
/// Verifies detached signatures over update artifacts (the release ZIP) against a
/// trusted public key embedded in this assembly.
///
/// THREAT MODEL: the auto-updater downloads a ZIP and executes it as a full app
/// replacement. Without authenticity verification, anyone who can influence the bytes
/// (compromised release, DNS, CDN, or a hostile proxy) achieves remote code execution
/// on every install and a pivot into the client's SQL estate. This verifier is the
/// gate: a ZIP is only ever staged/applied if its signature verifies against the
/// embedded public key. <see cref="VerifyFile"/> fails closed on EVERY error path.
///
/// CERT DROP-IN: the trusted key is the embedded resource
/// <c>Resources/update-signing-public.pem</c>. Until the real code-signing certificate
/// is available it ships as a PLACEHOLDER and <see cref="IsTrustedKeyConfigured"/> is
/// false, so verification always fails. To go live: run
/// <c>tools/extract-update-pubkey.ps1 -Thumbprint &lt;sha1&gt;</c> to overwrite the PEM with
/// the real SubjectPublicKeyInfo, rebuild, and sign releases with the matching private key.
/// (The production cert is a Certum cloud/HSM cert — its key cannot be exported, so there
/// is no .pfx; it is selected by thumbprint from Cert:\CurrentUser\My.)
///
/// ⚠ <see cref="LoadEmbeddedTrustedKey"/> decides "is a real key embedded?" with a plain
/// substring search for the PEM header. That makes the placeholder file's WORDING
/// load-bearing: when the placeholder spelled that header out in its own prose,
/// <see cref="IsTrustedKeyConfigured"/> reported TRUE while the placeholder was still in
/// place — the opposite of the contract documented above. (Verification itself still failed
/// closed, so nothing was ever wrongly trusted.) Fixed 2026-07-21 by removing the header
/// string from the placeholder text. If you harden anything here, make this check require a
/// well-formed BEGIN..END block whose body is decodable base64 rather than a bare substring.
/// The verifier auto-detects RSA vs ECDSA from the PEM, so any standard code-signing
/// certificate works without code changes.
///
/// Signature scheme: signature is over SHA-256 of the raw artifact bytes.
///   - RSA: PKCS#1 v1.5 over SHA-256 (signtool / openssl default; widest compatibility)
///   - ECDSA: SHA-256, signature in IEEE-P1363 (r||s) encoding
/// The signing side must match this scheme. The former signer, New-DetachedSignature in publish-release.ps1, is retired
/// with that script for every profile (2026-12-02); the Community binary comes from meta
/// tools/release/New-ReleaseKit.ps1 -Flavour community.
/// </summary>
public sealed class UpdateSignatureVerifier
{
    private const string PublicKeyResourceSuffix = "update-signing-public.pem";
    private const string PemPublicKeyHeader = "-----BEGIN PUBLIC KEY-----";

    // Loaded once; null if no real key is embedded (placeholder or missing).
    private static readonly object _loadLock = new();
    private static bool _loaded;
    private static string? _publicKeyPem;

    /// <summary>
    /// True only if a real PEM public key (SubjectPublicKeyInfo) is embedded. False while
    /// the placeholder is in place — in which case all verification fails closed.
    /// </summary>
    public bool IsTrustedKeyConfigured
    {
        get
        {
            EnsureLoaded();
            return _publicKeyPem != null;
        }
    }

    /// <summary>
    /// Verifies that <paramref name="signaturePath"/> is a valid detached signature over
    /// <paramref name="artifactPath"/> under the embedded trusted public key.
    /// Returns false on ANY problem: no trusted key, missing files, malformed signature,
    /// unknown key type, or signature mismatch. Never throws.
    /// </summary>
    public bool VerifyFile(string artifactPath, string signaturePath)
    {
        try
        {
            EnsureLoaded();
            if (_publicKeyPem == null)
                return false; // placeholder / no trusted key — fail closed
            if (string.IsNullOrWhiteSpace(artifactPath) || !File.Exists(artifactPath))
                return false;
            if (string.IsNullOrWhiteSpace(signaturePath) || !File.Exists(signaturePath))
                return false;

            return VerifySignatureFileBytes(File.ReadAllBytes(artifactPath), File.ReadAllBytes(signaturePath), _publicKeyPem);
        }
        catch
        {
            // Fail closed — a verification path must never throw its way into "trusted".
            return false;
        }
    }

    /// <summary>
    /// Verifies that <paramref name="signatureFileBytes"/> (the CONTENT of a detached signature file:
    /// base64 text or raw binary, exactly as <see cref="VerifyFile"/> reads it from disk) is a valid
    /// signature over <paramref name="artifact"/> under the embedded trusted public key. For callers that
    /// hold the bytes they will USE (U8 C13.7a, the signed script manifest): verifying the same bytes that
    /// are then parsed and persisted closes the gap a temp-file round trip opens. Same key load and same
    /// signature parse as <see cref="VerifyFile"/>. Returns false on ANY problem; never throws.
    /// A safety check (rule 6 surface): decision table in UpdateSignatureVerifierTests.
    /// </summary>
    public bool VerifyBytes(byte[] artifact, byte[] signatureFileBytes)
    {
        try
        {
            EnsureLoaded();
            return VerifySignatureFileBytes(artifact, signatureFileBytes, _publicKeyPem);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The one shared path for <see cref="VerifyFile"/> and <see cref="VerifyBytes(byte[], byte[])"/>: parse
    /// the signature file's bytes, then verify under <paramref name="publicKeyPem"/>. A null key (the
    /// placeholder) is false. Internal/testable with an ephemeral test key; never throws.
    /// </summary>
    internal static bool VerifySignatureFileBytes(byte[]? artifact, byte[]? signatureFileBytes, string? publicKeyPem)
    {
        try
        {
            if (publicKeyPem == null || artifact == null || signatureFileBytes == null)
                return false;
            byte[] signature = ParseSignature(signatureFileBytes);
            if (signature.Length == 0)
                return false;
            return VerifyBytes(artifact, signature, publicKeyPem);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Verifies a signature over <paramref name="artifact"/> using the supplied PEM public
    /// key. Auto-detects RSA vs ECDSA. Internal/testable; production callers use
    /// <see cref="VerifyFile"/> with the embedded key.
    /// </summary>
    internal static bool VerifyBytes(byte[] artifact, byte[] signature, string publicKeyPem)
    {
        // Try RSA first, then ECDSA. ImportFromPem throws if the PEM isn't that key type,
        // so we attempt each and treat exceptions as "not this algorithm".
        if (TryVerifyRsa(artifact, signature, publicKeyPem, out var rsaOk))
            return rsaOk;
        if (TryVerifyEcdsa(artifact, signature, publicKeyPem, out var ecOk))
            return ecOk;
        return false; // unknown / unsupported key type
    }

    private static bool TryVerifyRsa(byte[] artifact, byte[] signature, string pem, out bool result)
    {
        result = false;
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            result = rsa.VerifyData(artifact, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return true; // key WAS RSA; result is authoritative
        }
        catch (CryptographicException)
        {
            return false; // not an RSA key (or import failed) — let caller try ECDSA
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool TryVerifyEcdsa(byte[] artifact, byte[] signature, string pem, out bool result)
    {
        result = false;
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(pem);
            result = ecdsa.VerifyData(artifact, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return true; // key WAS ECDSA; result is authoritative
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Parses a detached signature file's bytes. Accepts either base64 text (with optional
    /// whitespace/newlines) or raw binary. Returns empty on failure.
    /// </summary>
    private static byte[] ParseSignature(byte[] raw)
    {
        // Prefer base64 (what publish-release.ps1 writes). Trim and strip whitespace.
        try
        {
            var text = Encoding.UTF8.GetString(raw).Trim();
            if (text.Length > 0)
            {
                var compact = text
                    .Replace("\r", string.Empty)
                    .Replace("\n", string.Empty)
                    .Replace(" ", string.Empty)
                    .Replace("\t", string.Empty);
                return Convert.FromBase64String(compact);
            }
        }
        catch (FormatException)
        {
            // Not base64 — fall through to treating the bytes as a raw binary signature.
        }

        return raw;
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_loadLock)
        {
            if (_loaded) return;
            _publicKeyPem = LoadEmbeddedTrustedKey();
            _loaded = true;
        }
    }

    /// <summary>
    /// Loads the embedded public-key PEM. Returns null if the resource is missing or is the
    /// placeholder (i.e. does not contain a real "BEGIN PUBLIC KEY" block).
    /// </summary>
    private static string? LoadEmbeddedTrustedKey()
    {
        var asm = Assembly.GetExecutingAssembly();
        var resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(PublicKeyResourceSuffix, StringComparison.OrdinalIgnoreCase));
        if (resName == null)
            return null;

        using var stream = asm.GetManifestResourceStream(resName);
        if (stream == null)
            return null;

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var content = reader.ReadToEnd();

        // The placeholder deliberately lacks a real SubjectPublicKeyInfo PEM block.
        if (!content.Contains(PemPublicKeyHeader, StringComparison.Ordinal))
            return null;

        return content;
    }
}
