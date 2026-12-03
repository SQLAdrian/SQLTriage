/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Tests.Licensing.Fixtures;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-U4b-1/2 at the verifier itself (lane licence-bundle-signing, plan U4b section 6). Every envelope here is built by
/// the TEST-side signer (BundleFixtureFactory.Sign), which spells the layout and the domain prefix out on its own, so a
/// product change to either reads red here.
/// </summary>
public sealed class BundleEnvelopeTests
{
    private static readonly IReadOnlyList<BundleSigningKey> Keys = BundleFixtureFactory.TestSigningKeys;

    private static byte[] FullInner()
    {
        var aad = AadBuilder.Build(BundleFixtureFactory.TestClientName, "Full", 1, BundleFixtureFactory.TestBuildNumber);
        return BundleCrypto.EncryptManifest(BundleFixtureFactory.MakeFullManifest(), BundleFixtureFactory.TestKey, aad);
    }

    private static byte[] FreeInner() => FreeBundleCodec.Pack(BundleFixtureFactory.MakeFreeManifest());

    [Fact]
    public void Signed_full_and_free_open()
    {
        var full = FullInner();
        Assert.True(BundleEnvelope.TryOpenVerified(BundleFixtureFactory.SignFull(full), BundleKind.Full, Keys,
            out var env, out var why));
        Assert.Equal(BundleEnvelopeRefusal.None, why);
        Assert.Equal(BundleKind.Full, env!.Kind);
        Assert.Equal(Keys[0].KeyIdHex, env.KeyIdHex);
        Assert.Equal(full, env.Inner);

        var free = FreeInner();
        Assert.True(BundleEnvelope.TryOpenVerified(BundleFixtureFactory.SignFree(free), BundleKind.Free, Keys,
            out var fenv, out var fwhy));
        Assert.Equal(BundleEnvelopeRefusal.None, fwhy);
        Assert.Equal(BundleKind.Free, fenv!.Kind);
        Assert.Equal(free, fenv.Inner);
    }

    public static IEnumerable<object[]> RefusalCases()
    {
        yield return new object[] { "v1 SLBN wire", BundleEnvelopeRefusal.Unsigned };
        yield return new object[] { "bare free frame", BundleEnvelopeRefusal.Unsigned };
        yield return new object[] { "reserved byte 1", BundleEnvelopeRefusal.Malformed };
        yield return new object[] { "envelope version 3", BundleEnvelopeRefusal.Malformed };
        yield return new object[] { "header only", BundleEnvelopeRefusal.Malformed };
        yield return new object[] { "unpinned key", BundleEnvelopeRefusal.UnknownKey };
        yield return new object[] { "free-only key signs Full", BundleEnvelopeRefusal.KindNotAllowed };
        yield return new object[] { "Full envelope to the Free loader", BundleEnvelopeRefusal.KindNotAllowed };
        yield return new object[] { "flipped signature byte", BundleEnvelopeRefusal.BadSignature };
        yield return new object[] { "flipped inner byte", BundleEnvelopeRefusal.BadSignature };
        yield return new object[] { "flipped key-id-covered header byte (kind relabel)", BundleEnvelopeRefusal.KindNotAllowed };
    }

