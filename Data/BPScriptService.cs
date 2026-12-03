/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    public class BPScriptService
    {
        private readonly ILogger<BPScriptService> _logger;
        private readonly string _scriptsPath;
        private readonly string _configPath;
        private readonly object _lock = new();
        private BPScriptConfig _config;
        private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

        public BPScriptService(ILogger<BPScriptService> logger) : this(logger, null, null) { }

        // Test seam: the overrides let a test point at temp directories. Production passes neither.
        public BPScriptService(ILogger<BPScriptService> logger, string? scriptsPathOverride, string? configPathOverride)
        {
            _logger = logger;
            _scriptsPath = scriptsPathOverride ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BPScripts");
            _configPath = configPathOverride ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "bp-scripts.json");
            Directory.CreateDirectory(_scriptsPath);
            _config = LoadConfig();
            SyncScriptsFromFolder();
        }

        public BPScriptConfig GetConfig() { lock (_lock) return _config; }

        /// <summary>
        /// A COPY of one script for an editor to change (K7a, W6-03, lane antigravity-waves-1-7-land), or null when
        /// the id is unknown. INVARIANT: a failed save leaves the live script unchanged. The list
        /// <see cref="GetConfig"/> returns holds the LIVE objects, so an editor that changes one of those in place
        /// has already changed what every other reader sees, and no rollback in <see cref="UpdateScriptChecked"/>
        /// can undo it. An editor takes its working object from here and hands it to
        /// <see cref="UpdateScriptChecked"/>. Guard: SettingsSaveOutcomeCensusTests
        /// (BPScriptService_a_failed_update_leaves_the_live_script_unchanged).
        /// </summary>
        public BPScript? GetScriptForEdit(string id)
        {
            lock (_lock)
            {
                var live = _config.Scripts.FirstOrDefault(s => s.Id == id);
                return live == null ? null : CloneScript(live);
            }
        }

        /// <summary><see cref="UpdateScriptChecked"/> as a yes/no: true only when the file was written.</summary>
        public bool UpdateScript(BPScript script) => UpdateScriptChecked(script) == StoreWriteOutcome.Saved;

        /// <summary>
        /// Stores a COPY of <paramref name="script"/> (replacing the script with the same id, or adding it) and
        /// saves. Returns <see cref="StoreWriteOutcome.Saved"/>, or <see cref="StoreWriteOutcome.WriteFailed"/> with
        /// the list put back as it was. Because the stored object is a copy, a later change to the caller's object
        /// reaches the live list only through another call here, never in place.
        /// </summary>
        public StoreWriteOutcome UpdateScriptChecked(BPScript script)
        {
            lock (_lock)
            {
                var copy = CloneScript(script);
                // A NEW list is swapped in, never the live one changed in place (K12, W6-09): a page that is
                // enumerating the list GetConfig() gave it, outside this lock, keeps a list nobody changes.
                var previous = _config.Scripts;
                var next = new List<BPScript>(previous);
                var index = next.FindIndex(s => s.Id == copy.Id);
                if (index >= 0)
                    next[index] = copy;
                else
                    next.Add(copy);
                _config.Scripts = next;
                if (!SaveConfig())
                {
                    _config.Scripts = previous;
                    return StoreWriteOutcome.WriteFailed;
                }
                return StoreWriteOutcome.Saved;
            }
        }

        /// <summary>A deep copy through the store's own serialiser: every property bp-scripts.json holds, and the
        /// parameter list as new objects.</summary>
        private static BPScript CloneScript(BPScript script) =>
            JsonSerializer.Deserialize<BPScript>(JsonSerializer.Serialize(script, _jsonOptions), _jsonOptions)
            ?? new BPScript();

        public bool UpdateScriptOrder(List<BPScript> orderedScripts)
        {
            lock (_lock)
            {
                var previousScripts = _config.Scripts;
                var previousOrders = orderedScripts.Select(s => s.Order).ToArray();
                for (int i = 0; i < orderedScripts.Count; i++)
                {
                    orderedScripts[i].Order = i;
                }
                _config.Scripts = orderedScripts;
                if (!SaveConfig())
                {
                    _config.Scripts = previousScripts;
                    for (int i = 0; i < orderedScripts.Count; i++)
                        orderedScripts[i].Order = previousOrders[i];
                    return false;
                }
                return true;
            }
        }

        public string GetScriptContent(string fileName)
        {
            var path = Path.Combine(_scriptsPath, fileName);
            return File.Exists(path) ? File.ReadAllText(path) : "";
        }

        public void SaveScriptContent(string fileName, string content)
        {
            var path = Path.Combine(_scriptsPath, fileName);
            File.WriteAllText(path, content);
        }

        public bool SyncScriptsFromFolder()
        {
            lock (_lock)
            {
                // A new list is swapped in, as in UpdateScriptChecked (K12, W6-09).
                var previous = _config.Scripts;
                var next = new List<BPScript>(previous);
                var files = Directory.GetFiles(_scriptsPath, "*.sql");
                foreach (var file in files)
                {
                    var fileName = Path.GetFileName(file);
                    if (!next.Any(s => s.FileName == fileName))
                    {
                        next.Add(new BPScript
                        {
                            Id = Guid.NewGuid().ToString(),
                            FileName = fileName,
                            DisplayName = Path.GetFileNameWithoutExtension(fileName),
                            Order = next.Count
                        });
                    }
                }
                _config.Scripts = next;
                if (!SaveConfig())
                {
                    _config.Scripts = previous;
                    return false;
                }
                return true;
            }
        }

        /// <summary>
        /// How bp-scripts.json came off disk.
        ///
        /// <para><b>Warned about, NOT refused — and this is the store where refusing would be most
        /// clearly wrong.</b> What it holds is display names, ordering and generated ids for the
        /// .sql files in BPScripts\. The scripts themselves are those files; none of their CONTENT
        /// is here. <see cref="SyncScriptsFromFolder"/> rebuilds an entry for every file it finds,
        /// so a damaged store self-heals into a working list on the next start — the only real loss
        /// is the operator's chosen labels and running order.</para>
        ///
        /// <para>It is also the one store whose replacing write happens with nobody watching: the
        /// constructor loads, then syncs, then saves, so on a damaged file the overwrite is done
        /// before any page renders. That makes the log line below the ONLY evidence the file was
        /// ever damaged, which is why it is worth writing even though nothing is being protected.</para>
        /// </summary>
        private ConfigLoadOutcome _load = ConfigLoadOutcome.Missing;

        private string? _quarantine;

        private BPScriptConfig LoadConfig()
        {
            var loaded = ConfigFileHelper.Load<BPScriptConfig>(_configPath, _jsonOptions, out _load, out _quarantine);

            if (_load is ConfigLoadOutcome.Unreadable or ConfigLoadOutcome.Empty)
                _logger.LogWarning(
                    "[BPScripts] {Path} exists and did not load ({Outcome}). Display names and ordering are lost; "
                    + "the script list is about to be rebuilt from the files in BPScripts\\ and written back over "
                    + "it, at startup, before anyone can intervene. No script content is affected. {Recovery}",
                    _configPath, _load, ConfigFileHelper.DescribeStoreRecovery(_load, _quarantine));

            return loaded;
        }

        private bool SaveConfig()
        {
            var replacingDamage = _load is ConfigLoadOutcome.Unreadable or ConfigLoadOutcome.Empty;
            try
            {
                ConfigFileHelper.Save(_configPath, _config, _jsonOptions);
                if (replacingDamage)
                    _logger.LogWarning(
                        "[BPScripts] {Path} did not load ({Outcome}) and has now been REPLACED by the {Count} "
                        + "script entr(ies) rebuilt from the folder. {Recovery}",
                        _configPath, _load, _config.Scripts.Count,
                        ConfigFileHelper.DescribeStoreRecovery(_load, _quarantine));

                _load = ConfigLoadOutcome.Loaded;
                _quarantine = null;
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save BP script config");
                return false;
            }
        }
    }
}
