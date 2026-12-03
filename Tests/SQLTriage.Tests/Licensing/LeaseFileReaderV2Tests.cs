/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// M3 stage 3a (lane bundle-licence-seats): the reader accepts v1 and v2 leases. v2 (sqltriage-lease-v2) is closed: the
/// eight v1 fields, coveredInstances (1..500 of exactly fingerprint = 64 lower hex and label = 1..128, not blank; sorted,
/// no fingerprint twice) and an optional installHost. Every other shape is invalid with a reason. A v1 lease reads with
/// CoveredInstances null. The same rules live in the corpus mint (LeaseJson.TryValidate; corpus LeaseJsonV2Tests).
/// Nothing decides on the list in stage 3a: a v2 lease grants exactly as a v1 lease does (R3).
/// </summary>
public sealed class LeaseFileReaderV2Tests : IDisposable
{
    private static readonly DateTime I = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime N = new(2027, 4, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly string FpA = BundleFixtureFactory.FingerprintOf("a");
    private static readonly string FpB = BundleFixtureFactory.FingerprintOf("b");

    private static IEnumerable<(string, string)> Sorted(params (string Fp, string Label)[] xs) =>
        xs.OrderBy(x => x.Fp, StringComparer.Ordinal).Select(x => (x.Fp, x.Label));

    private static string Good(string? host = "HOST-01") =>
        BundleFixtureFactory.LeaseJsonV2("id-1", "ACME", "active", I, N, Sorted((FpA, "SQL-A"), (FpB, "SQL-B")), host);

    private static LeaseReadResult ReadJson(string json) =>
        LeaseFileReader.Read("t.lease", BundleFixtureFactory.SignLease(json), BundleFixtureFactory.TestSigningKeys);

    private readonly LeaseHarness _h = new();
    public void Dispose() => _h.Dispose();

    [Fact]
    public void A_v2_lease_reads_with_its_sorted_covered_list_and_host()
    {
        var r = ReadJson(Good());
        Assert.True(r.IsValid, r.InvalidReason);
        var l = r.Lease!;
        Assert.Equal(("id-1", "ACME", LeaseStatus.Active, I, N, 168), (l.LicenseId, l.Customer, l.Status, l.IssuedUtc, l.NotAfterUtc, l.GraceHours));
        Assert.Equal(Sorted((FpA, "SQL-A"), (FpB, "SQL-B")).Select(x => x.Item1).ToArray(), l.CoveredInstances!.Select(c => c.Fingerprint).ToArray());
        Assert.Equal("HOST-01", l.InstallHost);
        // installHost is optional.
        var noHost = ReadJson(Good(host: null));
        Assert.True(noHost.IsValid, noHost.InvalidReason);
        Assert.Null(noHost.Lease!.InstallHost);
    }

    [Fact]
    public void A_v1_lease_reads_with_no_covered_list()
    {
        var r = ReadJson(BundleFixtureFactory.LeaseJson("id-1", "ACME", "active", I, N, 168));
        Assert.True(r.IsValid, r.InvalidReason);
        Assert.Null(r.Lease!.CoveredInstances);
        Assert.Null(r.Lease.InstallHost);
    }

    public static IEnumerable<object[]> BadShapes()
    {
        string V2(IEnumerable<(string, string)> covered, string? host = null) =>
            BundleFixtureFactory.LeaseJsonV2("id-1", "ACME", "active", I, N, covered, host);
        var many = Enumerable.Range(0, 501).Select(i => (BundleFixtureFactory.FingerprintOf("n" + i), "L" + i))
                             .OrderBy(x => x.Item1, StringComparer.Ordinal).ToList();
        yield return new object[] { "0 entries", V2(Array.Empty<(string, string)>()) };
        yield return new object[] { "501 entries", V2(many) };
        yield return new object[] { "upper-case fingerprint", V2(new[] { (FpA.ToUpperInvariant(), "SQL-A") }) };
        yield return new object[] { "63-character fingerprint", V2(new[] { (FpA[..63], "SQL-A") }) };
        yield return new object[] { "fingerprint with a trailing newline", V2(new[] { (FpA + "\\n", "SQL-A") }) };
        yield return new object[] { "non-hex fingerprint", V2(new[] { ("g" + FpA[1..], "SQL-A") }) };
        yield return new object[] { "blank label", V2(new[] { (FpA, " ") }) };
        yield return new object[] { "empty label", V2(new[] { (FpA, "") }) };
        yield return new object[] { "129-character label", V2(new[] { (FpA, new string('x', 129)) }) };
        yield return new object[] { "duplicate fingerprint", V2(new[] { (FpA, "SQL-A"), (FpA, "SQL-A2") }) };
        yield return new object[] { "unsorted", V2(Sorted((FpA, "SQL-A"), (FpB, "SQL-B")).Reverse()) };
        yield return new object[] { "blank installHost", V2(new[] { (FpA, "SQL-A") }, " ") };
        yield return new object[] { "unknown root field", Good().TrimEnd('}') + ",\"note\":\"x\"}" };
        yield return new object[] { "unknown entry field", Good().Replace("\"label\":\"SQL-A\"", "\"label\":\"SQL-A\",\"port\":1433") };
        yield return new object[] { "entry without a label", Good().Replace(",\"label\":\"SQL-A\"", "") };
        yield return new object[] { "list not an array", Good().Replace("\"coveredInstances\":[", "\"coveredInstances\":{\"x\":[").Replace("],\"installHost\"", "]},\"installHost\"") };
        yield return new object[] { "no list", BundleFixtureFactory.LeaseJson("id-1", "ACME", "active", I, N, 168).Replace("sqltriage-lease-v1", "sqltriage-lease-v2") };
        yield return new object[] { "a v1 lease carrying a list", Good().Replace("sqltriage-lease-v2", "sqltriage-lease-v1") };
        yield return new object[] { "schema v3", Good().Replace("sqltriage-lease-v2", "sqltriage-lease-v3") };
    }

    [Theory]
    [MemberData(nameof(BadShapes))]
    public void Every_v2_rule_fails_closed_with_a_reason(string shape, string json)
    {
        var r = ReadJson(json);
        Assert.False(r.IsValid, shape);
        Assert.False(string.IsNullOrWhiteSpace(r.InvalidReason), shape);
    }

    [Fact]
    public void The_edges_of_the_list_are_accepted_and_a_500_entry_lease_reads_from_a_folder()
    {
        var one = ReadJson(BundleFixtureFactory.LeaseJsonV2("id-1", "ACME", "active", I, N, new[] { (FpA, new string('x', 128)) }));
        Assert.True(one.IsValid, one.InvalidReason);

        var full = Enumerable.Range(0, 500).Select(i => (BundleFixtureFactory.FingerprintOf("n" + i), new string('y', 128)))
                             .OrderBy(x => x.Item1, StringComparer.Ordinal).ToList();
        var json = BundleFixtureFactory.LeaseJsonV2("id-1", "ACME", "active", I, N, full, "HOST-01");
        var dir = Path.Combine(Path.GetTempPath(), "sqlt-v2lease-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            BundleFixtureFactory.WriteLeaseJson(dir, "big.lease", json);
            Assert.True(new FileInfo(Path.Combine(dir, "big.lease")).Length > 64 * 1024, "the 500-entry lease is bigger than the old 64 KB ceiling");
            var read = LeaseFileReader.ReadFolder(dir, BundleFixtureFactory.TestSigningKeys).Single();
            Assert.True(read.IsValid, read.InvalidReason);
            Assert.Equal(500, read.Lease!.CoveredInstances!.Count);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    /// <summary>The covered set of the DECIDING lease reaches ILicenceLeaseStatus; a v1 lease leaves it null. Nothing
    /// decides on it: the v2 lease grants Full exactly as the v1 lease does (R3).</summary>
    [Fact]
    public void A_v2_lease_publishes_its_covered_list_through_the_lease_status()
    {
        var t0 = LeaseHarness.T0;
        _h.Bundle();
        BundleFixtureFactory.WriteLeaseJson(_h.InstallDir, "a.lease", BundleFixtureFactory.LeaseJsonV2(
            LeaseHarness.Id, LeaseHarness.Client, "active", t0.AddDays(-30), t0.AddDays(150), Sorted((FpA, "SQL-A"), (FpB, "SQL-B"))));
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();

        Assert.True(LeaseHarness.IsFull(acc));
        var covered = ((ILicenceLeaseStatus)svc).CoveredInstances;
        Assert.NotNull(covered);
        Assert.Equal(Sorted((FpA, "SQL-A"), (FpB, "SQL-B")).Select(x => x.Item1).ToArray(), covered!.Select(c => c.Fingerprint).ToArray());
    }

    [Fact]
    public void A_v1_lease_grants_the_same_and_publishes_no_covered_list()
    {
        var t0 = LeaseHarness.T0;
        _h.Bundle();
        _h.Lease("a.lease", "active", t0.AddDays(-30), t0.AddDays(150));
        _h.SaveKey();
        var (svc, acc, _) = _h.Boot();

        Assert.True(LeaseHarness.IsFull(acc));
        Assert.Null(((ILicenceLeaseStatus)svc).CoveredInstances);
    }
}