    [Theory]
    [MemberData(nameof(RefusalCases))]
    public void Refusals_are_named(string shape, BundleEnvelopeRefusal expected)
    {
        var keys = Keys;
        var expectedKind = BundleKind.Full;
        byte[] file;
        switch (shape)
        {
            case "v1 SLBN wire": file = FullInner(); break;
            case "bare free frame": file = FreeInner(); expectedKind = BundleKind.Free; break;
            case "reserved byte 1": file = BundleFixtureFactory.SignFull(FullInner()); file[7] = 1; break;
            case "envelope version 3": file = BundleFixtureFactory.SignFull(FullInner()); file[4] = 3; break;
            case "header only": file = BundleFixtureFactory.SignFull(FullInner())[..BundleEnvelope.HeaderSize]; break;
            case "unpinned key":
            {
                using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                file = BundleFixtureFactory.Sign(FullInner(), BundleKind.Full, stranger);
                break;
            }
            case "free-only key signs Full":
                keys = new[] { BundleFixtureFactory.PinFor(BundleFixtureFactory.TestSigningKey, BundleKind.Free) };
                file = BundleFixtureFactory.SignFull(FullInner());
                break;
            case "Full envelope to the Free loader":
                file = BundleFixtureFactory.SignFull(FullInner()); expectedKind = BundleKind.Free; break;
            case "flipped signature byte": file = BundleFixtureFactory.SignFull(FullInner()); file[20] ^= 0x01; break;
            case "flipped inner byte": file = BundleFixtureFactory.SignFull(FullInner()); file[^5] ^= 0x01; break;
            case "flipped key-id-covered header byte (kind relabel)":
                // A Full envelope relabelled Free and offered to the Free loader: refused before the signature, and
                // it would fail the signature anyway because byte 6 is inside the signed header.
                file = BundleFixtureFactory.SignFull(FullInner()); file[6] = (byte)BundleKind.Free;
                Assert.False(BundleEnvelope.TryOpenVerified(file, BundleKind.Free, keys, out _, out var relabel));
                Assert.Equal(BundleEnvelopeRefusal.BadSignature, relabel);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
        }

        Assert.False(BundleEnvelope.TryOpenVerified(file, expectedKind, keys, out var env, out var why));
        Assert.Null(env);
        Assert.Equal(expected, why);
    }

    [Fact]
    public void Two_pinned_keys_both_verify()
    {
        using var second = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var set = new[] { BundleFixtureFactory.PinFor(BundleFixtureFactory.TestSigningKey), BundleFixtureFactory.PinFor(second) };
        var inner = FullInner();
        Assert.True(BundleEnvelope.TryOpenVerified(BundleFixtureFactory.Sign(inner, BundleKind.Full, BundleFixtureFactory.TestSigningKey),
            BundleKind.Full, set, out _, out _));
        Assert.True(BundleEnvelope.TryOpenVerified(BundleFixtureFactory.Sign(inner, BundleKind.Full, second),
            BundleKind.Full, set, out var env, out _));
        Assert.Equal(set[1].KeyIdHex, env!.KeyIdHex);
    }

    [Fact]
    public void Exception_is_a_refusal_never_a_pass()
    {
        var real = Keys[0];
        // The right key id, but an SPKI that is not base64, and then one that is base64 but not a key.
        foreach (var spki in new[] { "<not base64>", Convert.ToBase64String(new byte[] { 1, 2, 3 }) })
        {
            var set = new[] { real with { SpkiBase64 = spki } };
            var file = BundleFixtureFactory.SignFull(FullInner());
            var ex = Record.Exception(() =>
            {
                Assert.False(BundleEnvelope.TryOpenVerified(file, BundleKind.Full, set, out var env, out var why));
                Assert.Null(env);
                Assert.NotEqual(BundleEnvelopeRefusal.None, why);
            });
            Assert.Null(ex);
        }

        // A null file is a refusal too, never a throw.
        Assert.False(BundleEnvelope.TryOpenVerified(null!, BundleKind.Full, Keys, out _, out var nullWhy));
        Assert.Equal(BundleEnvelopeRefusal.Malformed, nullWhy);
    }

