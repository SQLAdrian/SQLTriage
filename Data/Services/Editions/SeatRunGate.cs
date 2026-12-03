/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Services.Licensing;
using static SQLTriage.Data.Services.Licensing.InstanceFingerprintProbe;

namespace SQLTriage.Data.Services.Editions;

/// <summary>
/// THE run gate. Every path that starts an audit of a server calls <see cref="AdmitAsync"/> first.
/// <list type="bullet">
/// <item>INV-U5a-5 (r7): before the audit the server gets ONE identity probe per gate call
/// (<see cref="InstanceFingerprintProbe.ProbeSql"/>), so a paid licence's seats are captured by fingerprint.</item>
/// <item>INV-U5a-9: admission is decided by the probed FINGERPRINT, never by the name. The gate calls neither
/// MayCollect nor IsSeated nor Filter; <see cref="ISeatRegister.AdmitProbed"/> decides.</item>
/// <item>INV-U5a-10: no licence is refused here (the 6c827575 capture: probe once, claim, run). A paid licence never was;
/// the free edition is not either since lane bundle-community-public-download A7 (free is unlimited at
/// <see cref="CommunityInstanceCap.EffectiveSeats"/>). A busy or faulted register lets the run go ahead.</item>
/// <item>INV-U5a-13: the decision runs in one store transaction shared across processes.</item>
/// </list>
/// Census: ExecuteChecksCapGateCensusTests (IL). Behaviour: SeatRunGateTests, FreeEditionUnlimitedTests,
/// SeatRegisterCrossProcessTests.
/// </summary>
public static class SeatRunGate
{
    /// <summary>
    /// Returns null when the run may proceed, else the sentence the caller shows as the run's not-run reason. Since A7
    /// no edition is refused, so it returns null; callers keep reading it so a future paid refusal has one path.
    /// </summary>
    /// <param name="communityOnly">True for Full Diagnostics and Microsoft Assessment: they were gated only while the edition
    /// was free, and the free edition is no longer gated (A7), so they admit with no probe and no claim, exactly as a paid
    /// licence always did.</param>
    public static async Task<string?> AdmitAsync(ISeatRegister? seats, string connectionString, string server,
        bool communityOnly, CancellationToken ct, ILogger? log = null)
    {
        if (seats is null || communityOnly) return null;                  // no register, or an ungated entry point
        if (string.IsNullOrWhiteSpace(server)) return null;               // nothing to identify; never a refusal (A7)
        // The ONE identity probe (INV-U5a-5): the fingerprint query only, never an audit query.
        var probe = await InstanceFingerprintProbe.ProbeAsync(connectionString, ct).ConfigureAwait(false);
        return DecideGuarded(seats, probe, server, log);
    }

    /// <summary>
    /// Everything after the probe, with the fault rule. Free of SQL Server, so tests drive it with constructed
    /// fingerprints. A busy or faulted register (INV-U5a-13) lets the run go ahead for every edition (INV-U5a-10, A7).
    /// </summary>
    internal static string? DecideGuarded(ISeatRegister seats, FingerprintProbeResult probe, string server, ILogger? log)
    {
        try { return Decide(seats, probe, server, log); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogWarning(ex, "[SEATS] Seat admission failed for {Server}; the run goes ahead.", LogAnon.S(server));
            return null;
        }
    }

    /// <summary>
    /// The 6c827575 capture, never a refusal (INV-U5a-10, A7): a fingerprint is claimed inside AdmitProbed; a failed probe
    /// is logged and the run goes ahead (that instance is then not seated, so a paid licence does not report it).
    /// </summary>
    internal static string? Decide(ISeatRegister seats, FingerprintProbeResult probe, string server, ILogger? log)
    {
        if (probe.Fingerprint is null)
        {
            log?.LogInformation("[SEATS] Could not fingerprint {Server}: it will not be seated and its results will not be reported.", LogAnon.S(server));
            return null;
        }
        var a = seats.AdmitProbed(probe.Fingerprint, server);
        if (!a.Admitted)
            log?.LogWarning("[SEATS] {Server}: the register answered {Refusal}; the run goes ahead (INV-U5a-10).", LogAnon.S(server), a.Refusal);
        return null;
    }
}
