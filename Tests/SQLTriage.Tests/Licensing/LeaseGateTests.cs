/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Services.Licensing;
using Xunit;

namespace SQLTriage.Tests.Licensing;

/// <summary>
/// INV-L1 / INV-L2 / INV-L6 on the PURE decision, LeaseGate.Evaluate and LeaseGate.UpdateRevocations (lane
/// licence-leases-and-revocation). Through the service: LeaseUnlockTests.
/// </summary>
public sealed class LeaseGateTests
{
    private static readonly DateTime T0 = LeaseHarness.T0;
    private const string Id = LeaseHarness.Id;
    private const string Other = LeaseHarness.OtherId;
    private const string C = "ACME";

    private static LeaseReadResult L(string status, DateTime issued, DateTime notAfter, int grace = 168,
        string id = Id, string customer = C, bool reset = false) =>
        new("x.lease", new LeaseFile("x.lease", id, customer,
            status == "revoked" ? LeaseStatus.Revoked : LeaseStatus.Active, issued, notAfter, grace, reset, "k"), null, "s");

    private static readonly LeaseReadResult Bad = new("bad.lease", null, "not signed", "s");
    private static readonly IReadOnlyList<LicenceRevocation> None = Array.Empty<LicenceRevocation>();

    private static LeaseDecision Eval(bool required, IReadOnlyList<LeaseReadResult> leases,
        IReadOnlyList<LicenceRevocation>? records = null, DateTime? now = null, string? id = Id, string? client = C) =>
        LeaseGate.Evaluate(id, client, required, leases, records ?? None, now ?? T0);

    [Fact]
    public void Legacy_bundle_is_granted_without_a_lease()
    {
        var d = Eval(false, Array.Empty<LeaseReadResult>());
        Assert.True(d.Granted);
        Assert.False(d.Required);
        Assert.Equal(LeaseReason.None, d.Reason);
    }

    [Fact]
    public void Lease_required_states()
    {
        Assert.Equal(LeaseReason.NoLease, Eval(true, Array.Empty<LeaseReadResult>()).Reason);
        Assert.Equal(LeaseReason.Invalid, Eval(true, new[] { Bad }).Reason);
        Assert.Equal(LeaseReason.Invalid, Eval(true, new[] { L("active", T0.AddDays(-1), T0.AddDays(100)) }, id: " ").Reason);
        var ok = Eval(true, new[] { L("active", T0.AddDays(-1), T0.AddDays(100)) });
        Assert.True(ok.Granted);
        Assert.Equal(T0.AddDays(100), ok.EndsUtc);
        Assert.Equal(T0.AddDays(107), ok.StopsUtc);
        Assert.False(ok.EndingSoon);
        Assert.False(ok.WipesKeyNow || ok.StartsWipeHold);
    }

    [Fact]
    public void A_lease_for_another_id_is_ignored()
    {
        var d = Eval(true, new[] { L("active", T0.AddDays(-1), T0.AddDays(100), id: Other) });
        Assert.False(d.Granted);
        Assert.Equal(LeaseReason.WrongId, d.Reason);
        // A revoked lease for another id and another customer does not touch this bundle.
        var ok = Eval(true, new[] { L("active", T0.AddDays(-1), T0.AddDays(100)),
                                    L("revoked", T0, T0.AddDays(1), id: Other, customer: "OTHER") });
        Assert.True(ok.Granted);
    }

    [Fact]
    public void Latest_issued_decides()
    {
        var active = L("active", T0.AddDays(-30), T0.AddDays(100));
        var revoked = L("revoked", T0.AddDays(-1), T0.AddDays(100));
        var d = Eval(true, new[] { active, revoked });
        Assert.Equal(LeaseReason.Revoked, d.Reason);
        Assert.True(d.WipesKeyNow);
        // A later active lease beats the revocation; an older revoked one never beats a newer active one.
        var later = L("active", T0, T0.AddDays(200));
        Assert.True(Eval(true, new[] { revoked, later }).Granted);
        Assert.True(Eval(true, new[] { L("revoked", T0.AddDays(-60), T0.AddDays(1)), active }).Granted);
    }

