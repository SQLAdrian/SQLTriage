/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Data.Services.Licensing.Crypto;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// Lane bundle-licence-hardening M1: ONE mapping words every reason a bundle is not used (BundleRefusalWording).
/// Two clauses are STRUCTURAL: the enum clauses walk Enum.GetValues, so a new refusal kind or probe outcome with no
/// sentence goes red; the caller clause reads the product IL through ProductIl (the enumerator
/// BundleActivationCensusTests uses), so a new caller of BundleEnvelope.TryOpenVerified that words its own refusal
/// goes red. IL is configuration-specific: this pins zero offenders and a liveness floor, never a count.
/// </summary>
public sealed class BundleRefusalWordingTests
{
    private readonly ITestOutputHelper _out;
    public BundleRefusalWordingTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Every_refusal_kind_has_wording()
    {
        var kinds = Enum.GetValues<BundleEnvelopeRefusal>().Where(k => k != BundleEnvelopeRefusal.None).ToList();
        Assert.True(kinds.Count >= 5, "liveness: the refusal enum lost members");
        var texts = new Dictionary<BundleEnvelopeRefusal, string>();
        foreach (var k in kinds)
        {
            var because = BundleRefusalWording.Because(k);
            var remedy = BundleRefusalWording.Remedy(k);
            Assert.False(string.IsNullOrWhiteSpace(because), $"{k}: empty reason");
            Assert.False(string.IsNullOrWhiteSpace(remedy), $"{k}: empty remedy");
            // A person reads it: the enum identifier never leaks into the words.
            Assert.DoesNotContain(k.ToString(), because, StringComparison.Ordinal);
            texts[k] = because;
        }
        // Every kind says its OWN reason (ruling C-07 split UnknownKey from BadSignature).
        Assert.Equal(texts.Count, texts.Values.Distinct(StringComparer.Ordinal).Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => BundleRefusalWording.Because(BundleEnvelopeRefusal.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => BundleRefusalWording.Remedy(BundleEnvelopeRefusal.None));
    }

    [Fact]
    public void Every_probe_outcome_has_wording()
    {
        var outcomes = Enum.GetValues<BundleProbeOutcome>().Where(o => o != BundleProbeOutcome.Opened).ToList();
        Assert.True(outcomes.Count >= 4, "liveness: the probe outcome enum lost members");
        var texts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in outcomes)
        {
            var because = BundleRefusalWording.ProbeBecause(o, BundleEnvelopeRefusal.Unsigned);
            Assert.False(string.IsNullOrWhiteSpace(because), $"{o}: empty reason");
            Assert.True(texts.Add(because), $"{o}: shares its reason with another outcome");
            if (o != BundleProbeOutcome.KeyDidNotOpen)
                Assert.False(string.IsNullOrWhiteSpace(BundleRefusalWording.ProbeRemedy(o, BundleEnvelopeRefusal.Unsigned)));
        }
        Assert.Equal(BundleRefusalWording.Because(BundleEnvelopeRefusal.UnknownKey),
            BundleRefusalWording.ProbeBecause(BundleProbeOutcome.Refused, BundleEnvelopeRefusal.UnknownKey));
    }

    [Fact]
    public void Every_verifier_caller_words_through_the_mapping()
    {
        static bool IsVerify(MethodBase c) => ProductIl.Is(c, typeof(BundleEnvelope), nameof(BundleEnvelope.TryOpenVerified));
        static bool IsWording(MethodBase c) => ProductIl.Is(c, typeof(BundleRefusalWording), nameof(BundleRefusalWording.Because));

        var byOwner = ProductIl.AllCalls().ToList()
            .GroupBy(c => ProductIl.OwnerOf(c.Caller).Key).ToDictionary(g => g.Key, g => g.ToList());
        var verifyOwners = byOwner
            .Where(kv => !kv.Key.StartsWith(typeof(BundleEnvelope).FullName + ".", StringComparison.Ordinal))
            .Where(kv => kv.Value.Any(c => IsVerify(c.Callee)))
            .Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var offenders = verifyOwners.Where(o => !byOwner[o].Any(c => IsWording(c.Callee))).ToList();
        _out.WriteLine("verifier callers: " + string.Join(", ", verifyOwners));
        Assert.True(verifyOwners.Count >= 4, "liveness: fewer than 4 product callers of TryOpenVerified found");
        Assert.True(offenders.Count == 0,
            "calls BundleEnvelope.TryOpenVerified but never words its refusal through BundleRefusalWording.Because: "
            + string.Join(", ", offenders));
    }
}
