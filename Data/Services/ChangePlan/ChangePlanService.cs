/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.FixText;

namespace SQLTriage.Data.Services.ChangePlan;

/// <summary>What a generation produced: the plan and its two files, or the refusal sentence.</summary>
public sealed record ChangePlanOutcome(bool Ok, string? Refusal, string? PdfPath, string? SqlPath, ChangePlanDocument? Plan);

/// <summary>
/// Builds a change plan from the latest STORED audit of one server (lane change-plan-1-plan-from-audit; brief R3, R6,
/// R7). It reads the run file, refuses what it cannot honestly plan from (R3), runs each live pre-change check ONCE
/// through <see cref="IChangePlanProbeRunner"/> (read-only SELECTs, R6), and writes a PDF and a .sql beside each other.
/// INVARIANT I3: it executes nothing it plans. Nothing in this namespace calls into SQLTriage.Data.Services.Remediation,
/// ServerConfigScriptService or SqlCommand.ExecuteNonQuery*, and only ChangePlanProbes makes a SqlCommand
/// (census Gated/ChangePlanProbeCensusTests).
/// </summary>
public sealed class ChangePlanService
{
    private readonly ILogger<ChangePlanService> _logger;
    private readonly QuickCheckResultStore _store;
    private readonly IServerConnectionManager _connections;
    private readonly IContentEntitlements _entitlements;
    private readonly SQLTriage.Data.Services.ChangeVerification.ChangeVerificationStore? _verification;

    public ChangePlanService(ILogger<ChangePlanService> logger, QuickCheckResultStore store,
        IServerConnectionManager connections, IContentEntitlements entitlements,
        SQLTriage.Data.Services.ChangeVerification.ChangeVerificationStore? verification = null)
    {
        _verification = verification;
        _logger = logger;
        _store = store;
        _connections = connections;
        _entitlements = entitlements;
    }

    /// <summary>The default folder: &lt;BaseDirectory&gt;/output, beside the other reports (ReportBundles).</summary>
    public static string DefaultOutputDir => Path.Combine(AppContext.BaseDirectory, "output");

    /// <summary>R6: the ONE saved connection whose server list holds the run's server exactly (ignoring case), or null
    /// with the reason when there are none or several.</summary>
    public static (ServerConnection? Connection, string? Why) ConnectionFor(IEnumerable<ServerConnection> saved, string server)
    {
        var hits = saved.Where(c => c.GetServerList().Any(s => string.Equals(s, server, StringComparison.OrdinalIgnoreCase))).ToList();
        return hits.Count == 1 ? (hits[0], null) : (null, ChangePlanText.NoSingleConnection(server));
    }

    public Task<ChangePlanOutcome> GenerateAsync(string server, string? outputDir = null, CancellationToken ct = default)
    {
        var (conn, why) = ConnectionFor(_connections.GetConnections(), server);
        var probes = new ChangePlanProbes(conn is null ? null : db => conn.GetConnectionString(server, db), why);
        return GenerateAsync(server, probes, outputDir ?? DefaultOutputDir, DateTime.UtcNow, ct);
    }

    /// <summary>The whole generation with the probe runner given (tests pass a fake; the live harness the real one).</summary>
    public async Task<ChangePlanOutcome> GenerateAsync(string server, IChangePlanProbeRunner probes, string outputDir, DateTime generatedUtc, CancellationToken ct)
    {
        if (!_entitlements.Has(ContentKind.FixSteps)) return Refused(EditionCopy.For(ContentKind.FixSteps));

        var runFile = _store.GetLatestRunFile(server);
        if (runFile is null) return Refused(ChangePlanText.RefuseNoAudit(server));
        var payload = _store.TryParseRunPayload(await File.ReadAllTextAsync(runFile, ct).ConfigureAwait(false), out var error, out _);
        if (payload is null) return Refused(ChangePlanText.RefuseUnreadable(error ?? ChangePlanText.Unknown));

        var plan = await PlanAsync(payload, Path.GetFileName(runFile), probes, generatedUtc, ct).ConfigureAwait(false);
        if (plan.Refusal is not null) return Refused(plan.Refusal);
        // Lane change-plan-3 (R1, R2): every generated plan gets an id, printed in both files, and is stored with its Before
        // capture due now; the engine tick runs that baseline in the background. The store runs the SQLite command, not
        // this namespace (ChangePlanProbeCensusTests).
        plan = (plan.Plan! with { PlanId = Guid.NewGuid().ToString("D") }, null);

        Directory.CreateDirectory(outputDir);
        var safe = string.Concat(server.Select(c => c is '\\' or '/' or ':' || Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var stamp = generatedUtc.ToString("yyyy-MM-dd-HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var pdfPath = Path.Combine(outputDir, $"{safe}_change-plan_{stamp}.pdf");
        var sqlPath = Path.Combine(outputDir, $"{safe}_change-plan_{stamp}.sql");
        await File.WriteAllTextAsync(sqlPath, ChangePlanSql.Render(plan.Plan!), new System.Text.UTF8Encoding(false), ct).ConfigureAwait(false);
        await File.WriteAllBytesAsync(pdfPath, ChangePlanPdf.Build(plan.Plan!), ct).ConfigureAwait(false);
        _verification?.SavePlan(SQLTriage.Data.Services.ChangeVerification.StoredPlan.From(plan.Plan!, plan.Plan!.PlanId!), generatedUtc);
        _logger.LogInformation("Change plan for {Server}: {Steps} steps, {NotCovered} not covered, written to {Pdf}",
            LogAnon.S(server), plan.Plan!.Steps.Count, plan.Plan.NotCovered.Count, pdfPath);
        return new ChangePlanOutcome(true, null, pdfPath, sqlPath, plan.Plan);
    }

    /// <summary>The plan from a run payload, or its refusal. Each distinct pre-check is read ONCE (R6).</summary>
    public async Task<(ChangePlanDocument? Plan, string? Refusal)> PlanAsync(QuickCheckResultStore.RunPayload payload, string runFile,
        IChangePlanProbeRunner probes, DateTime generatedUtc, CancellationToken ct)
    {
        var refusal = ChangePlanBuilder.Refusal(payload.Results, _entitlements);
        if (refusal is not null) return (null, refusal);
        var draft = ChangePlanBuilder.Draft(payload.ServerName, payload.WrittenAtUtc, runFile, payload.Results, _entitlements);

        var instance = await probes.ReadInstanceAsync(ct).ConfigureAwait(false);
        var reads = new Dictionary<string, PreCheckRead>(StringComparer.Ordinal);
        var folders = new Dictionary<string, BackupFolderRead>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, fix) in draft.ScriptFixes)
            foreach (var p in fix.Preconditions)
            {
                if (p.Kind == FixPreconditionKind.BackupFolderKnown)
                {
                    if (!folders.ContainsKey(p.Database)) folders[p.Database] = await probes.ReadBackupFolderAsync(p.Database, ct).ConfigureAwait(false);
                    continue;
                }
                var key = ChangePlanBuilder.KeyOf(fix.Class, p);
                if (!reads.ContainsKey(key)) reads[key] = await probes.ReadAsync(fix.Class, p, ct).ConfigureAwait(false);
            }
        return (ChangePlanBuilder.Assemble(draft, instance, reads, folders, generatedUtc), null);
    }

    private static ChangePlanOutcome Refused(string why) => new(false, why, null, null, null);
}
