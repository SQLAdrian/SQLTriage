/* In the name of God, the Merciful, the Compassionate */
/*
 * RemediationWeightStore — runtime overlay for per-check remediation effort (hours).
 *
 * Why: 310 of 372 checks ship with EffortHours = 0, which makes the CIO Dashboard
 * cost calc collapse to near-zero on real estates. The corpus YAMLs don't carry
 * numeric effort. This store lets the maintainer tune effort per-check without
 * touching the corpus, persisting overrides to Config/sql-check-weights-override.json.
 *
 * Read path: GetEffort(checkId) returns the override if present, else the baseline
 *            EffortHours from the v2 corpus bundle.
 *
 * Worklist 2026-05-12 — replaces the reverse-from-governance remediation cost model.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services
{
    public class RemediationWeightStore
    {
        private readonly ILogger<RemediationWeightStore> _logger;
        private readonly string _overridePath;
        private readonly object _lock = new();
        private Dictionary<string, double> _overrides = new(StringComparer.OrdinalIgnoreCase);
        private DateTime _lastUpdatedUtc = DateTime.MinValue;

        private static readonly JsonSerializerOptions _jsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        public RemediationWeightStore(ILogger<RemediationWeightStore> logger)
            : this(logger, null) { }

        /// <param name="overridePathOverride">Test seam (house pattern: AlertDefinitionService's definitionsFilePath):
        /// null means the real Config/ path, exactly as before.</param>
        internal RemediationWeightStore(ILogger<RemediationWeightStore> logger, string? overridePathOverride)
        {
            _logger = logger;
            _overridePath = overridePathOverride
                ?? Path.Combine(AppContext.BaseDirectory, "Config", "sql-check-weights-override.json");
            Load();
        }

        public string OverridePath => _overridePath;
        public DateTime LastUpdatedUtc { get { lock (_lock) return _lastUpdatedUtc; } }

        private void Load()
        {
            try
            {
                if (!File.Exists(_overridePath))
                {
                    _logger.LogInformation("No remediation weight override file at {Path}; using baseline weights.", _overridePath);
                    return;
                }
                var json = File.ReadAllText(_overridePath);
                var payload = JsonSerializer.Deserialize<OverridePayload>(json, _jsonOptions);
                if (payload?.Weights == null) return;
                lock (_lock)
                {
                    _overrides = new Dictionary<string, double>(payload.Weights, StringComparer.OrdinalIgnoreCase);
                    _lastUpdatedUtc = payload.LastUpdatedUtc;
                }
                _logger.LogInformation("Loaded {Count} remediation weight overrides (last updated {Updated:u})",
                    _overrides.Count, _lastUpdatedUtc);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load remediation weight overrides from {Path}", _overridePath);
            }
        }

        /// <summary>Returns the override hours for a check, or null if not overridden.</summary>
        public double? GetOverride(string checkId)
        {
            if (string.IsNullOrWhiteSpace(checkId)) return null;
            lock (_lock)
            {
                return _overrides.TryGetValue(checkId, out var v) ? v : (double?)null;
            }
        }

        /// <summary>
        /// Returns the effective effort hours for a check: override if set, else the baseline.
        /// Pass the baseline EffortHours from the v2 corpus bundle as the fallback.
        /// </summary>
        public double GetEffort(string checkId, double baseline)
        {
            return GetOverride(checkId) ?? baseline;
        }

        /// <summary>
        /// Set or clear an override. Pass null to revert to baseline. Persists immediately.
        ///
        /// <para><b>Returns what the save did (K7a, lane antigravity-waves-1-7-land).</b> INVARIANT: a save that
        /// failed is never shown as saved. <see cref="StoreWriteOutcome.Saved"/> when the file was written;
        /// <see cref="StoreWriteOutcome.WriteFailed"/> when it was not, and then the override in memory is put back
        /// to what is on disk, so the page does not keep showing a value a restart would lose;
        /// <see cref="StoreWriteOutcome.NothingToWrite"/> for a blank check id. The caller tests the outcome BEFORE
        /// it shows "saved". Guard: SettingsSaveOutcomeCensusTests.</para>
        /// </summary>
        public StoreWriteOutcome SetOverride(string checkId, double? hours)
        {
            if (string.IsNullOrWhiteSpace(checkId)) return StoreWriteOutcome.NothingToWrite;
            lock (_lock)
            {
                var previous = new Dictionary<string, double>(_overrides, StringComparer.OrdinalIgnoreCase);
                var previousUpdated = _lastUpdatedUtc;
                if (hours is null)
                    _overrides.Remove(checkId);
                else
                    _overrides[checkId] = Math.Max(0, hours.Value);
                _lastUpdatedUtc = DateTime.UtcNow;
                var outcome = Save();
                if (outcome == StoreWriteOutcome.WriteFailed)
                {
                    _overrides = previous;
                    _lastUpdatedUtc = previousUpdated;
                }
                return outcome;
            }
        }

        /// <summary>Bulk update — caller already holds intent to overwrite all listed keys. Returns what the save
        /// did, and rolls memory back on a failed write, as <see cref="SetOverride"/> does.</summary>
        public StoreWriteOutcome SetOverrides(IDictionary<string, double?> updates)
        {
            if (updates == null || updates.Count == 0) return StoreWriteOutcome.NothingToWrite;
            lock (_lock)
            {
                var previous = new Dictionary<string, double>(_overrides, StringComparer.OrdinalIgnoreCase);
                var previousUpdated = _lastUpdatedUtc;
                foreach (var kvp in updates)
                {
                    if (string.IsNullOrWhiteSpace(kvp.Key)) continue;
                    if (kvp.Value is null)
                        _overrides.Remove(kvp.Key);
                    else
                        _overrides[kvp.Key] = Math.Max(0, kvp.Value.Value);
                }
                _lastUpdatedUtc = DateTime.UtcNow;
                var outcome = Save();
                if (outcome == StoreWriteOutcome.WriteFailed)
                {
                    _overrides = previous;
                    _lastUpdatedUtc = previousUpdated;
                }
                return outcome;
            }
        }

        public int OverrideCount { get { lock (_lock) return _overrides.Count; } }

        public IReadOnlyDictionary<string, double> Snapshot()
        {
            lock (_lock)
            {
                return new Dictionary<string, double>(_overrides, StringComparer.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// Persists the weight overrides: write a .tmp, then ONE File.Move that replaces the file in
        /// place. The delete-then-move it used to do left a real interval with no file on disk, so a
        /// crash inside that interval silently discarded every override an operator had set (same
        /// window as PersistedRemediationCreditLedger.Save, which named this class as its mirror).
        ///
        /// <para>Called with <c>_lock</c> held. The move retries a held target for up to 1,575 ms
        /// (AtomicFileMover.MoveRetryDelaysMs), so a save that meets a held file holds the lock for at most that
        /// long: bounded, and every reader here is a page render that can wait (K12; the row for this site is in
        /// TransientHandleReplaceMoveCensusTests.BoundedLockHolds).</para>
        /// </summary>
        private StoreWriteOutcome Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_overridePath)!);
                var payload = new OverridePayload
                {
                    SchemaVersion = 1,
                    LastUpdatedUtc = _lastUpdatedUtc,
                    Weights = new Dictionary<string, double>(_overrides, StringComparer.OrdinalIgnoreCase),
                };
                var tmp = _overridePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(payload, _jsonOptions));
                SQLTriage.Data.AtomicFileMover.MoveOverTarget(tmp, _overridePath);
                return StoreWriteOutcome.Saved;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save remediation weight overrides");
                return StoreWriteOutcome.WriteFailed;
            }
        }

        private class OverridePayload
        {
            [JsonPropertyName("schemaVersion")]
            public int SchemaVersion { get; set; } = 1;

            [JsonPropertyName("lastUpdatedUtc")]
            public DateTime LastUpdatedUtc { get; set; }

            [JsonPropertyName("weights")]
            public Dictionary<string, double> Weights { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }
    }
}
