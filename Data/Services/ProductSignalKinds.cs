/* In the name of God, the Merciful, the Compassionate */
#nullable enable
using System.Text.Json;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// PRODUCT-owned. It comes from the EMBEDDED catalogue (<see cref="AlertDefinitionMigrator.ReadShippedDefaults"/>,
    /// the same copy SignalKindCatalogueCensusTests reads), by alert id, parsed once. The operator file's
    /// <c>signalKind</c> key is display-only: a hand edit to <c>cause</c> must not silence an outage alert,
    /// and a later re-kind must reach existing installs (the merge only adds absent keys).
    ///
    /// <para><b>Fail open.</b> A custom id, an embedded catalogue that is missing or does not parse, or an
    /// alert with no kind gives <see cref="IsCause"/> false, so the alert notifies. Guards:
    /// SignalKindMergeTests (the product kind wins over a hand edit) and AlertRoutingShouldNotifyTests.</para>
    /// </summary>
    internal static class ProductSignalKinds
    {
        private static readonly Lazy<IReadOnlyDictionary<string, string>> Kinds = new(Parse);

        /// <summary>True only for a catalogue id whose shipped kind is <see cref="AlertDefinition.CauseKind"/>.</summary>
        internal static bool IsCause(string? alertId)
            => alertId != null
               && Kinds.Value.TryGetValue(alertId, out var kind)
               && string.Equals(kind, AlertDefinition.CauseKind, StringComparison.OrdinalIgnoreCase);

        /// <summary>The shipped kind of a catalogue id, or null for a custom id.</summary>
        internal static string? KindOf(string? alertId)
            => alertId != null && Kinds.Value.TryGetValue(alertId, out var kind) ? kind : null;

        private static IReadOnlyDictionary<string, string> Parse()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var shipped = AlertDefinitionMigrator.ReadShippedDefaults();
                if (shipped is null) return map;
                var file = JsonSerializer.Deserialize<AlertDefinitionsFile>(shipped, AlertDefinitionService.JsonOptions);
                foreach (var alert in file?.Alerts ?? new List<AlertDefinition>())
                {
                    if (!string.IsNullOrWhiteSpace(alert.Id) && !string.IsNullOrWhiteSpace(alert.SignalKind))
                        map[alert.Id] = alert.SignalKind!.Trim();
                }
            }
            catch (Exception)
            {
                // Fail open: an unreadable embedded catalogue leaves every alert without a kind, and an
                // alert without a kind always notifies (AlertRouting.ShouldNotify).
                map.Clear();
            }
            return map;
        }
    }
}