    [Fact]
    public void A_pin_whose_id_is_not_its_own_spki_is_refused()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var lying = Keys[0] with { SpkiBase64 = Convert.ToBase64String(other.ExportSubjectPublicKeyInfo()) };
        Assert.False(BundleEnvelope.TryOpenVerified(BundleFixtureFactory.SignFull(FullInner()), BundleKind.Full,
            new[] { lying }, out _, out var why));
        Assert.Equal(BundleEnvelopeRefusal.BadSignature, why);
    }

    /// <summary>INV-L3: the kind byte is signed, so a Lease envelope never opens as Full or Free, and a Full or Free
    /// envelope never opens as a Lease. Both kind checks in BundleEnvelope.Check are exercised.</summary>
    [Fact]
    public void Lease_kind_confusion_is_refused_both_ways()
    {
        var lease = BundleFixtureFactory.SignLease(BundleFixtureFactory.LeaseJson("id-1", "C", "active",
            new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2027, 4, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.True(BundleEnvelope.TryOpenVerified(lease, BundleKind.Lease, Keys, out var lenv, out _));
        Assert.Equal(BundleKind.Lease, lenv!.Kind);
        foreach (var k in new[] { BundleKind.Full, BundleKind.Free })
        {
            Assert.False(BundleEnvelope.TryOpenVerified(lease, k, Keys, out _, out var why));
            Assert.Equal(BundleEnvelopeRefusal.KindNotAllowed, why);
        }
        Assert.False(BundleEnvelope.TryOpenVerified(BundleFixtureFactory.SignFull(FullInner()), BundleKind.Lease, Keys, out _, out var w1));
        Assert.Equal(BundleEnvelopeRefusal.KindNotAllowed, w1);
        Assert.False(BundleEnvelope.TryOpenVerified(BundleFixtureFactory.SignFree(FreeInner()), BundleKind.Lease, Keys, out _, out var w2));
        Assert.Equal(BundleEnvelopeRefusal.KindNotAllowed, w2);

        // A key pinned WITHOUT Lease refuses a lease it signed.
        var noLease = new[] { BundleFixtureFactory.PinFor(BundleFixtureFactory.TestSigningKey, BundleKind.Full, BundleKind.Free) };
        Assert.False(BundleEnvelope.TryOpenVerified(lease, BundleKind.Lease, noLease, out _, out var w3));
        Assert.Equal(BundleEnvelopeRefusal.KindNotAllowed, w3);

        // An unknown kind byte (4) is malformed, never a lease.
        var four = (byte[])lease.Clone();
        four[6] = 4;
        Assert.False(BundleEnvelope.TryOpenVerified(four, BundleKind.Lease, Keys, out _, out var w4));
        Assert.Equal(BundleEnvelopeRefusal.Malformed, w4);
    }

    /// <summary>INV-L3, C-16: VerifiedBundle.Open refuses a Lease envelope instead of mapping it to Free.</summary>
    [Fact]
    public void Open_refuses_a_lease_envelope()
    {
        var lease = BundleFixtureFactory.SignLease(BundleFixtureFactory.LeaseJson("id-1", "C", "active",
            new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2027, 4, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.True(BundleEnvelope.TryOpenVerified(lease, BundleKind.Lease, Keys, out var env, out _));
        var called = false;
        Assert.Throws<System.IO.InvalidDataException>(() => VerifiedBundle.Open(env!, b => { called = true; return BundleFixtureFactory.MakeFreeManifest(); }));
        Assert.False(called);
    }

    [Fact]
    public void Open_decrypts_only_the_verified_inner_and_takes_its_tier_from_the_kind()
    {
        var inner = FullInner();
        Assert.True(BundleEnvelope.TryOpenVerified(BundleFixtureFactory.SignFull(inner), BundleKind.Full, Keys, out var env, out _));
        byte[]? seen = null;
        var aad = AadBuilder.Build(BundleFixtureFactory.TestClientName, "Full", 1, BundleFixtureFactory.TestBuildNumber);
        var bundle = VerifiedBundle.Open(env!, b => { seen = b; return BundleCrypto.DecryptManifest(b, BundleFixtureFactory.TestKey, aad); });
        Assert.Equal(inner, seen);
        Assert.Equal(Tier.Full, bundle.Tier);
        Assert.Equal(BundleFixtureFactory.TestClientName, bundle.Manifest.ClientName);
    }
}
