/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-L3, cross-repo (C-19): the corpus mint's lease envelopes verify and parse HERE. The vector is the corpus file
/// tools/CorpusEncryptor.Tests/Fixtures/lease-sig-vector-v1.json (corpus 1b056d80), copied byte-identical; the corpus
/// twin is LeaseSignerVectorTests. Pattern: BundleSigVectorTests.Corpus_vector_verifies_and_decrypts.
/// </summary>
public sealed class LeaseSigVectorTests
{
    private static JsonElement Vector()
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName,
            "Tests", "SQLTriage.Tests", "Licensing", "Fixtures", "lease-sig-vector-v1.json");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement;
    }

    [Fact]
    public void Corpus_lease_vector_verifies_and_parses()
    {
        var v = Vector();
        var spki = Convert.FromBase64String(v.GetProperty("spkiBase64").GetString()!);
        Assert.Equal(v.GetProperty("keyIdHex").GetString(), BundleEnvelope.KeyIdHex(spki));
        var keys = new[] { new BundleSigningKey(v.GetProperty("keyIdHex").GetString()!, v.GetProperty("spkiBase64").GetString()!,
            new System.Collections.Generic.HashSet<BundleKind> { BundleKind.Lease }) };

        var leases = v.GetProperty("leases").EnumerateArray().ToList();
        Assert.Equal(new[] { "active", "revoked", "reset" }, leases.Select(l => l.GetProperty("name").GetString()).ToArray());
        foreach (var l in leases)
        {
            var file = Convert.FromBase64String(l.GetProperty("envelopeBase64").GetString()!);
            Assert.Equal(l.GetProperty("sha256").GetString(), Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant());
            Assert.Equal(3, file[6]);   // the signed kind byte: Lease = 3 on both sides
            Assert.True(BundleEnvelope.TryOpenVerified(file, BundleKind.Lease, keys, out var env, out var why), why.ToString());
            Assert.Equal(l.GetProperty("innerJson").GetString(), Encoding.UTF8.GetString(env!.Inner));

            var r = LeaseFileReader.Read("v.lease", file, keys);
            Assert.True(r.IsValid, r.InvalidReason);
            var lease = r.Lease!;
            Assert.Equal(l.GetProperty("licenseId").GetString(), lease.LicenseId);
            Assert.Equal(l.GetProperty("customer").GetString(), lease.Customer);
            Assert.Equal(l.GetProperty("status").GetString() == "revoked" ? LeaseStatus.Revoked : LeaseStatus.Active, lease.Status);
            Assert.Equal(DateTime.Parse(l.GetProperty("issuedUtc").GetString()!, null, System.Globalization.DateTimeStyles.AdjustToUniversal), lease.IssuedUtc);
            Assert.Equal(l.GetProperty("graceHours").GetInt32(), lease.GraceHours);
            Assert.Equal(l.GetProperty("resetClockMark").GetBoolean(), lease.ResetClockMark);

            // A Full or Free open refuses it (INV-L3).
            Assert.False(BundleEnvelope.TryOpenVerified(file, BundleKind.Full, keys, out _, out _));
        }
    }
}
