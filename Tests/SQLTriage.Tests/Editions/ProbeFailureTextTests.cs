/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// ── INV-LE R2-1, connection-failure text from the identity probe (lane bundle-lan-error-text, fix round 2) ─────────
//
// The run gate's not-run sentence ("Not run: could not reach or identify X (...)") reaches every caller: Onboarding,
// Quick Check, Governance, Full Audit and VA toasts, task history, the REST API. The gate PROVED a LAN caller read the
// raw SqlClient text there ("...SSL Provider, error: 0 - The certificate chain was issued by an authority that is not
// trusted."). InstanceFingerprintProbe now carries the FixHint sentence, else the house sentence with a log reference.
//
// Lane bundle-community-public-download A7: the run gate no longer refuses (the free edition is unlimited), so the
// "Not run: could not reach or identify" sentence is gone; the probe's own failure text is what remains, and it is
// what these rows pin.
// 1. The REAL probe against a port nothing listens on: its failure text names no driver text. (Mutation: restore
//    FirstLine(ex.Message) in the probe's catch -> red.)
// 2. A certificate failure, through InstanceFingerprintProbe.FailureText: the text carries the certificate FixHint,
//    never the exception text, and FixHints.CertificateHintIn finds it.

using System;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.Licensing;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests.Editions;

public sealed class ProbeFailureTextTests
{
    internal const string Canary = "SECRET-CANARY-probe-cert";
    private readonly ITestOutputHelper _out;
    public ProbeFailureTextTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task A_refused_connection_through_the_real_probe_names_no_driver_text()
    {
        var probe = await InstanceFingerprintProbe.ProbeAsync(Offline.ConnectionString, CancellationToken.None);
        var reason = probe.Failure;
        _out.WriteLine(reason);
        Assert.Null(probe.Fingerprint);
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.DoesNotContain("network-related", reason!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("provider:", reason!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("error:", reason!, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The probe's failure text for a certificate failure (the gate no longer wraps it in a not-run sentence, A7).</summary>
    internal static string CertificateNotRun(string server) =>
        InstanceFingerprintProbe.FailureText(new AuthenticationException(Canary))!;

    [Fact]
    public void A_certificate_failure_carries_the_FixHint_and_never_the_exception_text()
    {
        var hint = FixHints.For(new AuthenticationException(Canary), FixContext.CheckRun)!;
        var reason = CertificateNotRun("srv-selfsigned");
        _out.WriteLine(reason);
        Assert.Contains(hint.WhatHappened, reason);
        Assert.DoesNotContain(Canary, reason);
        Assert.True(FixHints.OffersCertificateTrust(FixHints.CertificateHintIn(reason, FixContext.CheckRun)),
            "Onboarding offers \"Trust this server's certificate\" from this sentence");
    }
}
