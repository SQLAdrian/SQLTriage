/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Editions;

namespace SQLTriage.Cli;

/// <summary>
/// The CLI's --format json export (lane bundle-export-deliverables, I-E1, R-C3/R-C9). The file stays a SUPERSET of the
/// result-store file QuickCheckResultStore.WriteRun wrote: it is parsed as a JSON tree, every key it had is kept
/// untouched (except R-G8's removal below), and THREE keys are ADDED per result from the one projection ExportFindingFields.For
/// (ExportFindingFieldsCensusTests):
///   * <c>FixText</c>: the fix text through FixStepsPresenter (a Free run gets the notice, INV-U5a-3);
///   * <c>Sources</c>: every SqlCheck.Sources entry, as an array;
///   * <c>OffendersNote</c>: the one unreadable-offender sentence, written only when there is one (the store omits
///     nulls, WhenWritingNull, and this file follows it).
/// The store already carries Description, CannotSee, CannotSeeReason, Offenders, OffendersTotal and OffendersUnreadable,
/// so those are not added again.
/// NEVER WRITE INTO AN EXISTING KEY: <c>--import</c> reads this file back (ImportResultsService.ImportFile) and its
/// FillString never overwrites a value the file has, so a notice written into RecommendedAction would become permanent
/// fix text on import. An existing key of the same name is left as it is. Guard: ExportFindingFieldsCensusTests
/// (Cli_json_round_trips_through_import_without_the_notice_becoming_fix_text).
/// R-G8 (fix round 1, INV-U5a-3): the ONE removal. When the licence does not allow a result's fix text
/// (FixStepsPresenter.Allows false), the Full-only fix keys the presenter governs (<see cref="FixKeys"/>: every
/// CheckResult member FixTextCensusTests names) are REMOVED from that result. A normal Free run's store file has none of
/// them (the catalogue is stripped upstream), so its export is unchanged; but the CLI's GetLatestRunFile fallback can
/// export an OLDER Full-run file under a Free licence, and that file carries them. Guard: ExportFindingFieldsCensusTests
/// (Cli_json_under_a_denying_licence_drops_a_full_run_files_fix_keys, ..._keeps_them_under_full, The_enricher_removes_exactly_the_fix_keys_the_fix_text_census_names).
/// </summary>
internal static class CliJsonEnricher
{
    internal const string FixTextKey = nameof(ExportFindingFields.FixText);
    internal const string SourcesKey = nameof(ExportFindingFields.Sources);
    internal const string OffendersNoteKey = nameof(ExportFindingFields.OffendersNote);

    /// <summary>R-G8: the CheckResult keys holding Full-only fix content (INV-U5a-3; FixTextCensusTests' getters that
    /// CheckResult declares).</summary>
    internal static readonly string[] FixKeys =
    {
        nameof(CheckResult.RecommendedAction), nameof(CheckResult.Eli5Remediation),
        nameof(CheckResult.ObjectFixes), nameof(CheckResult.ObjectFixUnavailable),
    };

    /// <summary>Returns <paramref name="storeJson"/> with the three keys added to every result (see the class doc).</summary>
    internal static string Enrich(string storeJson, IContentEntitlements? entitlements, ExportCheckLookup? checks)
    {
        var options = QuickCheckResultStore.StoreJsonOptions;
        var root = JsonNode.Parse(storeJson) as JsonObject
                   ?? throw new JsonException("the results file is not a JSON object");
        if (root["Results"] is not JsonArray results) return root.ToJsonString(options);

        foreach (var node in results.OfType<JsonObject>())
        {
            var r = node.Deserialize<CheckResult>(options);
            if (r is null) continue;
            var x = ExportFindingFields.For(r, entitlements, checks);

            // R-G8: a denying licence never exports Full-only fix content, whatever file the store handed over.
            if (!FixStepsPresenter.Allows(r.CheckId, entitlements))
                foreach (var key in FixKeys)
                    node.Remove(key);

            if (!node.ContainsKey(FixTextKey))
                node[FixTextKey] = x.FixText;
            if (!node.ContainsKey(SourcesKey))
                node[SourcesKey] = new JsonArray(ExportFindingFields.SourceList(checks?.Find(r.CheckId))
                    .Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
            if (!node.ContainsKey(OffendersNoteKey) && x.OffendersNote.Length > 0)
                node[OffendersNoteKey] = x.OffendersNote;
        }
        return root.ToJsonString(options);
    }
}
