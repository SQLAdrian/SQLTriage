/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using SQLTriage.Data.Services.Licensing;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-8b, the structural half (lane service-first-u8): one parser, <see cref="ManifestDate.Read"/>, serves every
/// manifest expiry. The behavioural half is ManifestExpiryFailClosedTests. Reads product IL and pins no number: it
/// asserts presences, a set and an emptiness (marked [PinsNoProductNumber] for ProductCountGuardCensusTests for that reason).
/// </summary>
[PinsNoProductNumber("pins no number: asserts that the known expiry readers are present, that the offender list is empty, and that "
    + "the one specimen is the whole flagged set.")]
public sealed class ManifestExpiryReadCensusTests
{
    private readonly ITestOutputHelper _out;
    public ManifestExpiryReadCensusTests(ITestOutputHelper output) => _out = output;

    // ── the census (structure, IL) ───────────────────────────────────────────

    /// <summary>
    /// Every IL read of <c>ManifestFeatures.get_LicenseExpiryUtc</c> / <c>get_DemoExpiryUtc</c> in the product assembly
    /// is followed, in the same method, by a call to <see cref="ManifestDate.Read"/>, except
    /// <c>BundleAccessor.get_IsDemo</c> (it counts PRESENCE, by design). Non-vacuous: at least the two known readers are
    /// found, and a specimen compiled here that parses the field with DateTime.TryParse is flagged.
    /// </summary>
    [Fact]
    public void Every_expiry_field_is_read_through_ManifestDate()
    {
        var product = typeof(ManifestDate).Assembly;
        var (readers, offenders) = ExpiryReaders(SessionSafetyAnalyzer.TypesOf(product));
        foreach (var r in readers) _out.WriteLine("reader: " + r);
        readers.Should().Contain(r => r.StartsWith("LicenseService.", StringComparison.Ordinal));
        readers.Should().Contain(r => r.StartsWith("BundleAccessor.", StringComparison.Ordinal) && !r.Contains("get_IsDemo"));
        readers.Should().Contain(r => r.StartsWith("LeaseFileReader.", StringComparison.Ordinal));
        offenders.Should().BeEmpty("every manifest expiry must be read through ManifestDate.Read (INV-8b). Offenders: "
            + string.Join(", ", offenders));

        var (_, specimen) = ExpiryReaders(new[] { typeof(ParsesDirectly) });
        specimen.Should().Equal(new[] { "ManifestExpiryReadCensusTests.Expired" });
    }

    private static readonly MethodInfo ReadMethod = typeof(ManifestDate).GetMethod(nameof(ManifestDate.Read))!;

    private static (List<string> Readers, List<string> Offenders) ExpiryReaders(IEnumerable<Type> types)
    {
        var getters = new[] { nameof(ManifestFeatures.LicenseExpiryUtc), nameof(ManifestFeatures.DemoExpiryUtc) }
            .Select(n => typeof(ManifestFeatures).GetProperty(n)!.GetMethod!)
            // Lane licence-leases-and-revocation (INV-L3): the lease's two signed dates go through the same reader.
            .Concat(new[] { nameof(LeaseDocument.IssuedUtc), nameof(LeaseDocument.NotAfterUtc) }
                .Select(n => typeof(LeaseDocument).GetProperty(n)!.GetMethod!))
            .ToList();
        var readers = new List<string>();
        var offenders = new List<string>();
        foreach (var t in types)
        foreach (var m in I1ConfigStoreAnalyzer.DeclaredMethods(t))
        {
            var il = I1ConfigStoreAnalyzer.IlOf(m);
            if (il is null) continue;
            var ins = SessionSafetyAnalyzer.Decode(il);
            var calls = ins.Select((x, i) => (x, i))
                .Where(p => p.x.Op == OpCodes.Call || p.x.Op == OpCodes.Callvirt)
                .Select(p => (p.i, c: SessionSafetyAnalyzer.Resolve(m.Module, p.x.Token, m)))
                .Where(p => p.c is not null).ToList();
            var reads = calls.Where(p => getters.Any(g => g.MetadataToken == p.c!.MetadataToken && g.Module == p.c.Module)).ToList();
            if (reads.Count == 0) continue;
            var name = SessionSafetyAnalyzer.Root(t).Name + "." + SessionSafetyAnalyzer.OriginName(m);
            if (t == typeof(BundleAccessor) && m.Name == "get_IsDemo") { readers.Add(name + " (presence, exempt)"); continue; }
            readers.Add(name);
            var lastRead = reads.Max(p => p.i);
            if (!calls.Any(p => p.i > lastRead && p.c!.MetadataToken == ReadMethod.MetadataToken && p.c.Module == ReadMethod.Module))
                offenders.Add(name);
        }
        return (readers, offenders);
    }

    private static class ParsesDirectly
    {
        internal static bool Expired(ManifestFeatures f) =>
            DateTime.TryParse(f.DemoExpiryUtc, out var d) && DateTime.UtcNow >= d;
    }
}
