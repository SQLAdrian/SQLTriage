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
using Xunit.Abstractions;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// M3 stage 3a (lane bundle-licence-seats), cross-repo: the corpus mint's v2 lease envelopes (with a signed covered list)
/// verify and parse HERE. The vector is the corpus file tools/CorpusEncryptor.Tests/Fixtures/lease-sig-vector-v2.json,
/// made by corpus LeaseSignerVectorV2Tests.Generate_the_v2_vector (a throwaway key in memory, switched on only by the
/// SQLT_GEN_LEASE_V2_VECTOR environment variable) and copied byte-identical to
/// Tests/SQLTriage.Tests/Licensing/Fixtures/lease-sig-vector-v2.json. The v1 twin is LeaseSigVectorTests (unchanged).
///
/// <para>Committed 2026-10-28 (fix round 1), byte-identical to the corpus copy (build window 12, sha256
/// f0188c867988505c5dc766d4aef3c598172697e21a5003620f4578cf01b97cff). A missing file is RED, and the key id is pinned to the same
/// value the corpus twin (LeaseSignerVectorV2Tests.CommittedKeyIdHex) pins.</para>
/// </summary>
public sealed class LeaseSigVectorV2Tests
{
    private readonly ITestOutputHelper _out;
    public LeaseSigVectorV2Tests(ITestOutputHelper output) => _out = output;

    internal static string VectorPath => Path.Combine(RawPassedScan.RepoRoot().FullName,
        "Tests", "SQLTriage.Tests", "Licensing", "Fixtures", "lease-sig-vector-v2.json");

    [Fact]
    public void Corpus_v2_lease_vector_verifies_and_parses_with_its_covered_list()
    {
        Assert.True(File.Exists(VectorPath), "the v2 vector is committed: " + VectorPath);
        _out.WriteLine("vector: " + VectorPath);
        var v = JsonDocument.Parse(File.ReadAllText(VectorPath)).RootElement;
        Assert.Equal(2, v.GetProperty("version").GetInt32());
        Assert.Equal("7e3a1c9c752e1147", v.GetProperty("keyIdHex").GetString());   // the corpus twin pins the same key id
        var spki = Convert.FromBase64String(v.GetProperty("spkiBase64").GetString()!);
        Assert.Equal(v.GetProperty("keyIdHex").GetString(), BundleEnvelope.KeyIdHex(spki));
        var keys = new[] { new BundleSigningKey(v.GetProperty("keyIdHex").GetString()!, v.GetProperty("spkiBase64").GetString()!,
            new System.Collections.Generic.HashSet<BundleKind> { BundleKind.Lease }) };

        var leases = v.GetProperty("leases").EnumerateArray().ToList();
        Assert.NotEmpty(leases);
        foreach (var l in leases)
        {
            var name = l.GetProperty("name").GetString()!;
            var file = Convert.FromBase64String(l.GetProperty("envelopeBase64").GetString()!);
            Assert.Equal(l.GetProperty("sha256").GetString(), Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant());
            Assert.Equal(3, file[6]);
            Assert.True(BundleEnvelope.TryOpenVerified(file, BundleKind.Lease, keys, out var env, out var why), why.ToString());
            Assert.Equal(l.GetProperty("innerJson").GetString(), Encoding.UTF8.GetString(env!.Inner));

            var r = LeaseFileReader.Read("v2.lease", file, keys);
            Assert.True(r.IsValid, name + ": " + r.InvalidReason);
            var expected = l.GetProperty("coveredInstances").EnumerateArray()
                .Select(c => (c.GetProperty("fingerprint").GetString()!, c.GetProperty("label").GetString()!)).ToArray();
            Assert.Equal(expected, r.Lease!.CoveredInstances!.Select(c => (c.Fingerprint, c.Label)).ToArray());
            Assert.Equal(l.TryGetProperty("installHost", out var h) ? h.GetString() : null, r.Lease.InstallHost);
            Assert.Equal(l.GetProperty("licenseId").GetString(), r.Lease.LicenseId);
        }
    }

}