    [Fact]
    public void A_tie_on_issuedUtc_goes_to_revoked()
    {
        var d = Eval(true, new[] { L("active", T0.AddDays(-1), T0.AddDays(100)), L("revoked", T0.AddDays(-1), T0.AddDays(100)) });
        Assert.Equal(LeaseReason.Revoked, d.Reason);
        d = Eval(true, new[] { L("revoked", T0.AddDays(-1), T0.AddDays(100)), L("active", T0.AddDays(-1), T0.AddDays(100)) });
        Assert.Equal(LeaseReason.Revoked, d.Reason);
    }

    [Fact]
    public void Inside_grace_is_granted_and_past_it_is_expired()
    {
        var lease = new[] { L("active", T0.AddDays(-100), T0.AddDays(-2), grace: 168) };
        var inside = Eval(true, lease);
        Assert.True(inside.Granted);
        Assert.True(inside.EndingSoon);
        var past = Eval(true, lease, now: T0.AddDays(6));
        Assert.False(past.Granted);
        Assert.Equal(LeaseReason.Expired, past.Reason);
        Assert.True(past.StartsWipeHold);
        Assert.False(past.WipesKeyNow);
        Assert.Equal(T0.AddDays(-2), past.EndsUtc);
    }

    [Fact]
    public void Ending_soon_starts_seven_days_before_notAfter()
    {
        var lease = new[] { L("active", T0.AddDays(-100), T0.AddDays(8), grace: 0) };
        Assert.False(Eval(true, lease).EndingSoon);
        Assert.True(Eval(true, lease, now: T0.AddDays(1)).EndingSoon);
        Assert.Equal(TimeSpan.FromDays(7), LeaseGate.EndingSoonWindow);
    }

    [Fact]
    public void A_customer_revocation_blocks_a_legacy_bundle()
    {
        var records = new[] { new LicenceRevocation(Other, C, T0.AddDays(-1)) };
        var d = Eval(false, Array.Empty<LeaseReadResult>(), records, id: null);
        Assert.False(d.Granted);
        Assert.Equal(LeaseReason.Revoked, d.Reason);
        // Another customer's revocation does not.
        Assert.True(Eval(false, Array.Empty<LeaseReadResult>(), new[] { new LicenceRevocation(Other, "OTHER", T0) }, id: null).Granted);
        // A record for this id blocks it whatever the customer.
        Assert.False(Eval(false, Array.Empty<LeaseReadResult>(), new[] { new LicenceRevocation(Id, "OTHER", T0) }).Granted);
    }

    [Fact]
    public void UpdateRevocations_records_and_a_later_active_lease_clears()
    {
        var revoked = L("revoked", T0.AddDays(-1), T0.AddDays(10));
        var recs = LeaseGate.UpdateRevocations(None, new[] { L("active", T0.AddDays(-30), T0.AddDays(100)), revoked });
        var r = Assert.Single(recs);
        Assert.Equal((Id, C, T0.AddDays(-1)), (r.LicenseId, r.Customer, r.RevokedIssuedUtc));
        // Sticky: the revoked file gone, the record stays.
        Assert.Single(LeaseGate.UpdateRevocations(recs, Array.Empty<LeaseReadResult>()));
        // An older active lease never clears it; a later one for the same customer (any id) does.
        Assert.Single(LeaseGate.UpdateRevocations(recs, new[] { L("active", T0.AddDays(-2), T0.AddDays(100)) }));
        Assert.Empty(LeaseGate.UpdateRevocations(recs, new[] { L("active", T0, T0.AddDays(100), id: Other) }));
    }

    [Fact]
    public void Only_a_revocation_wipes_at_once_and_only_a_leased_lapse_starts_the_hold()
    {
        Assert.True(new LeaseDecision(false, LeaseReason.Revoked, false, null).WipesKeyNow);
        Assert.False(new LeaseDecision(false, LeaseReason.Expired, true, Id).WipesKeyNow);
        Assert.True(new LeaseDecision(false, LeaseReason.Expired, true, Id).StartsWipeHold);
        Assert.False(new LeaseDecision(false, LeaseReason.Expired, false, Id).StartsWipeHold);
        foreach (var r in new[] { LeaseReason.NoLease, LeaseReason.WrongId, LeaseReason.Invalid, LeaseReason.None })
            Assert.False(new LeaseDecision(false, r, true, Id).WipesKeyNow || new LeaseDecision(false, r, true, Id).StartsWipeHold);
    }
}
