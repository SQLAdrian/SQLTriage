/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Linq;
using System.Security.Cryptography;
using SQLTriage.Data.Services.Licensing.Crypto;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-U4b-5: the production key set is real and literal. It was red by design until H1's key (id a71ec4385185df22,
/// 2026-10-16) replaced the placeholder in BundleEnvelope.ProductionKeys; it goes red again if a placeholder returns.
/// </summary>
public sealed class ProductionBundleKeysTests
{
    [Fact]
    public void Set_is_real_and_literal()
    {
        var set = BundleEnvelope.ProductionKeySet;
        Assert.NotEmpty(set);
        foreach (var key in set)
        {
            Assert.DoesNotContain("<", key.KeyIdHex, StringComparison.Ordinal);
            Assert.DoesNotContain("<", key.SpkiBase64, StringComparison.Ordinal);
            Assert.Matches("^[0-9a-f]{16}$", key.KeyIdHex);
            var spki = Convert.FromBase64String(key.SpkiBase64);
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(spki, out var read);
            Assert.Equal(spki.Length, read);
            Assert.Equal(256, ec.KeySize);
            Assert.Equal(ECCurve.NamedCurves.nistP256.Oid.Value, ec.ExportParameters(false).Curve.Oid.Value);
            Assert.Equal(BundleEnvelope.KeyIdHex(spki), key.KeyIdHex);
            Assert.NotEmpty(key.Allowed);
            // C-17 (lane licence-leases-and-revocation): the EXACT kind set, so a kind cannot be added or dropped
            // silently. Ruling R2: the production key signs leases too.
            Assert.Equal(new[] { BundleKind.Full, BundleKind.Free, BundleKind.Lease }, key.Allowed.OrderBy(k => k).ToArray());
        }
    }
}
