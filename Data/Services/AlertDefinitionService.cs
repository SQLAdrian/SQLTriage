/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    // BM:AlertDefinitionService.Class — loads, caches, and persists alert definitions from JSON
    /// <summary>
    /// Loads, caches, and persists alert definitions from Config/alert-definitions.json.
    /// Provides lookup by ID/category and CRUD for user overrides (enable/disable, thresholds).
    /// </summary>
    public class AlertDefinitionService
    {
        private readonly ILogger<AlertDefinitionService> _logger;
        private readonly string _filePath;
        private readonly object _lock = new();
        private AlertDefinitionsFile _definitions = new();

        /// <summary>How this service reads and SAVES alert-definitions.json. Internal (was private, lane
        /// 3301-signatures-fix fix round 1, 2026-09-26) so ShippedConfigBodyHistoryCensusTests can hash every
        /// shipped alert body the way the app saves it: an app-saved file writes defaults such as operator
        /// "greater_than" into bodies that shipped without one, and that saved shape must be re-basable too.</summary>
        internal static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        public event Action? OnDefinitionsChanged;

        /// <summary>
        /// How alert-definitions.json came off disk.
        ///
        /// <para><b>ANNOUNCED with a quarantine while the file is the one this process read; REFUSED when it
        /// changed and does not load.</b> The file holds the shipped alert
        /// catalogue plus the operator's enable/disable and threshold overrides on top of it. There
        /// is no secret in it and no security control: the worst case is that the catalogue reverts
        /// to what the install package contains and the overrides have to be re-set. So it takes the
        /// warn tier, on the same line as finding-owners.json and the threshold store: a save over a file that
        /// did not load at start, and has not changed since, replaces it and says so. Since round A3-5 (row
        /// A3-5-X1) there is one refusal: when the file's stamp shows another process wrote it after this
        /// process read its alerts, a save reads the file again first, and if that read does not load (empty,
        /// unparsable, locked) the save answers <see cref="StoreWriteOutcome.RefusedStoreUnreadable"/> and writes
        /// nothing (<see cref="ReloadAlertsIfTheFileChanged"/>). Every caller treats that as "not saved".</para>
        ///
        /// <para>But it gets the quarantine, and that part is NOT decoration. This service's own
        /// writes are narrow — <see cref="UpdateAlert"/> and <see cref="SetAlertEnabled"/> find
        /// nothing to change in an empty catalogue and never call Save — yet
        /// <see cref="UpdateGlobalDefaultsField"/> (and <see cref="UpdateGlobalDefaults"/>) saves unconditionally, and a damaged load makes that
        /// one click replace 80 curated alerts with a bare defaults object. The catalogue is
        /// recoverable from the install package, which is what keeps this out of tier 1; the
        /// operator's overrides are recoverable only from the <c>.rejected-</c> copy.</para>
        ///
        /// <para><b>This file no longer has a second schema pointed at it.</b> Until 2026-08-04
        /// <c>AlertingService</c> read the same path as a JSON ARRAY and wrote one over it. It now
        /// owns <c>alert-thresholds.json</c>; see <c>AlertingService.ThresholdStoreFileName</c>.</para>
        /// </summary>
        private ConfigLoadOutcome _load = ConfigLoadOutcome.Missing;

        private string? _quarantine;

        /// <summary>True when alert-definitions.json exists and did not load, so no alert definition is in force.</summary>
        public bool IsStoreDamaged { get { lock (_lock) return _load is ConfigLoadOutcome.Unreadable or ConfigLoadOutcome.Empty; } }

        /// <summary>What to do about it. The ONE register — never a locally written sentence.</summary>
        public string DescribeStoreRecovery()
        {
            lock (_lock) return ConfigFileHelper.DescribeStoreRecovery(_load, _quarantine);
        }

        public AlertDefinitionService(ILogger<AlertDefinitionService> logger)
            : this(logger, null) { }

        /// <param name="definitionsFilePath">
        /// Test seam (house pattern — AdminAuthService's configPathOverride, OwnerAssignmentStore's
        /// pathOverride): null ⇒ the real Config/ path, exactly as before.
        /// </param>
        internal AlertDefinitionService(ILogger<AlertDefinitionService> logger, string? definitionsFilePath)
        {
            _logger = logger;

            if (definitionsFilePath != null)
            {
                _filePath = definitionsFilePath;
            }
            else
            {
                // Try config/ (published layout) first, then Config/ (dev layout). On Windows these
                // resolve to one directory; the probe matters only where the case is meaningful.
                var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                _filePath = Path.Combine(baseDir, "config", "alert-definitions.json");
                if (!File.Exists(_filePath))
                    _filePath = Path.Combine(baseDir, "Config", "alert-definitions.json");
            }

            // An install UPGRADED over an older one keeps its own alert-definitions.json - the
            // installer ships it onlyifdoesntexist, AutoUpdateService copies the operator's copy
            // back over the package's, SQLTriageUpdater never overwrites it, and the service
            // deploy script never copies the publish config folder. So a catalogue property added
            // after that install shipped never arrives on its own. valueKind is one, and it is
            // the only switch that stops six alerts comparing a since-startup counter total to a
            // per-second threshold: without this line the rate fix reaches fresh installs only,
            // and the installs actually firing the false Criticals keep firing them. Adds absent
            // allow-listed properties, never changes a value already in the file, and announces
            // and returns on any problem rather than replacing the store. signalKind is merged the same way,
            // for display only: routing reads the kind from the embedded catalogue (ProductSignalKinds).
            AlertDefinitionMigrator.EnsureShippedProperties(_filePath, _logger);

            // Ruling 2026-08-25 06:53 #7. EnsureShippedProperties only ADDS absent allow-listed
            // properties, so it cannot reach an alert whose MEASUREMENT was re-based - every field
            // changed at once and all of them are already present. wait_time_anomaly is that case:
            // it moved from a raw wait-millisecond total (firing on an idle instance against a
            // core-count-scaled ceiling) to the signal-wait ratio, and an upgraded install kept the
            // old alert entirely. This re-bases such an alert to the shipped definition, but ONLY when
            // the installed one hashes to a definition this product itself shipped and has retired -
            // an operator-tuned threshold or query matches no signature and is left exactly as it is.
            AlertDefinitionMigrator.RepairSupersededDefinitions(_filePath, _logger);

            // Lane alert-cadence-tiers (2026-10-15, I7): the cadence tiers moved every shipped frequency and the reminder
            // period. An installed value this product shipped moves to the new one; an operator's own value is kept.
            AlertDefinitionMigrator.MoveShippedSettings(_filePath, _logger);

            Load();
        }

        public AlertDefinitionsFile GetDefinitions()
        {
            lock (_lock) return _definitions;
        }

        public AlertGlobalDefaults GetGlobalDefaults()
        {
            lock (_lock) return _definitions.GlobalDefaults;
        }

        public List<AlertDefinition> GetAllAlerts()
        {
            lock (_lock) return _definitions.Alerts.ToList();
        }

        public List<AlertDefinition> GetEnabledAlerts()
        {
            lock (_lock) return _definitions.Alerts.Where(a => a.Enabled).ToList();
        }

        public List<AlertCategory> GetCategories()
        {
            lock (_lock) return _definitions.Categories.ToList();
        }

        public AlertDefinition? GetAlert(string alertId)
        {
            lock (_lock) return _definitions.Alerts.FirstOrDefault(a => a.Id == alertId);
        }

        public List<AlertDefinition> GetAlertsByCategory(string categoryId)
        {
            lock (_lock) return _definitions.Alerts.Where(a => a.Category == categoryId).ToList();
        }

        /// <summary>
        /// Returns the effective cooldown for an alert (per-alert override or global default).
        /// </summary>
        public TimeSpan GetCooldown(AlertDefinition alert)
        {
            // INV-Q2a (lane service-first-U3): 0 means "not set", as it does for nextAlertDelayMinutes; the Alerts edit
            // form used to save 0 here for every shipped alert. Guard: QuietCauseDispatchTests.
            // B0-1: a global reminder below 1 (an emptied box saved as 0 by an older build) is read as 1 minute.
            var minutes = alert.CooldownMinutes is > 0 ? alert.CooldownMinutes.Value
                : Math.Max(AlertGlobalRanges.ReminderMin, _definitions.GlobalDefaults.CooldownMinutes);
            return TimeSpan.FromMinutes(minutes);
        }

        // INVARIANT (K7a, lane antigravity-waves-1-7-land): a save that failed is never shown as saved. The
        // writers below return the outcome; a page tests it BEFORE its "saved" toast and its audit row.
        // Guard: SettingsSaveOutcomeCensusTests (a page method that drops the outcome and then shows success is red).
        //
        // WHOLE-DEFINITION REPLACE. UpdateAlert puts the object it is handed in place of the stored one. Its ONE
        // product caller is the Full Edit form of Pages/Alerts.razor (SaveEdit: the editor is a form, the last writer
        // wins). A save of ONE field never comes here: it goes through UpdateAlertField, below.
        // Tripwire (it reads the callers' TEXT): A3FixAlertEditTests.A3_4_R3_source_text_the_whole_object_writers_have_only_their_ruled_callers.
        public StoreWriteOutcome UpdateAlert(AlertDefinition updated)
        {
            StoreWriteOutcome outcome;
            lock (_lock)
            {
                if (!ReloadAlertsIfTheFileChanged(out var reloaded))
                    return StoreWriteOutcome.RefusedStoreUnreadable;   // UpdateAlert: the file changed and did not re-read; nothing is written over it (A3-5-X1)
                var index = _definitions.Alerts.FindIndex(a => a.Id == updated.Id);
                if (index < 0)
                {
                    if (!reloaded) return StoreWriteOutcome.NothingToWrite;   // UpdateAlert: the alert id is not in the store: nothing is changed
                    outcome = StoreWriteOutcome.NothingToWrite;   // UpdateAlert: gone from the file another process wrote; the re-read changed what this service holds, so the subscribers are told below
                }
                else
                {
                    // alerts-r2-11: mutate, then persist. On a WriteFailed (disk full, ACL, locked file)
                    // the in-memory model is rolled back so this service keeps reporting the value that is
                    // actually on disk — the page re-renders the OLD value and toasts a failure, instead
                    // of showing the new value and a green "saved" over a write that never landed and would
                    // revert on the next restart.
                    var previous = _definitions.Alerts[index];
                    _definitions.Alerts[index] = updated;
                    outcome = Save();
                    if (outcome == StoreWriteOutcome.WriteFailed)
                        _definitions.Alerts[index] = previous;
                }
            }
            OnDefinitionsChanged?.Invoke();
            return outcome;
        }

        // -- Round A3-4, row A3-4-R3: ONE FIELD, set on what the service holds NOW --
        // INVARIANT: a save of one alert, or of the global settings, changes ONLY the field(s) its control edits,
        // applied to what this service holds at that moment, under its lock. A save that did not land changes
        // nothing in the service. No page or component changes an object this service holds: a caller names the
        // alert by its id and hands over the edit, and never sends an object of its own.
        // HOW (the one shared thing): UpdateAlertField and UpdateGlobalDefaultsField take a COPY of the stored object through its
        // JSON contract, apply the edit to the copy, put the copy in place and save. On WriteFailed the previous
        // object goes back. So an object a caller read earlier (GetAlert, GetAllAlerts, GetGlobalDefaults) is never
        // changed by a save, and an old object a caller still holds is never written over a newer stored one.
        // WHY: before this, a row of /alerts sent its whole row object. When another session's Full Edit had
        // replaced the stored definition, the row's next save wrote the old object over it and the Full Edit was
        // lost with no message. The Global Settings grid lost another session's setting the same way.
        // CALLERS: the six row handlers of Pages/Alerts.razor, its ToggleAlert (through SetAlertEnabled), its two
        // Global Settings handlers, Pages/CheckValidator.razor EditAlertRow, and AlertNotificationDefaults.Decide
        // and SetCommunityChecks. An edit a PAGE hands over holds an assignment only.
        // Guard: A3FixAlertEditTests (this service) and A3FixAlertsTests (the pages).
        // THE NAMES (ruling A3-4-R4): each of the two begins with a verb of RbacPageGateCensusTests.ActingVerbs
        // ("Update"), so the RBAC page net sees every call of them as a write. Named "Edit..." they were invisible
        // to it. Keep a verb of that list at the front of both names.
        // Guard: A3FixAlertEditTests.A3_4_R4_the_rbac_verb_net_sees_both_field_writers.
        public StoreWriteOutcome UpdateAlertField(string alertId, Action<AlertDefinition> edit)
        {
            StoreWriteOutcome outcome;
            lock (_lock)
            {
                if (!ReloadAlertsIfTheFileChanged(out var reloaded))
                    return StoreWriteOutcome.RefusedStoreUnreadable;   // UpdateAlertField: the file changed and did not re-read; nothing is written over it (A3-5-X1)
                var index = _definitions.Alerts.FindIndex(a => a.Id == alertId);
                if (index < 0)
                {
                    if (!reloaded) return StoreWriteOutcome.NothingToWrite;   // UpdateAlertField: the alert id is not in the store: nothing is changed
                    outcome = StoreWriteOutcome.NothingToWrite;   // UpdateAlertField: gone from the file another process wrote; the re-read changed what this service holds, so the subscribers are told below
                }
                else
                {
                    var previous = _definitions.Alerts[index];
                    var next = CopyOf(previous);
                    edit(next);   // UpdateAlertField: the edit goes on the COPY, never on the object a caller may hold
                    _definitions.Alerts[index] = next;
                    outcome = Save();
                    if (outcome == StoreWriteOutcome.WriteFailed)
                        _definitions.Alerts[index] = previous;   // UpdateAlertField: a save that did not land changes nothing: the previous object goes back
                }
            }
            OnDefinitionsChanged?.Invoke();
            return outcome;
        }

        /// <summary>The global settings twin of <see cref="UpdateAlertField"/> (round A3-4, row A3-4-R3; the invariant is at
        /// UpdateAlertField): the edit is applied to a copy of the settings this service holds NOW
        /// (<see cref="AlertNotificationDefaults.Clone"/>, the settings' own JSON contract), the copy is put in place
        /// and saved, and on WriteFailed the previous object goes back. Guard: A3FixAlertEditTests, A3FixAlertsTests.</summary>
        public StoreWriteOutcome UpdateGlobalDefaultsField(Action<AlertGlobalDefaults> edit)
        {
            StoreWriteOutcome outcome;
            lock (_lock)
            {
                if (!ReloadAlertsIfTheFileChanged(out _))
                    return StoreWriteOutcome.RefusedStoreUnreadable;   // UpdateGlobalDefaultsField: the file changed and did not re-read; nothing is written over it (A3-5-X1)
                var previous = _definitions.GlobalDefaults;
                var next = AlertNotificationDefaults.Clone(previous);
                edit(next);   // UpdateGlobalDefaultsField: the edit goes on the COPY, never on the object a caller may hold
                _definitions.GlobalDefaults = next;
                outcome = Save();
                if (outcome == StoreWriteOutcome.WriteFailed)
                    _definitions.GlobalDefaults = previous;   // UpdateGlobalDefaultsField: a save that did not land changes nothing: the previous object goes back
            }
            OnDefinitionsChanged?.Invoke();
            return outcome;
        }

        /// <summary>THE ONE COPY of an alert in this service (round A3-4, row A3-4-R3): a round-trip through the
        /// alert's own JSON contract, the same one Pages/Alerts.razor EditAlert makes for the Full Edit form, so a
        /// property added to AlertDefinition later is copied too (AlertCumulativeRateTests guards that round-trip).</summary>
        private static AlertDefinition CopyOf(AlertDefinition alert) =>
            JsonSerializer.Deserialize<AlertDefinition>(JsonSerializer.Serialize(alert))!;

        /// <summary>WHOLE-OBJECT REPLACE of the global settings. NO PRODUCT CALLER since round A3-4 (row A3-4-R3):
        /// every save of a global setting goes through <see cref="UpdateGlobalDefaultsField"/>, which changes only its own
        /// field(s). Internal (it was public), kept for the tests that seed or replace a whole settings object
        /// (ConfigStoreWriteGuardTests, GlobalDefaultsReloadTests, AlertRestartRefireTests, A3FixAlertsTests).
        /// Tripwire (it reads the callers' TEXT):
        /// A3FixAlertEditTests.A3_4_R3_source_text_the_whole_object_writers_have_only_their_ruled_callers.</summary>
        internal StoreWriteOutcome UpdateGlobalDefaults(AlertGlobalDefaults defaults)
        {
            StoreWriteOutcome outcome;
            lock (_lock)
            {
                if (!ReloadAlertsIfTheFileChanged(out _))   // UpdateGlobalDefaults: FIRST, before the settings object is taken
                    return StoreWriteOutcome.RefusedStoreUnreadable;   // UpdateGlobalDefaults: the file changed and did not re-read; nothing is written over it (A3-5-X1)
                var previous = _definitions.GlobalDefaults;
                _definitions.GlobalDefaults = defaults;
                outcome = Save();
                if (outcome == StoreWriteOutcome.WriteFailed)
                    _definitions.GlobalDefaults = previous;
            }
            OnDefinitionsChanged?.Invoke();
            return outcome;
        }

        /// <summary>The enabled switch of one alert. Since round A3-4 (row A3-4-R3) it IS <see cref="UpdateAlertField"/>
        /// with the one field (the one shared thing): the stored definition is replaced by a copy with the switch
        /// set, and an object a caller holds is never written. NothingToWrite: the alert id is not in the store.</summary>
        public StoreWriteOutcome SetAlertEnabled(string alertId, bool enabled) =>
            UpdateAlertField(alertId, a => a.Enabled = enabled);   // SetAlertEnabled: the one field, through UpdateAlertField

        private void Load()
        {
            try
            {
                _definitions = ConfigFileHelper.Load<AlertDefinitionsFile>(
                    _filePath, JsonOptions, out _load, out _quarantine);

                if (IsStoreDamaged)
                    _logger.LogError(
                        "[AlertDefinitions] {Path} exists and did not load ({Outcome}). NO alert definition is in "
                        + "force in this process — no alert can fire and no category will render. Saving any alert "
                        + "setting from here will replace the file with the {Count} definition(s) held in memory, so "
                        + "repair it first if you want the catalogue back. {Recovery}",
                        _filePath, _load, _definitions.Alerts.Count,
                        ConfigFileHelper.DescribeStoreRecovery(_load, _quarantine));
                else if (_load == ConfigLoadOutcome.Missing)
                    _logger.LogWarning("Alert definitions file not found: {Path}", _filePath);
                else
                {
                    _logger.LogInformation("Loaded {Count} alert definitions from {Path}",
                        _definitions.Alerts.Count, _filePath);
                    LogIgnoredSignalKindEdits();
                }
                try { _alertsStampUtc = _loadedStampUtc = FileStampUtc(); } catch { /* the next refresh, and the next save, re-read */ }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load alert definitions");
                _definitions = new AlertDefinitionsFile();
                _load = ConfigLoadOutcome.Unreadable;
                // The file as it stood when this load failed: a save over the SAME file still replaces it and says so
                // (the announce tier); a save after it changed reads it again first (ReloadAlertsIfTheFileChanged).
                try { _alertsStampUtc = FileStampUtc(); } catch { /* the next save reads the file again */ }
            }
        }

        /// <summary>The file's last-write stamp when this process last read or wrote it; MinValue when absent.</summary>
        private DateTime _loadedStampUtc = DateTime.MinValue;

        /// <summary>The file's last-write stamp when this process last read its ALERTS, or last saved; MinValue when
        /// absent. Advanced ONLY by <see cref="Load"/>, by a write-path re-read that loaded
        /// (<see cref="ReloadAlertsIfTheFileChanged"/>) and by this process's own successful <see cref="Save"/>.
        /// NEVER by <see cref="RefreshGlobalDefaultsIfChanged"/>: that reads <c>globalDefaults</c> alone, so after it
        /// the alerts this process holds are still the old ones, and this stamp is what still says so.</summary>
        private DateTime _alertsStampUtc = DateTime.MinValue;

        // -- Round A3-5, row A3-5-X1: a write starts from the FILE when another process changed it --
        // INVARIANT (X): a write of alert-definitions.json starts from the file's content whenever the file's
        // last-write stamp differs from the stamp this process recorded for its alerts (_alertsStampUtc).
        // WHY: the desktop and the Windows service each hold their own AlertDefinitionService over the one file, and
        // the desktop's /alerts page may save while the service runs (the page gates only its engine controls and
        // acknowledgement on HostRole.DefersToHost). The engine tick re-reads globalDefaults ALONE
        // (RefreshGlobalDefaultsIfChanged); the alerts list was read by the constructor only. So one host's save
        // wrote its in-memory alerts over the other host's newer edits: a lost update under a green "saved".
        // HOW (the one shared thing): ReloadAlertsIfTheFileChanged is called FIRST inside lock (_lock), before the id
        // lookup and before any copy, by EVERY method that calls Save(): UpdateAlert, UpdateAlertField,
        // UpdateGlobalDefaultsField and UpdateGlobalDefaults. The edit must be applied to what the file holds, so a
        // check inside Save would come too late.
        // WHY RE-READ AND MERGE, not the refusal StoreWriteOutcome.RefusedStoreChangedOnDisk: every alert save changes
        // one field, or one alert by id, so applying it to the file's content loses nothing; a refusal would make the
        // desktop's /alerts page unusable whenever the service saves.
        // THE SHAPES (the file at write time, against what this process loaded):
        //   the stamp is the recorded one            -> no re-read (one stamp read); the save goes on as before,
        //                                               a file that loaded DAMAGED included (it is replaced, and said).
        //   the file is GONE                         -> not refused: nothing newer exists to lose; written from memory.
        //   it changed and loads                     -> _definitions is replaced by the file, _load = Loaded, the
        //                                               quarantine path is cleared, both stamps are advanced; then
        //                                               the edit. An alert the file no longer holds: NothingToWrite.
        //   it changed and is empty or unreadable    -> REFUSED (RefusedStoreUnreadable): nothing changes in memory
        //                                               or on disk, no .rejected- copy, one Warning per hour, the
        //                                               stamp is not advanced, so the next save tries again.
        //   the re-read loaded, then the save fails  -> memory holds the file's content without this edit: WriteFailed.
        // LIMITS: (1) there is no cross-process lock, so two processes that save inside the same few milliseconds
        // still race and the last writer wins. (2) A change that leaves the stamp equal is not seen (the limit
        // GlobalDefaultsReloadTests.WithTheStampUnchanged_noReadHappens pins for the tick).
        // Guard: A3FixAlertCrossHostTests (one fact per shape; Every_writer_that_saves_checks_the_file_first reads
        // the IL: every method of this class that calls Save calls this first).

        /// <summary>The write-path check of invariant (X), above. The caller holds <see cref="_lock"/>. True = go on
        /// with the save; false = refuse it. <paramref name="reloaded"/>: this call replaced <c>_definitions</c> with
        /// the file's content. The read is ConfigFileHelper.ReadQuietly: no <c>.rejected-</c> copy, no log line of its
        /// own. A stamp that cannot be read is not known to be unchanged, so the file itself answers.</summary>
        private bool ReloadAlertsIfTheFileChanged(out bool reloaded)
        {
            reloaded = false;
            DateTime? stamp;
            try { stamp = FileStampUtc(); }
            catch (Exception) { stamp = null; }
            if (stamp == _alertsStampUtc) return true;   // ReloadAlertsIfTheFileChanged: the file is the one this process's alerts came from

            var fresh = ConfigFileHelper.ReadQuietly<AlertDefinitionsFile>(_filePath, JsonOptions, out var read);
            if (read == ConfigLoadOutcome.Missing) return true;   // ReloadAlertsIfTheFileChanged: the file is gone; nothing newer exists to lose
            if (read != ConfigLoadOutcome.Loaded || fresh?.Alerts is null || fresh.GlobalDefaults is null)
            {
                WarnRefreshFailure("the file changed after this process read it and did not re-read (" + read
                    + "); the save was refused, nothing was written over it, and the next save reads it again");
                return false;   // ReloadAlertsIfTheFileChanged: refused, nothing changed
            }

            _definitions = fresh;
            _load = ConfigLoadOutcome.Loaded;
            _quarantine = null;
            if (stamp.HasValue)
            {
                _alertsStampUtc = stamp.Value;
                _loadedStampUtc = stamp.Value;
            }
            reloaded = true;
            return true;
        }

        /// <summary>When each distinct re-read failure was last logged, so a stuck file warns once an hour, not every tick.</summary>
        private readonly Dictionary<string, DateTime> _refreshWarnedUtc = new(StringComparer.Ordinal);

        private DateTime FileStampUtc() => File.Exists(_filePath) ? File.GetLastWriteTimeUtc(_filePath) : DateTime.MinValue;

        /// <summary>
        /// the one this process last loaded, so a switch written by the other host (the desktop's "Watch my servers
        /// and pop up alerts", read by the Windows service) takes effect on the next tick with no restart. Cheap
        /// when the stamp is unchanged: one stamp read, no file read. The <c>alerts</c> list is never reloaded here,
        /// and <c>_alertsStampUtc</c> is never advanced here: a later SAVE in this process sees by it that the alerts it
        /// holds are older than the file, and reads the file first (<see cref="ReloadAlertsIfTheFileChanged"/>, round
        /// A3-5, row A3-5-X1; guard: A3FixAlertCrossHostTests).
        ///
        /// <para><b>Changes NOTHING on a failed re-read</b> (a locked file, a sharing violation, unparsable JSON):
        /// <c>globalDefaults</c>, the alerts, the load outcome, the quarantine path and <see cref="IsStoreDamaged"/>
        /// stay as they were, no <c>.rejected-</c> copy is taken (the read is ConfigFileHelper.ReadQuietly, never
        /// Load), one Warning is logged per distinct failure per hour, and the stamp is not advanced, so the next
        /// tick retries. Called by <see cref="AlertEngineGate.CommunitySwitchAllows(bool, AlertDefinitionService?)"/> and first in
        /// AlertEvaluationService.EvaluateAllAsync. Guard: GlobalDefaultsReloadTests.</para>
        /// </summary>
        internal void RefreshGlobalDefaultsIfChanged()
        {
            DateTime stamp;
            try { stamp = FileStampUtc(); }
            catch (Exception ex) { WarnRefreshFailure(ex.GetType().Name + ": " + SafeErrorText.ForSharedStore(ex, _logger)); return; }

            lock (_lock) { if (stamp == _loadedStampUtc) return; }

            var fresh = ConfigFileHelper.ReadQuietly<AlertDefinitionsFile>(_filePath, JsonOptions, out var outcome);
            if (outcome != ConfigLoadOutcome.Loaded || fresh?.GlobalDefaults is null)
            {
                WarnRefreshFailure("the file did not re-read (" + outcome + ")");
                return;
            }

            lock (_lock)
            {
                _definitions.GlobalDefaults = fresh.GlobalDefaults;
                _loadedStampUtc = stamp;   // RefreshGlobalDefaultsIfChanged: the globals' stamp ALONE, never _alertsStampUtc (the alerts were not read here)
            }
        }

        private void WarnRefreshFailure(string what)
        {
            var now = DateTime.UtcNow;
            lock (_refreshWarnedUtc)
            {
                if (_refreshWarnedUtc.TryGetValue(what, out var last) && now - last < TimeSpan.FromHours(1)) return;
                _refreshWarnedUtc[what] = now;
            }
            _logger.LogWarning("[AlertDefinitions] Could not re-read the alert settings in {Path}: {What}. The settings "
                + "already loaded stay in force and the next check retries.", _filePath, what);
        }

        /// <summary>
        /// product's. An operator-file kind that differs from the embedded catalogue's is IGNORED for routing
        /// (ProductSignalKinds wins), and this says so once per load, in one line naming every such alert.
        /// Guard: SignalKindMergeTests.
        /// </summary>
        private void LogIgnoredSignalKindEdits()
        {
            var ignored = _definitions.Alerts
                .Where(a => !string.IsNullOrWhiteSpace(a.SignalKind))
                .Where(a => ProductSignalKinds.KindOf(a.Id) is string product
                            && !string.Equals(product, a.SignalKind!.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Id)
                .ToList();
            if (ignored.Count > 0)
                _logger.LogInformation("[AlertDefinitions] The signalKind set in {Path} for {Alerts} differs from the "
                    + "product's and is ignored: whether an alert is a cause or a symptom comes from the product, so a "
                    + "file edit cannot silence an alert.", _filePath, string.Join(", ", ignored));
        }

        // EVERY caller of Save calls ReloadAlertsIfTheFileChanged FIRST, under _lock (round A3-5, row A3-5-X1; the
        // invariant is above that method). A new writer does the same. Guard, from the IL:
        // A3FixAlertCrossHostTests.Every_writer_that_saves_checks_the_file_first.
        private StoreWriteOutcome Save()
        {
            // Announced, not refused — see _load. Fires exactly once per damaged load, because a
            // successful write makes the store Loaded, and it is the only record of the moment the
            // damaged catalogue stopped existing.
            var replacingDamage = _load is ConfigLoadOutcome.Unreadable or ConfigLoadOutcome.Empty;

            try
            {
                ConfigFileHelper.Save(_filePath, _definitions, JsonOptions);

                if (replacingDamage)
                    _logger.LogWarning(
                        "[AlertDefinitions] {Path} did not load ({Outcome}) and has now been REPLACED by the "
                        + "{Count} definition(s) held in memory. Every alert the damaged file defined, and every "
                        + "enable/disable set against it, is gone from the live file. {Recovery}",
                        _filePath, _load, _definitions.Alerts.Count,
                        ConfigFileHelper.DescribeStoreRecovery(_load, _quarantine));

                _load = ConfigLoadOutcome.Loaded;
                _quarantine = null;
                try { _alertsStampUtc = _loadedStampUtc = FileStampUtc(); } catch { /* the next refresh, and the next save, re-read our own write */ }
                _logger.LogInformation("Saved {Count} alert definitions", _definitions.Alerts.Count);
                return StoreWriteOutcome.Saved;
            }
            catch (Exception ex)
            {
                // alerts-r2-11: the write was permitted and then failed (disk full, ACL, locked
                // file). Reported, not swallowed, so the caller can stop the page toasting "saved"
                // over a write that never reached disk and would revert on the next restart.
                _logger.LogError(ex, "Failed to save alert definitions");
                return StoreWriteOutcome.WriteFailed;
            }
        }
    }
}
