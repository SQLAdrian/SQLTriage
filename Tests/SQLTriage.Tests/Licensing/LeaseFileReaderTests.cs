/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-L3 (lane licence-leases-and-revocation): a lease is verified BEFORE it is parsed, and every JSON rule fails
/// closed. The field set matches the corpus mint's LeaseJson.TryValidate (corpus 1f07157f): exactly eight fields, an
/// extra or duplicate field is invalid, and a revoked lease that also resets the clock is invalid.
/// </summary>
public sealed class LeaseFileReaderTests
{
    private static readonly DateTime I = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime N = new(2027, 4, 1, 0, 0, 0, DateTimeKind.Utc);

    private static string Good => BundleFixtureFactory.LeaseJson("id-1", "ACME", "active", I, N, 168);

    private static LeaseReadResult ReadJson(string json) =>
        LeaseFileReader.Read("t.lease", BundleFixtureFactory.SignLease(json), BundleFixtureFactory.TestSigningKeys);

    [Fact]
    public void A_signed_valid_lease_reads()
    {
        var r = ReadJson(Good);
        Assert.True(r.IsValid, r.InvalidReason);
        var l = r.Lease!;
        Assert.Equal(("id-1", "ACME", LeaseStatus.Active, I, N, 168, false), (l.LicenseId, l.Customer, l.Status, l.IssuedUtc, l.NotAfterUtc, l.GraceHours, l.ResetClockMark));
        Assert.Equal(N.AddHours(168), l.StopsUtc);
        Assert.Equal(DateTimeKind.Utc, l.IssuedUtc.Kind);
        Assert.Matches("^[0-9a-f]{64}$", r.Sha256Hex);
        Assert.True(ReadJson(BundleFixtureFactory.LeaseJson("id-1", "ACME", "revoked", I, N, 0)).IsValid);
        Assert.True(ReadJson(BundleFixtureFactory.LeaseJson("id-1", "ACME", "active", I, N, 720, resetClockMark: true)).IsValid);
    }

    [Theory]
    [InlineData("extra field")]
    [InlineData("duplicate field")]
    [InlineData("missing field")]
    [InlineData("schema")]
    [InlineData("status")]
    [InlineData("status case")]
    [InlineData("blank id")]
    [InlineData("blank customer")]
    [InlineData("date without Z")]
    [InlineData("date with an offset")]
    [InlineData("locale date")]
    [InlineData("grace 721")]
    [InlineData("grace -1")]
    [InlineData("grace string")]
    [InlineData("grace fraction")]
    [InlineData("reset string")]
    [InlineData("ends before issue")]
    [InlineData("ends when issued")]   // g04 (fix brief v3): notAfterUtc == issuedUtc is a zero-length lease
    [InlineData("revoked resets the clock")]
    [InlineData("not an object")]
    [InlineData("not json")]
    public void Every_rule_fails_closed(string shape)
    {
        var g = Good;
        string json = shape switch
        {
            "extra field" => g.TrimEnd('}') + ",\"note\":\"x\"}",
            "duplicate field" => g.TrimEnd('}') + ",\"graceHours\":1}",
            "missing field" => g.Replace(",\"resetClockMark\":false", ""),
            "schema" => g.Replace("sqltriage-lease-v1", "sqltriage-lease-v3"),   // v2 is a real schema since lane bundle-licence-seats
            "status" => g.Replace("\"active\"", "\"paused\""),
            "status case" => g.Replace("\"active\"", "\"Active\""),
            "blank id" => g.Replace("\"id-1\"", "\" \""),
            "blank customer" => g.Replace("\"ACME\"", "\"\""),
            "date without Z" => g.Replace("2026-10-01T00:00:00Z", "2026-10-01T00:00:00"),
            "date with an offset" => g.Replace("2026-10-01T00:00:00Z", "2026-10-01T13:00:00+13:00"),
            "locale date" => g.Replace("2026-10-01T00:00:00Z", "10/01/2026"),
            "grace 721" => g.Replace("\"graceHours\":168", "\"graceHours\":721"),
            "grace -1" => g.Replace("\"graceHours\":168", "\"graceHours\":-1"),
            "grace string" => g.Replace("\"graceHours\":168", "\"graceHours\":\"168\""),
            "grace fraction" => g.Replace("\"graceHours\":168", "\"graceHours\":1.5"),
            "reset string" => g.Replace("\"resetClockMark\":false", "\"resetClockMark\":\"false\""),
            "ends before issue" => BundleFixtureFactory.LeaseJson("id-1", "ACME", "active", N, I, 168),
            "ends when issued" => BundleFixtureFactory.LeaseJson("id-1", "ACME", "active", I, I, 168),
            "revoked resets the clock" => BundleFixtureFactory.LeaseJson("id-1", "ACME", "revoked", I, N, 0, resetClockMark: true),
            "not an object" => "[" + g + "]",
            "not json" => g.Substring(0, g.Length - 3),
            _ => throw new ArgumentException(shape),
        };
        Assert.NotEqual(g, json);
        var r = ReadJson(json);
        Assert.False(r.IsValid, shape);
        Assert.False(string.IsNullOrWhiteSpace(r.InvalidReason));
    }

    [Fact]
    public void Nothing_unsigned_or_mis_kinded_is_read()
    {
        var bytes = Encoding.UTF8.GetBytes(Good);
        Assert.False(LeaseFileReader.Read("t.lease", bytes, BundleFixtureFactory.TestSigningKeys).IsValid);
        // A Full envelope over lease JSON is not a lease.
        var full = BundleFixtureFactory.Sign(bytes, BundleKind.Full, BundleFixtureFactory.TestSigningKey);
        Assert.False(LeaseFileReader.Read("t.lease", full, BundleFixtureFactory.TestSigningKeys).IsValid);
        // A stranger's signature is not SQLDBA's.
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False(LeaseFileReader.Read("t.lease", BundleFixtureFactory.SignLease(Good, stranger), BundleFixtureFactory.TestSigningKeys).IsValid);
        // The production set does not know the test key.
        Assert.False(LeaseFileReader.Read("t.lease", BundleFixtureFactory.SignLease(Good), null).IsValid);
        // A flipped inner byte breaks the signature.
        var flipped = BundleFixtureFactory.SignLease(Good);
        flipped[^3] ^= 0x01;
        Assert.False(LeaseFileReader.Read("t.lease", flipped, BundleFixtureFactory.TestSigningKeys).IsValid);
    }

    [Fact]
    public void ReadFolder_reads_only_lease_files_non_recursively_in_name_order()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sqlt-leasedir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        try
        {
            BundleFixtureFactory.WriteLease(dir, "b.lease", "id-1", "ACME", "active", I, N);
            BundleFixtureFactory.WriteLease(dir, "a.lease", "id-2", "ACME", "active", I, N);
            BundleFixtureFactory.WriteLease(dir, "c.leasex", "id-3", "ACME", "active", I, N);
            BundleFixtureFactory.WriteLease(Path.Combine(dir, "sub"), "d.lease", "id-4", "ACME", "active", I, N);
            File.WriteAllBytes(Path.Combine(dir, "e.lease"), new byte[LeaseFileReader.MaxLeaseFileBytes + 1]);
            var all = LeaseFileReader.ReadFolder(dir, BundleFixtureFactory.TestSigningKeys);
            Assert.Equal(new[] { "a.lease", "b.lease", "e.lease" }, all.Select(r => Path.GetFileName(r.Path)).ToArray());
            Assert.Equal(new[] { true, true, false }, all.Select(r => r.IsValid).ToArray());
            Assert.Empty(LeaseFileReader.ReadFolder(Path.Combine(dir, "missing"), BundleFixtureFactory.TestSigningKeys));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }
}
