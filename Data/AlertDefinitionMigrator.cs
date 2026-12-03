/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data
{
    /// <summary>
    /// Adds shipped CATALOGUE FACTS that an INSTALLED alert-definitions.json never received,
    /// without changing any value already in it.
    ///
    /// <para>WHY THIS EXISTS. An upgraded install keeps its own copy of
    /// Config/alert-definitions.json, by four independent mechanisms: installer/SQLTriage.iss
    /// ships it <c>onlyifdoesntexist</c>; AutoUpdateService lists it in ProtectedConfigFiles and
    /// copies the operator's copy back OVER the package's; tools/SQLTriageUpdater lists it in
    /// ProtectedConfig as never overwritten; and the service deploy script deliberately never
    /// copies the publish config folder. That is correct for the operator's enable/disable and
    /// threshold edits, and wrong for a property the SOFTWARE needs in order to read the alert's
    /// number correctly.</para>
    ///
    /// <para>The property that forced this is <c>valueKind</c>. Six shipped alerts query a
    /// cumulative counter, and <c>valueKind: "cumulative_counter"</c> is the only switch that
    /// makes the evaluator difference two samples instead of comparing a since-startup total to a
    /// per-second threshold. Ship the marker only in the packaged file and the fix reaches fresh
    /// installs alone - while the installs that have been firing permanent false Criticals, which
    /// are the entire reason the fix exists, go on firing them. Proved by execution against a byte
    /// copy of a real install's file on 2026-08-24: all six read back IsCumulativeCounter=false.
    /// Same shape, same remedy as ScriptConfigurationMigrator under ruling 2026-08-23 #4.</para>
    ///
    /// <para>ONLY ABSENT PROPERTIES, AND ONLY FROM AN ALLOW-LIST. See
    /// <see cref="MergeableProperties"/>: a blanket "add anything the installed file lacks" merge
    /// would be wrong, because the writer omits nulls
    /// (<c>JsonIgnoreCondition.WhenWritingNull</c>), so an operator who CLEARED a per-alert
    /// setting leaves that property absent - and re-adding the shipped value would silently undo
    /// the operator's edit. The allow-list holds only properties that describe what the alert's
    /// query MEASURES, which no operator surface can set.</para>
    ///
    /// <para>ALERTS THEMSELVES ARE NEVER ADDED OR REMOVED. An alert present in the shipped file
    /// and absent from the installed one stays absent, and vice versa. A new alert appearing on an
    /// upgrade would start notifying a client about a condition nobody chose to watch; that is a
    /// ruling, not a migration. This closes a property gap and nothing else.</para>
    ///
    /// <para>ONE DECIDED EXCEPTION TO "never changes a value": A SUPERSEDED DEFINITION IS RE-BASED,
    /// AND ONLY WHEN IT IS BYTE-FOR-BYTE THE ONE THIS PRODUCT SHIPPED. <see cref="TryMerge"/> still
    /// only ADDS absent allow-listed properties. <see cref="TryRepairSupersededDefinitions"/> is the
    /// separate, hash-gated path added under ruling 2026-08-25 06:53 #7, which folded
    /// <c>wait_time_anomaly</c>'s re-base (its measurement changed from a raw wait-millisecond total
    /// to the signal-wait ratio, so its query, unit, thresholds, name and description all changed at
    /// once) into this delivery mechanism, because no allow-list widening can reach a re-base: those
    /// properties are all PRESENT in an installed file, and "present" is what the merge refuses to
    /// touch. The repair replaces an alert's measurement-defining catalogue facts with the shipped
    /// values ONLY when the installed ones hash to a signature this product itself shipped and has
    /// since retired (<see cref="SupersededDefinitionSignatures"/>). An operator who tuned any of
    /// those facts — a threshold, the query — has an alert that matches no known signature, and it is
    /// left exactly as they left it, measurement and all. Operator SETTINGS (enable/disable, cooldown,
    /// channels, escalation, send-email) are never in the replaced set and survive untouched, with one
    /// declared exception: <see cref="SupersededDefinitionCarries"/> names, per alert, an operator-owned
    /// field a re-base also moves, and only where the installed field still holds the value this
    /// shape, same discipline as <c>ScriptConfigurationMigrator.TryRepairSupersededOutputQueries</c>.
    /// ruling 1); the mechanism carries whatever the shipped catalogue holds and does not pick it.</para>
    ///
    /// <para>THE WHOLE FILE IS RE-SERIALISED, deliberately, and that is a weaker promise than
    /// ScriptConfigurationMigrator's byte splice - because it can afford to be. This file is
    /// already rewritten end to end by the product itself: AlertDefinitionService.Save serialises
    /// the TYPED model on every enable/disable, threshold edit and global-defaults save, which
    /// drops any property the model does not carry. The merge here goes through JsonNode, which
    /// carries every property including ones the model never models, so it preserves strictly MORE
    /// than the app's own writer does. What it does not promise is byte-identical whitespace.</para>
    ///
    /// <para>AN UNREADABLE STORE IS NOT REPLACED WITH DEFAULTS (the config-store write-guard
    /// convention). Unreadable, unparseable, not a JSON object, or no <c>alerts</c> array: it
    /// announces at Warning and returns having written nothing, and never throws - the caller is a
    /// constructor.</para>
    /// </summary>
    internal static class AlertDefinitionMigrator
    {
        /// <summary>The shipped defaults are embedded so this does not depend on the installer
        /// having delivered a second copy. SQLTriage.csproj embeds Config\alert-definitions.json;
        /// the name is resolved by suffix because MSBuild's logical-name mangling is an
        /// implementation detail.</summary>
        private const string ShippedResourceSuffix = "Config.alert-definitions.json";

        /// <summary>
        /// The JSON property names this merge is allowed to add, and the rule for adding to the
        /// list: a property belongs here only if it states what the alert's query MEASURES, and
        /// no operator surface can set or clear it. <c>valueKind</c> qualifies - it says the query
        /// returns a running total rather than the quantity the thresholds describe, it is a fact
        /// about the SQL and not a preference, and Pages/Alerts.razor has no control for it.
        ///
        /// <para>Counter-example, so the boundary is on record: <c>cooldownMinutes</c> must NEVER
        /// go in here. It is nullable, the operator can clear it to inherit the global default,
        /// and a cleared value is ABSENT from the saved file - indistinguishable from never
        /// received. Adding the shipped value back would revert the operator's edit on the next
        /// start. The same argument rules out primaryChannel, escalationChannel, baselineQueryId
        /// and every other nullable setting.</para>
        ///
        /// <para><c>signalKind</c> qualifies on the second half of the rule: no operator surface sets or clears it
        /// (Pages/Alerts.razor has no control for it). It is a classification, not a measurement, so it stays out of
        /// CatalogueFactsSignature, which skips MergeableProperties. The merged key serves DISPLAY only: routing
        /// reads the kind from the embedded catalogue by id (ProductSignalKinds), never from this file.</para>
        /// </summary>
        /// <para><c>cadenceTier</c> (lane alert-cadence-tiers, 2026-10-15) qualifies the same way: it names the alert's
        /// cadence tier, the Alerts page only DISPLAYS it, and it is a non-nullable string, so it is never cleared to
        /// absent. An install upgraded over a file without it receives the shipped tier.</para>
        internal static readonly string[] MergeableProperties = { "valueKind", "signalKind", "cadenceTier" };

        private static readonly JsonNodeOptions NodeOptions = new()
        {
            // The reader that consumes this file is case-insensitive
            // (AlertDefinitionService.JsonOptions), so the key lookup here matches it: a file the
            // app can read must not be a file the merge misreads as missing its properties.
            PropertyNameCaseInsensitive = true
        };

        private static readonly JsonDocumentOptions DocumentOptions = new()
        {
            // The app's own reader allows comments and trailing commas; this refuses them, which
            // is the safe direction. A commented file is announced and left exactly as it is
            // rather than re-serialised with its comments silently deleted.
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false
        };

        private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

        /// <summary>Reads the shipped defaults out of the assembly manifest. Null when the
        /// resource is absent, which is a build problem and not a reason to fail startup.</summary>
        internal static byte[]? ReadShippedDefaultBytes()
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(ShippedResourceSuffix, StringComparison.OrdinalIgnoreCase));
            if (name is null) return null;

            using var stream = asm.GetManifestResourceStream(name);
            if (stream is null) return null;

            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }

        /// <summary>The embedded defaults decoded as text, BOM stripped if one is ever added.</summary>
        internal static string? ReadShippedDefaults()
        {
            var bytes = ReadShippedDefaultBytes();
            if (bytes is null) return null;

            var text = new UTF8Encoding(false).GetString(bytes);
            return text.Length > 0 && text[0] == '\uFEFF' ? text.Substring(1) : text;
        }

        /// <summary>
        /// The pure half. Adds every allow-listed property that the shipped catalogue defines and
        /// the installed one does not carry at all, matched on the alert's <c>id</c>. Reports what
        /// it added as "alertId.property". Returns false, with <paramref name="mergedJson"/> null,
        /// when nothing needs adding OR when either input is not a usable definitions document -
        /// the caller writes only on true.
        /// </summary>
        internal static bool TryMerge(
            string installedJson,
            string shippedJson,
            out string? mergedJson,
            out IReadOnlyList<string> added)
        {
            mergedJson = null;
            added = Array.Empty<string>();

            var installedRoot = ParseObject(installedJson);
            var shippedRoot = ParseObject(shippedJson);
            if (installedRoot is null || shippedRoot is null) return false;

            var installedAlerts = ReadAlerts(installedRoot);
            var shippedAlerts = ReadAlerts(shippedRoot);
            if (installedAlerts is null || shippedAlerts is null) return false;

            // Shipped alerts by id. A duplicate id in the shipped file is an authoring mistake;
            // the first wins, so the merge is deterministic either way.
            var shippedById = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in shippedAlerts)
            {
                if (node is not JsonObject obj) continue;
                var id = ReadString(obj, "id");
                if (id is null || shippedById.ContainsKey(id)) continue;
                shippedById[id] = obj;
            }

            var keys = new List<string>();
            foreach (var node in installedAlerts)
            {
                if (node is not JsonObject installedAlert) continue;
                var id = ReadString(installedAlert, "id");
                if (id is null || !shippedById.TryGetValue(id, out var shippedAlert)) continue;

                foreach (var property in MergeableProperties)
                {
                    // Present, even as an explicit null, means the installed file has an answer
                    // for this property and the merge is not entitled to a second opinion.
                    if (HasProperty(installedAlert, property)) continue;

                    var value = ReadProperty(shippedAlert, property);
                    if (value is null) continue;             // shipped says nothing either

                    installedAlert[property] = value.DeepClone();
                    keys.Add(id + "." + property);
                }
            }

            if (keys.Count == 0) return false;

            var text = installedRoot.ToJsonString(WriteOptions);

            // Match the file's own line endings. A raw newline cannot appear inside a JSON string
            // token in the output (the serialiser escapes it as \n), so this only touches the
            // newlines the serialiser itself wrote.
            if (installedJson.Contains("\r\n", StringComparison.Ordinal))
                text = text.Replace("\n", "\r\n", StringComparison.Ordinal);

            mergedJson = text;
            added = keys;
            return true;
        }

        /// <summary>
        /// The IO half, called from the loader before it reads the file. Announces and returns
        /// rather than throwing or overwriting; writes only when at least one property was added,
        /// so a second run is a no-op.
        /// </summary>
        internal static IReadOnlyList<string> EnsureShippedProperties(string configPath, ILogger logger)
        {
            try
            {
                if (!File.Exists(configPath)) return Array.Empty<string>();

                var shipped = ReadShippedDefaults();
                if (shipped is null)
                {
                    logger.LogWarning(
                        "The shipped alert definitions are not embedded in this build, so catalogue properties this install never received cannot be added to {Path}. The installed file is left exactly as it is, and any alert missing valueKind goes on comparing a running total to a rate threshold",
                        configPath);
                    return Array.Empty<string>();
                }

                string installed;
                Encoding encoding;
                try
                {
                    // A DETECTING reader, so a file the operator saved with a byte-order mark is
                    // written back with one. Same reason as ScriptConfigurationMigrator.
                    using var reader = new StreamReader(
                        configPath, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
                    installed = reader.ReadToEnd();
                    encoding = reader.CurrentEncoding;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Could not read {Path} to check it for catalogue properties this install never received. It has NOT been replaced or rewritten - whatever is in it is still what runs",
                        configPath);
                    return Array.Empty<string>();
                }

                if (ParseObject(installed) is null)
                {
                    logger.LogWarning(
                        "{Path} is not a plain JSON object this migration can read (a comment, a trailing comma or a syntax error will do it), so catalogue properties cannot be merged into it. It has NOT been replaced with the shipped defaults",
                        configPath);
                    return Array.Empty<string>();
                }

                if (!TryMerge(installed, shipped, out var merged, out var added) || merged is null)
                    return Array.Empty<string>();

                File.WriteAllText(configPath, merged, encoding);

                logger.LogInformation(
                    "Added {Count} shipped alert property value(s) to {Path} that this install never received: {Added}. This install was upgraded over a config that predates them; every value already in the file, including every threshold and enable/disable, is unchanged",
                    added.Count, configPath, string.Join(", ", added));

                return added;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Could not check {Path} for catalogue properties this install never received. The installed file is unchanged",
                    configPath);
                return Array.Empty<string>();
            }
        }

        // ── Re-basing a superseded definition (ruling 2026-08-25 06:53 #7) ──────────────────

        /// <summary>
        /// The catalogue facts a re-base replaces on a matched alert, taken verbatim from the shipped
        /// definition of the same id: what it measures (<c>query</c>, <c>unit</c>, <c>operator</c>,
        /// <c>valueKind</c>), the bands it fires on (<c>thresholds</c>), and the words the client sees
        /// (<c>name</c>, <c>description</c>). A property absent from the shipped alert is REMOVED from
        /// the installed one, which is how <c>wait_time_anomaly</c> loses the <c>valueKind</c> it
        /// carried as a raw counter — a ratio of two cumulative columns is scale-free and must not be
        /// differenced. Operator SETTINGS (enabled, cooldownMinutes, channels, escalation, sendEmail,
        /// includeInDailySummary, excludeFromDailySummary, nextAlertDelayMinutes, baseline*) are deliberately NOT here.
        /// </summary>
        /// <para><c>queryMode</c> joined the list on 2026-08-28 (strings-r2-04b) and it is the same
        /// kind of fact as the rest: it decides WHICH SQL runs at all, routing the evaluator to a
        /// built-in handler and past the definition's own <c>query</c> field entirely. No operator
        /// surface sets it - Pages/Alerts.razor has no control for it and CheckValidator only displays
        /// it - so it cannot carry an operator's edit. It has to be here for a re-base to land:
        /// <c>io_error</c>'s repair moves its measurement OUT of a hardcoded handler and INTO the
        /// config query, which only takes effect once the installed alert stops carrying
        /// <c>queryMode: "io_error_check"</c>. Without this entry the re-base would install honest SQL
        /// into a field that the stale routing still ignores.</para>
        internal static readonly string[] CatalogueFactProperties =
            { "name", "description", "query", "unit", "operator", "thresholds", "valueKind", "queryMode" };

        /// <summary>
        /// Per alert id, the SHA-256 signatures of definitions this product shipped for it and has
        /// since re-based. A signature covers the MEASUREMENT and FIRING facts only — query (line
        /// endings normalised), unit, operator, and the two thresholds — see
        /// <see cref="DefinitionSignature"/>. A match means the operator has touched NONE of those, so
        /// replacing the measurement is honest; a mismatch means an edited (or already-current) alert,
        /// left alone.
        ///
        /// <para>A hash rather than the strings: the point is an EXACT match against something we
        /// shipped, and a multi-line SQL literal in source is one more place a stray character quietly
        /// stops the comparison matching. Same reason ScriptConfigurationMigrator hashes its superseded
        /// output queries. Derived from the alert as it shipped, extracted from git at a4c3a1c (the
        /// fixture Tests/.../prelane-wait-time-anomaly-alert.json) and corroborated against the live
        /// service's own installed copy (2026-08-26), not typed from memory; a test recomputes it from
        /// that fixture so a drift fails loudly.</para>
        ///
        /// <para><b>INVARIANT (change 3301-signatures-fix, 2026-09-26): every non-current body any shipped
        /// build carried for a shipped alert must be re-basable</b>: its signature here when its
        /// measurement differs from the current one, or its catalogue facts in
        /// <see cref="SupersededCatalogueFacts"/> when only its prose or routing differs.
        /// ShippedConfigBodyHistoryCensusTests enforces it from
        /// Tests/SQLTriage.Tests/Fixtures/shipped-config-body-history.json, and
        /// ShippedConfigBodyHistoryCensusTests.Generate_the_history_file_from_git rebuilds that file from
        /// git. A shipped body changed without registering its predecessor goes red there, by id.</para>
        ///
        /// <para><b>AND AS THE APP SAVES IT (fix round 1, A1-2).</b> Any enable/disable or threshold save
        /// rewrites the whole file through the AlertDefinition model (AlertDefinitionService.JsonOptions),
        /// which writes defaults into a body that shipped without them: a0c9566 shipped most alerts with no
        /// operator, and the model writes "greater_than". That saved body hashes differently, so its
        /// signature is registered here too. The history records each body's saved-shape signature beside
        /// the raw one and the census requires both. The round trip uses the CURRENT model; that a0c9566's
        /// own model gives the same shape is believed (same defaults, read at a0c9566), not run, and whether
        /// any client ran a0c9566 (untagged, v0.80.0) is untested.</para>
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> SupersededDefinitionSignatures =
            new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                // wait_time_anomaly as it shipped from a0c9566 (2026-08 v0.80) through a4c3a1c: a raw
                // SUM(wait_time_ms) rate against warning 5000 / critical 15000, unit "milliseconds".
                // It measured 27,167 ms/s on an IDLE instance over a critical of 15,000 - a ceiling
                // that is really "how many cores may be waiting", easier to breach the more CPU a
                // client buys. Ruling D2(b) re-based it on the signal-wait ratio; ruling 06:53 #7
                // folded delivery to existing installs into this migrator. ONE signature covers every
                // shape in the wild: the pre-raw-counter shape (no valueKind) and the raw-counter shape
                // (valueKind added by TryMerge) - valueKind is not hashed - AND the two shipped
                // descriptions this alert has carried, because the description is not hashed either.
                // The live service install (dated 2026-07-31) holds the earlier description over the
                // identical measurement; this signature re-bases it too.
                ["wait_time_anomaly"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "05f81393438efe8859d2961901c75d42acc67f6488287aa9cdf704785d72bb49",

                    "c7d47464b17252d57544011abb18e13022d08ae1017b8e6b96858db7aaf1af4f",
                    "153b1dc5091a782e1e32474eae4592b0b24d2725b5e1ca0eda3601aee16956bb",

                    // Lane live-wait-stats (2026-10-12): the signal-ratio body shipped through 8747725b, whose idle list
                    // was 84 hand-kept types; the current body excludes the canonical 94 (WaitCategoryClassifier).
                    "7092fe7259b04fefb95fd1ff27bc18aa24438cb3db1878fb0b8cdb0aa3257b5a",
                },

                // Twelve alerts whose measurement did not match the words they shipped with. Every
                // signature below is the body as it shipped at 84beb1c, captured before the fix into
                // Tests/.../Fixtures/prelane-cluster2-alerts-84beb1c.json, and every one is proved by
                // AlertDefinitionMigratorCluster2Tests to re-base against the current catalogue.
                //
                // io_error (strings-r2-04b): counted files whose LIFETIME cumulative I/O stall
                // exceeded 5 s, under a Critical named "SQL Server has encountered an I/O error on a
                // database file" with warning 1 - so it fired continuously on healthy servers (PROVED
                // .\new2022: 14 of 33 files after 96 minutes of uptime, suspect_pages empty). Now
                // counts unrepaired suspect pages, and drops queryMode so the config query is what
                // actually runs.
                ["io_error"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "c2bb446df899fe1d5562f36be2c7c0620f5d630648527cd55507a45f2278d998",

                    "9273e7bd8a195e117b28b70f342adc139369ed0494b7f4a309e8ec11d952069a",
                },

                // strings-r1-06, the master-scoping class. All five ran against the hardcoded master
                // connection in ExecuteAlertQueryAsync and so measured master and no user database
                // (PROVED .\new2022: the shipped queries saw 1 file where the instance has 29 across
                // 11 databases). Two of them are Critical and were therefore structurally incapable of
                // ever seeing a user database fill up: log_space_full read master's log at 5.2 percent
                // while a real file on the instance stood at 96.6 percent of its current size, and
                // database_space_full read 19.3 percent while the true worst was 92.5 percent.
                ["disk_space_low"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // Lane antigravity-waves-1-7-land (2026-12-01, class K9, W4-04): the body shipped through 1e948d59, which called
                    // sys.dm_os_volume_stats once per FILE of sys.master_files every 60 s. The current body calls it once per folder,
                    // through VolumeStatsSql.FolderRepresentativesCte (ONLINE representative, ruling K9-R1).
                    "214e3aa5e098940b76d7979d23148ceba2904363286991c22fcb333d70a7e552",

                    "ba524514b53dbcd3b8e8727f3eda1fb17e8fab429076b662691e5089797b7209",
                },
                ["database_space_full"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // Lane antigravity-waves-1-7-land (2026-12-02, gate finding F1, ruling A3-2-R1b): the per-folder CTE body of the lane
                    // branch (db9a1d78..2bd9a3fe, never on main or in a release) whose plain joins cost about the square of the file
                    // count; the current body hashes both joins (VolumeStatsSql.CursorFolderVolumesCte / CursorFolderVolumesJoin).
                    "79f85347ca0208786fd97b3ac0b929df9f23f92b0def80ef211239fbd768e395",

                    // Lane antigravity-waves-1-7-land (2026-12-01, class K9, Form F): the body shipped through 1e948d59, which called
                    // sys.dm_os_volume_stats once per file of the cursor table @f; the current body calls it once per folder
                    // (VolumeStatsSql.CursorFolderVolumesCte).
                    "42cc71fb0b974551e452c27e027934957f12cf595b19f04d045400b3909502a0",

                    "2f57b8cddf4a0fba288f43a90cde3ee0756d2e79e0e8d0f27de514dbb29b2985",

                    // Lane sweep2-class1-1 (2026-09-24). Why: the block before the backup_full_overdue key, at the end of this table.
                    // The v0.80.0 a0c9566 body (no operator property):
                    "3d200e5db9c8a99612a1ba3d8ea0a83f2680845861571d4e1a42fa4a8d3bfde4",
                    // The body shipped da79f3c..4646c96 (the base 4646c96 body, before this lane's guards):
                    "543dd0bc60eee2e4448ebb990e7a25daa67249bc34245aa082592556904bd9e1",
                },
                ["log_space_full"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // Lane antigravity-waves-1-7-land (2026-12-02, gate finding F1, ruling A3-2-R1b): the per-folder CTE body of the lane
                    // branch (db9a1d78..2bd9a3fe, never on main or in a release) whose plain joins cost about the square of the file
                    // count; the current body hashes both joins (VolumeStatsSql.CursorFolderVolumesCte / CursorFolderVolumesJoin).
                    "969c7d2c0a83be74667355ba2430137c9abb72ebd7fb609d804093b31647041f",

                    // Lane antigravity-waves-1-7-land (2026-12-01, class K9, Form F): the body shipped through 1e948d59 (one
                    // sys.dm_os_volume_stats call per file of @f); the current body calls it once per folder.
                    "07c2e4c8d6ed8d2b0217c972e1f73794b52805675c17c76b6923ad0ebe3f4854",

                    "b95b7eb2b3451f599e278e6da158d317736379465d6a2d3300c2f35cda3323dc",

                    // Lane sweep2-class1-1 (2026-09-24). Why: the block before the backup_full_overdue key, at the end of this table.
                    // The v0.80.0 a0c9566 body (no operator property):
                    "32aeceb0f2ec918e43ab59c4886e525d0f9b084da65afeda6b22847213711dbb",
                    // The body shipped da79f3c..4646c96 (the base 4646c96 body, before this lane's guards):
                    "89ce8ceaa071d2760ba11aa578659e9f3088e965b670677b8850eabdcf472ed2",
                },
                ["filegroup_space"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // Lane antigravity-waves-1-7-land (2026-12-02, gate finding F1, ruling A3-2-R1b): the per-folder CTE body of the lane
                    // branch (db9a1d78..2bd9a3fe, never on main or in a release) whose plain joins cost about the square of the file
                    // count; the current body hashes both joins (VolumeStatsSql.CursorFolderVolumesCte / CursorFolderVolumesJoin).
                    "58934653c2e2fa5d5f7c08db5feec8dd8b835f688b03091ca930148b1f2d4ba3",

                    // Lane antigravity-waves-1-7-land (2026-12-01, class K9, Form F): the body shipped through 1e948d59 (one
                    // sys.dm_os_volume_stats call per file of @f); the current body calls it once per folder.
                    "7a7e51ab175c776a7626d016d298b9ba5dabaa3d6be3005f4b9a80b8bbde3f8d",

                    "f502a6d4869427726217c86c6c9e36ac3d44b80e1fc9da37d47fcab50ef69514",

                    // Lane sweep2-class1-1 (2026-09-24). Why: the block before the backup_full_overdue key, at the end of this table.
                    // The v0.80.0 a0c9566 body (no operator property):
                    "d6f7d517e11ca6f2a2fafb314899147c0043b7a25f4a51a870d24f97feea5a58",
                    // The body shipped da79f3c..4646c96 (the base 4646c96 body, before this lane's guards):
                    "d8d3ab68c6540473bd4f741bc9d0bf1cfeb39c44037ce3fed4a995963f04c709",
                },
                // Lane antigravity-waves-1-7-land (2026-12-01, class K4, S3-06): the body shipped from its first release through 1e948d59
                // read the longest waiter with an OUTER APPLY over sys.dm_exec_requests per limiter request; the current body joins one
                // grouped derived table. Same value, same thresholds.
                ["agent_job_history_limiter_long"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "3cc0290b654d35a41a7a732ffffdb4a547d4d095e783eb4bfa719aba9d9ba94a",
                },
                ["vlf_count"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "3ebe212917d830caf528bb07ee106f106941397d95cb810444dad08795c545f9",

                    // Lane sweep2-class1-1 (2026-09-24). Why: the block before the backup_full_overdue key, at the end of this table.
                    // The v0.80.0 a0c9566 body (no operator property):
                    "29c2a57d447969c239fe08d5f97dde4add9c80870b73a82cba37451363ae279a",
                    // The body shipped da79f3c..4646c96 (the base 4646c96 body, before this lane's guards):
                    "8298bba5798c83c0b1b4b5149190a38a0febf57fe54ac88c9cf915b3b1591ed0",
                },

                // strings-r2-05: three sys.dm_io_virtual_file_stats alerts read a SINCE-STARTUP total
                // and asserted a current reading, described a MAX (the worst file) as an "Average",
                // and divided two integers so the result was truncated to whole milliseconds (PROVED
                // .\new2022: the shipped disk_latency_read returned 1 where the true value was 1.625).
                // Because a lifetime average barely moves, they could not recover once breached:
                // io_stall_time stood at 141 ms against a critical of 100, and disk_latency_write at
                // 537 ms against a critical of 50, on an idle healthy instance. Now a windowed delta.
                ["io_stall_time"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "6074d7f80e65454588a689baae8d301bfa948fb006985766d7fbf9d49b0d8f9c",

                    "7edfe96a8abb0f2bcd3350d628f2462371c93891a88e973b417a42ae01a0687f",

                    // Lane service-first-U2 (2026-09-29), L1 stage B (INV-D2, Q-c, Q-d): the body shipped until U2 E13, from gen-1/unregistered.json:
                    "bb825b90191e9156c9958c18ae5c72e009a812defc6ccec0ab713d3e44443301",
                },
                ["disk_latency_read"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "b6485cd9b4e32bc9bf7a1a2c36fab819ad21b18818cc1f1ea99524cc96c1af83",

                    "3b04a070ab4389a26e58eb1c6153219a128a6854b7052ccbe682cc2b3388cce4",

                    // Lane service-first-U2 (2026-09-29), L1 stage B (INV-D2, Q-c, Q-d): the body shipped until U2 E13, from gen-1/unregistered.json:
                    "52c9a2ed2f4df51ed4fee666b3c3c27d6aed42dc16da1d18f2b25d9f08f9004d",
                },
                ["disk_latency_write"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "98c5c4a7450e18e03e559d48dbf61cae7317fedcbf98fa9767b616b4c88cfa3f",

                    "7f673f635d6a5bb21ef8ca931c424151fe4ff96527b9d3a7e973fed089c36a0f",

                    // Lane service-first-U2 (2026-09-29), L1 stage B (INV-D2, Q-c, Q-d): the body shipped until U2 E13, from gen-1/unregistered.json:
                    "71ec0f89603523b895b5ecc3fbf93c267cfce5c2ed22431f41e78b6f3eb1eb85",
                },

                // strings-r2-11: tempdb_contention summed instance-wide PAGELATCH waits from
                // sys.dm_os_wait_stats, which carries neither a database nor a page-type column, so a
                // hot page in any user database was counted as tempdb allocation contention (PROVED
                // .\new2022: 67,059 PAGELATCH_EX waiting tasks summed in). Now reads
                // sys.dm_os_waiting_tasks filtered to database 2 and to allocation pages.
                ["tempdb_contention"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "211d9c4967e33d0450c4beedcba791b385cfa8c4f8ed4a540faa1ab8324eeac7",

                    "e8e8209c0e7e3bf2451511422339254f15ddb215dae6a537ae47b05c4c2a211c",
                    "3c01c49b0c60e515fcd38b41d9893db3de5e1a4f1fcf35b0e815d8254fa3d5a8",

                    // (the alert model writes operator "greater_than"); ShippedConfigBodyHistoryCensusTests' history, savedSignature.
                    "98c5e7da0c05b81fc0635ecdcc19aea8a4f40b880c6ac75113326637566bb072",

                    // Lane ctfp-no-fixed-value rider (2026-10-08): the body shipped from c4e7782d through dev f7b54fa7,
                    // which counted page 0 (the file header page) under the PFS and GAM terms. Its raw DefinitionSignature
                    // and its saved-shape signature (ShippedConfigBodyHistoryCensusTests.AlertSavedSignature) are the
                    // SAME hash, per the history file's entry (signature = savedSignature), so one line registers both.
                    "498c639cef592c02364aaa3c3e5736e44ddf4508cfedb24776d9eae85d944963",
                },

                // strings-r1-03: read ProcessUtilization, the SQL Server PROCESS's share of CPU, under
                // a description that said "Total processor utilization" (PROVED .\new2022, both values
                // off the same ring-buffer record: ProcessUtilization 0 while total was 6). The
                // measurement is unchanged and correct for the question the alert asks; only the words
                // and the name were wrong, so only they were re-based. Its signature is registered all
                // the same, because a re-base is the only way an existing install stops displaying the
                // false claim.
                ["processor_under_utilization"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // Lane antigravity-waves-1-7-land (2026-12-01, class K3, W3-03): this signature is ALSO the body shipped through 1e948d59,
                    // which the SystemHealth filter replaced (the measurement moved for the first time), so it now re-bases the query too.
                    "2d8fb6745eef5ea3ea61400b97d4978078672d5b2c3f3a333b4e7c19eb887d07",
                },

                // strings-r2-07: declared unit "percent_of_average" over a query returning raw elapsed
                // SECONDS with no baseline computed anywhere. The unit was also unrepresentable in the
                // alert editor's Unit control, so opening the alert and saving silently rewrote it to
                // "percent". Re-based to unit "seconds", which is what the query has always returned.
                ["agent_job_long_running"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "3f22bd4a12ae4def600d039f493ae40f76c59a23fdeebd6b9b52a881878db54a",

                    "16cf1dff11fd775c02f53c5213b8b3beab0e3dcfe090c9eab2799170ecd95c70",
                },

                //
                // AlertEvaluationService.IsThresholdBreached is STRICT: value > threshold, never >=.
                // Thirty-one shipped alerts combined that with warning = 1 over a query whose reachable
                // range made 1 the answer, so no operator could make them speak except by typing a
                // threshold below 1. All thirty-one move to warning = 0, which is the same remedy the
                // Alerts lane applied to io_error. Nine also had their query replaced, for the reason
                // recorded beside them. Every signature below is the body as it shipped at 84beb1c,
                // captured before the fix into Tests/.../Fixtures/prelane-cluster1-alerts-84beb1c.json,
                // and each is proved to re-base by AlertDefinitionMigratorCluster1Tests.

                // (a) SIXTEEN yes/no queries - CASE WHEN ... THEN 1 ELSE 0 END - under warning 1, so
                // the capped value 1 was never greater than the threshold and they were silent for
                // ever. PROVED live on NEW2022 that the condition can be PRESENT and the alert still
                // mute: high_risk_linked_servers returned 1 and implicit_column_conversions returned 1,
                // neither able to fire. Seven of them declared unit "count" over a yes/no, so their
                // query now returns the real cardinality and the unit stops lying about what the number
                // means. Three of those seven needed more than a COUNT:
                //   high_risk_linked_servers counted the instance's OWN row in sys.servers, which
                //     carries is_rpc_out_enabled and is_remote_login_enabled on every SQL Server
                //     (PROVED on both NEW2022 and OLD2017), so simply making it fire would have
                //     reported a high-risk linked server on every server in the world. It now requires
                //     is_linked = 1.
                //   public_role_dangerous_permissions read a column that does not exist -
                //     sys.database_permissions has major_id, not object_id - so it did not merely stay
                //     silent, it THREW on every evaluation (PROVED on both instances: "Invalid column
                //     name 'object_id'"). It now counts across every accessible database and excludes
                //     Microsoft's own shipped objects, which a stock instance grants to public in every
                //     database (PROVED: 44 rows before the exclusion, 0 after; the alertable leg was
                //     exercised in a rolled-back transaction - 0 clean, 1 with one user table granted
                //     to public, 0 after rollback).
                //   sql_agent_jobs_without_notifications tested sysjobs steps' on_fail_action, which is
                //     a flow-control action and not a notification. It now reads the notify_level_* and
                //     operator columns, and does not accept a Windows event-log entry as telling a
                //     person anything.
                // strings-r1-04's implicit_column_conversions matched EXPLICIT '%CAST(%' and
                // '%CONVERT(%' in query text, the opposite of an implicit conversion. It now counts
                // plans SQL Server itself flagged with PlanAffectingConvert / ConvertIssue "Seek Plan",
                // capped at the 50 most CPU-expensive plans because the unbounded scan cost 2,625 ms of
                // CPU on a 718-plan cache (MEASURED) against 329 ms bounded.
                // strings-r1-05's cluster_failover compared NodeName against a subquery restricted to
                // the same row by the outer WHERE, so it was false by construction, and it held no
                // prior-owner state so it could not have detected a failover in principle. It is
                // re-based on what the instance can actually see - a cluster node that is not up - and
                // its description now says plainly that a completed failover is invisible from inside
                // SQL Server.
                ["agent_stopped"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "aacd63169839655db3687372b9b8c09f5e36094f21928abd66da4cc04eedefb4",

                    "89bf4e4e382cfd423c8c00ba22273f5110e9b73ee12579918d0fd17e6b00557c",
                },
                ["fulltext_stopped"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "c9da04545ed76be3a64b511d51ff5e1d38c4c77cb8197f896d14f15fd49e3322",

                    "a1dd70293da44f5e91c3f1f3d62a9397911f113b6b2d7cfce2ae0a248f547d49",
                },
                ["dtc_stopped"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "019d64ccfca024f3511920b262741cf98863f85b4dd374004f9c15c8c7c36532",

                    "bc30fcad8f452576afe53bc7760ec8c934590b5e06ff0de4d5ce8cf7d82f15f2",
                },
                ["browser_stopped"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "cf48acc0e92116aa0bd42634599b17b9c116307ab2982d026ebb25dd6ffd33a0",

                    "1cee1cab6b5a12560da11d14d6965ae7e4a03701c5dd55ce3af7aa8bc87cea30",
                },
                ["ssis_stopped"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "8cb58b1b7a87c26381c181e310c9157dc0a2118e5b6f801ea20b9a47259a480e",

                    "9cf640af62805a39e8f93c85ef94ceac4d602d839b69ad1c57f1a4eed298d31a",
                },
                ["sql_analysis_service_stopped"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "ac94b6463040b3fcd1c5a406381ecdaf2c9feed1196d825b7680a4704fb50b56",
                },
                ["sql_reporting_service_stopped"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "d2b3cd5b0368d23c1274142ac5934e4647beb5669dcb4ad8a261dfc500abcd7d",
                },
                ["database_mail_not_configured"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "d85f376dfb58886c19cda7bc27af1c863603b5e00628f30cab328504105713bb",
                },
                ["unencrypted_tcp_connections"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "2e611d869fbf57608390ae16a3186fc324f078381e2a687b6502ac0f4e8b7d2d",
                },
                ["high_risk_linked_servers"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "24777fda69e0c2ec71337bffc8ef11e70f4c3595d5f83d1b4790ddb5198afa6d",
                },
                ["public_role_dangerous_permissions"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "49f8d9ee8f0603448dc49f26f52b7cec3bdd25b558a9521ca08018a3bd34b79c",

                    // Lane sweep2-class1-1 (2026-09-24). Why: the block before the backup_full_overdue key, at the end of this table.
                    // The body shipped 2a4bd5e..4646c96 (the base 4646c96 body, before this lane's guards):
                    "881a4e44c14e8faf157ee5d7bf9dc5c3a39d7cec3aa83ff8e9c9c043ac9af476",
                },
                ["orphaned_sql_agent_jobs"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "06c799bc917c5dbc412cd6a7d8951c317a93a0ddb005f90a17db769e0dd9dd41",
                },
                ["sql_agent_jobs_without_notifications"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "603116ed11a357929854d94910e07a22e907c43fed46c563cffe27ef12b31d38",
                },
                ["auto_update_stats_async"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "926bb4bb2e48a3682a66935c590a27530395411d733544368b35f136778030f9",

                    // Lane sweep2-class1-1 (2026-09-24). Why: the block before the backup_full_overdue key, at the end of this table.
                    // The body shipped 2a4bd5e..4646c96 (the base 4646c96 body, before this lane's guards):
                    "5c79e867d7bad595d8f698857482ad4c9d546609eca5e6c1adb3737184ebcb6d",
                },
                ["implicit_column_conversions"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "3042a5a6648eb37b49f6de324b4d3a669beffa861bf7f0e140144e6decc38db7",

                    "495cc0346b0cf1805c24eaf8e623d50185ffc766ac2cb255111a4589c6404ccf",

                    // Lane bundle-alerts-small M1 (2026-10-19). The body shipped c6a15cc..27116a5 searched the plan
                    // TEXT (CAST(query_plan AS NVARCHAR(MAX)) LIKE '%ConvertIssue=...%'); it now reads the showplan
                    // XML with exist() on PlanAffectingConvert[@ConvertIssue="Seek Plan"]. Same value, same band.
                    "d108904ae3ae8ab094515d47754d623eecef64aa98d66a4c149b8365d80550f5",
                },
                ["cluster_failover"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "72b71d310d93acf51aa1cb3662b6afc601e19fa8ff58c06671f7a6969bc5e9b5",

                    "72dc7ae4706fa641c86ce8bf6a71bf56920bdfcf8452fcdf568e9e9d1517c277",
                },

                // (b) strings-r1-02: low_compression_success_rates shipped the literal
                // "SELECT 0 -- Requires manual review using compression analysis scripts". A constant
                // breaches nothing, whatever the operator types. It now measures the real thing -
                // page_compression_success_count over page_compression_attempt_count across every
                // accessible database - as a percentage under less_than, with no reading published
                // below 1000 attempts instance-wide because a handful of attempts says nothing. PROVED
                // live: 82.1 percent on NEW2022 (2,328 attempts), and a stated-reason NULL on OLD2017,
                // which has not reached the floor.
                ["low_compression_success_rates"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "0cccc1726ad5243fc64fe0e08b1e4ac0143094b10b443b7583a5cc806d7ef435",

                    // Lane sweep2-class1-1 (2026-09-24). Why: the block before the backup_full_overdue key, at the end of this table.
                    // The body shipped 2a4bd5e..4646c96 (the base 4646c96 body, before this lane's guards):
                    "54ff375de07ca3c1940526d293da2b2842eee0f0ed0a054d35864f08f7cf25ba",
                },

                // (c) FIFTEEN occurrence counts under the same warning = 1. These were not silent -
                // they needed TWO occurrences - while every one of their own descriptions named a
                // single one ("A user database is not in ONLINE state", Critical; "A fatal error
                // (severity >= 20) has been logged", Critical; "An Availability Group listener is
                // offline", Critical). Same arithmetic as (a), milder shape, same remedy. Not filed by
                // the hunt: its census looked for the yes/no shape and stopped there. Found by
                // extending that census to every alert whose threshold a single occurrence could not
                // reach, which is what closing strings-r2-06 honestly required.
                ["data_file_autogrow"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "61a25ae693f6c887e552568f5392df5c7ab6e11bab92846d4d9ce8563a471333",

                    "d416df657e6cb9cfded2b07f8c3165a6d73fcd46e6d380e6820333ba12d7a4da",

                    // Lane autogrow-alerts-never-fire (2026-10-15). The body shipped up to 936aff23, which counted
                    // database_file_size_change in system_health .xel, an event that session never records; the body now reads the default trace:
                    "52f280c5d871a18c6aad3f3234b25044baa765318821e3cc7f104ebca784abec",

                    // Lane bundle-alert-windows (2026-10-26). The body shipped up to f74a83de read a fixed 5-minute window, DATEADD(MINUTE, -5, GETDATE()); the window now
                    // follows the period (AlertCadence.LookbackSeconds), so the alert can run at its tier:
                    "866ab89dee5b9fbb8a8c1761a1bb21e8c2e2b59bc32a241efadfe088f387549d",

                    // Lane collector-cadence-and-report (2026-11-19, CC3). The body shipped up to 18fe9a50 read a window of the hourly tier plus 60 s,
                    // DATEADD(SECOND, -3660, GETDATE()); the alert moved to the hygiene tier (6 h), so the window is LookbackSeconds(21600) = 21660 s:
                    "5774cb8191341a7062665f21d595fe01dcc65c4094a706aa0e8e5246a8801248",
                },
                ["log_file_autogrow"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "c538dc25d8a5fa37db418eabc4df11593722c708628864edd66ce02c4284416a",

                    "d8f97ca507e455be1f674c5aac4188e93f31b1377919fc9851c8a22b8883d333",

                    // Lane autogrow-alerts-never-fire (2026-10-15). The body shipped up to 936aff23, which counted
                    // database_file_size_change in system_health .xel, an event that session never records; the body now reads the default trace:
                    "fae41c4428324941c8e28f4bc0e85b0ab9cc764412302e28d2ff794520f73865",

                    // Lane bundle-alert-windows (2026-10-26). The body shipped up to f74a83de read a fixed 5-minute window, DATEADD(MINUTE, -5, GETDATE()); the window now
                    // follows the period (AlertCadence.LookbackSeconds), so the alert can run at its tier:
                    "a40190096e4697710350e7d30911c49582e7ac4d719530d358030ef3a0f7c7cc",

                    // Lane collector-cadence-and-report (2026-11-19, CC3). The body shipped up to 18fe9a50 read a window of the hourly tier plus 60 s,
                    // DATEADD(SECOND, -3660, GETDATE()); the alert moved to the hygiene tier (6 h), so the window is LookbackSeconds(21600) = 21660 s:
                    "65089aa02b57486c4fa8260e9abffae27710941260ed9ac4d7d5b73761b9f68e",
                },
                ["tempdb_autogrow"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "0b0b58ca2e893927a74195614877e7c0b8d248092edad79d9cefbb41065e888c",

                    "6e8426d7db01a515169578fafa5abfe58cdf3df03eccaa45134a05acecf5cc0f",

                    // Lane autogrow-alerts-never-fire (2026-10-15). The body shipped up to 936aff23, which counted
                    // database_file_size_change in system_health .xel, an event that session never records; the body now reads the default trace:
                    "0f0d2a8adf20ea2ccf31c9a2908dad0ccfca8bff7e8f69e201a57491ac21a53d",

                    // Lane bundle-alert-windows (2026-10-26). The body shipped up to f74a83de read a fixed 5-minute window, DATEADD(MINUTE, -5, GETDATE()); the window now
                    // follows the period (AlertCadence.LookbackSeconds), so the alert can run at its tier:
                    "3b55ecf12306caa2e26125938e3b4056a987260b2ca25ad2a57b88eef8d34ad3",

                    // Lane collector-cadence-and-report (2026-11-19, CC3). The body shipped up to 18fe9a50 read a window of the hourly tier plus 60 s,
                    // DATEADD(SECOND, -3660, GETDATE()); the alert moved to the hygiene tier (6 h), so the window is LookbackSeconds(21600) = 21660 s:
                    "831f67c48071981808e92b275f94e725195500d56d75292b7d8489f9cb9c959e",
                },
                ["database_unavailable"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "e2fab527aa787082f8cea56d31601f858c3306631f46ec8b19b69c0a24644c41",

                    // Lane sweep2-class1-1 (2026-09-24). Why: the block before the backup_full_overdue key, at the end of this table.
                    // The v0.80.0 a0c9566 body (no operator property):
                    "2fdbda9312c52073a71c19a9e4572e13d48dd752e584a6b69f33b9e09a62b5d7",
                    // The body shipped 2a4bd5e..4646c96 (the base 4646c96 body, before this lane's guards):
                    "28bc58ccb3cf0d0708498f2c1212cd67670623c3342e72c6f8e182c8f93c9de1",

                    "a41fe5da27581ed7fa0ac966f59d4f722b29d8adf3dc79ccb9f88f08f32d475b",
                },
                ["agent_job_failure"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "df9889cdbb1411fd31d6876c4e5a2706c3989aa7d210bd751ce71494f3c16da5",

                    "4dad002959878c1b12105d6f56e25657523a81a6fde4ac1473fa25986e67887d",

                    // Lane bundle-alert-windows (2026-10-26). The body shipped up to f74a83de read a fixed 5-minute window on the run START (agent_datetime(run_date, run_time)); the window now
                    // follows the period (AlertCadence.LookbackSeconds), so the alert can run at its tier:
                    "cffd059f956abd7899d36cb69c597873f6fbfd646042167183722912cab8e9a3",
                },
                ["agent_job_completion"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "6ec7e524a66034a5d53c420d6a25ebc61af8089b262dba53be8be32944c4d73f",

                    "16c05669e5f614b29acc4d5d6a913bb6ca1fe8e471984cdf2ff23dfe490148e1",

                    // Lane bundle-alert-windows (2026-10-26). The body shipped up to f74a83de read a fixed 5-minute window on the run START (agent_datetime(run_date, run_time)); the window now
                    // follows the period (AlertCadence.LookbackSeconds), so the alert can run at its tier:
                    "8a41b0f9a3e573bfae02267439d4099c2bad58a1de1f9755cc5a8fdb51b7b44c",
                },
                ["ag_failover"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "1f8d822de97dfbc8fdc674df9cd0715240a6a7311d77015183c8b665c77e3219",

                    "a9b4074e43a49b2f05547b29939d1f28945f91460e5076863cff7a0dd8766ef9",
                    "b807ce17b7a58ac9326182264dfdec1c69276bdd9b9b0e662f9afe8e38e73e94",
                },
                ["ag_replica_unhealthy"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "d616ddd90e5e2e1bf9565102b452136ca3cfac27f6ed0cf5ee5ee9c34408a599",

                    "e78a96a816c6217c9a8b71ad86169dbda441e4a8a3255df58494ce5cad2db40d",
                    "23ee314b19e8a03658d29ab3945ebc246c0f14eaf9199517629023b446319caf",
                },
                ["ag_listener_offline"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "48ddd9d64c6f7b8baf9c68b95d4ac7584cf56c84d83c8a15c48e20739767c50e",

                    "b496a5bc2ff8cbcbaec337cbc8eabef922247c51661a1056da829a4f8515791a",
                    "b58f9c403b60deb898867d278b3a6297c08bd5c84455c7629ee600d8c9a2c67a",
                    "e0a70d7cd1fc8e4915dfbb13565aebdea2c69e32916c12fc5c8dd5123581d669",
                },
                ["mirror_status_change"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "b2a63de6cfdd80292fcb9d5e143dc4841313ee6be7c654f00cad2e514dc7af2c",

                    "02aacdeaafe618b40c000f9c0ab13c48609de6aa8a8432edf7737295fe64143a",
                },
                ["error_log_severity"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "1f46c0a641ea432667c463f9ff7417de4990a18a595fa8288375f6fc80758d8f",

                    "a40d71dfe17d04cae0117f424ebfdd2ce7e07cab1b20cde1d6685312a0596347",

                    // (the alert model writes operator "greater_than"); ShippedConfigBodyHistoryCensusTests' history, savedSignature.
                    "582aea7767dd2eb95286df4eced5c5572333da73c96fcc639825030a33eda088",
                },
                ["error_log_fatal"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "b6b6f878b41471bd7412b1282f362334dd41a1c9b7aaf46293b265154e5ddbf6",

                    "220fcf248ec76aa0e0adc9f29f7888a43772bf19cfe382f183edde3abbd08151",

                    // (the alert model writes operator "greater_than"); ShippedConfigBodyHistoryCensusTests' history, savedSignature.
                    "19c1c297c27efaed7820ba378066ae0b933d292b74d4b38d77a1fb56580b5e8c",
                },
                ["config_change"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "8f48da8f89b005a75f52cd8637dcd66f6e8a63794215ad02f77c8bbb278159c6",

                    "6d333fabdd787b1b7eac96217491e45ebe51146704a74788227e5ff9217e6709",
                },
                ["page_verify_disabled"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "f625c9f5c510546dce9dfd6394edc2a36d76539115c4764b682eacd5a2ed3c21",

                    // Lane sweep2-class1-1 (2026-09-24). Why: the block before the backup_full_overdue key, at the end of this table.
                    // The body shipped 2a4bd5e..4646c96 (the base 4646c96 body, before this lane's guards):
                    "f83cd0aee798069b90dea811d38fb273dd567c52810dfa33e4d7329eafa3ec83",
                },
                ["ag_not_ready_automatic_failover"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "64cbb99ccaa01a3352b05e76e8b306ad612988a1a8f5e2c96facceba3ee467f1",

                    "7a08afb5af6929e92ed1eec1563f2f7cd22c58b0d62ef5a9c658d35b646acd77",
                },

                // The same never-fires arithmetic, in the four places cluster 1's own lint could not
                // see it. Its shape reader answered Unknown for every queryMode alert (the query
                // field is dead text) and matched only the literal "THEN 1 ELSE 0 END", so an
                // inverted yes/no and three built-in handlers were exempt BY CONSTRUCTION - the lint
                // reported green with members of its own defect class still in the file. Every
                // signature below is the body as it shipped at 84beb1c, captured into
                // Tests/.../Fixtures/prelane-gate-alerts-84beb1c.json by git show, and each is proved
                // to re-base by AlertDefinitionMigratorGateTests.
                //
                // instance_unreachable and machine_unreachable (both Critical, both enabled) shipped
                // warning 1, and CheckConnectivityAsync returns exactly 1 when the server is
                // unreachable, so a down instance could not fire. They share one signature because
                // their measurement facts were byte-identical: same dead query, same unit, same
                // operator, same threshold, no critical. PROVED by execution against a dead endpoint
                // (127.0.0.1,1) through EvaluateSpecialAlertAsync: no alert at warning 1, an alert at
                // warning 0. machine_unreachable's description is re-based too - it promised a HOST
                // check and runs the same SQL connection test as its sibling.
                ["instance_unreachable"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "299ed7bef9a86f13c50393611c0bc95a3e98467f752906513867e13b745618c7",

                    "dcbffd4686d65d78a338a5bc2696b587cd3b086d190136e5502737725f1d1d22",
                },
                ["machine_unreachable"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "299ed7bef9a86f13c50393611c0bc95a3e98467f752906513867e13b745618c7",
                },

                // deadlock: warning 1 over CountDeadlocksAsync, a COUNT of xml_deadlock_report events,
                // under a description reading "One or more deadlocks detected ... in the last 5
                // minutes". One deadlock returned 1 and said nothing; it took two. PROVED on
                // .\new2022: a real deadlock was generated (victim reported Msg 1205) and the
                // handler's own SQL returned 1.
                ["deadlock"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "782ed0daac7b4d83dbdecac518cd9049b5ebf80fb75de8c798f79021f1b26c31",

                    "cd01a68a514002798421bf11279ce9912145b07a9b02a964836e452faebad9b9",
                    "41affe3fc0e9f8614a5fb34c34242a0c35b241d2caa45e7bba412d9d09507f4a",
                },

                // failed_login_xevent_session: the inverted yes/no. THEN 0 ELSE 1 END, so 1 means the
                // XEvent session is ABSENT - the alertable state - against warning 1 under strict >.
                // Disabled as shipped, so the blast radius was an operator who enabled it and heard
                // nothing, but it is the member that proves the reader's blind spot rather than an
                // argument about it.
                ["failed_login_xevent_session"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "fe40c49862738b193bec86b5a494ff25a02d06f4baed1b9f3ebd443ce5a29882",
                    // Lane vss-blind-alerts (2026-09-25): the body shipped 25e6754..7a7d22f, before guard G4
                    // (see that lane's block at the end of this table; one key per alert, never a second):
                    "51f1c1edba5f921c82eb352a8a707e12e1038b46cb37b1f7438e4c50debb460e",
                    // Lane gemini-tables-build batch 3 (2026-11-05, critic B3-D5): the G4 body shipped 17bfeeb..88cb2dc
                    // (the history file's current entry before this lane), which said "other sessions' requests" for an
                    // event-session read. It now opens with guard G5 (THROW 50008, event sessions);
                    // AlertDefinitionMigratorServerStateGuardTests re-bases it.
                    "94b698ba06c69cf70943c8f3888a4836664474b93cdc91b1a736635438f05454",
                },

                // INVARIANT: every ENABLED shipped alert must be able to produce a value that can cross
                // its own threshold. Two enabled alerts could not, and a shipped-file edit alone reaches
                // fresh installs only, so both are registered here. Each carries TWO signatures, both
                // derived by a script from git (it hashed this alert at every one of the 18 commits that
                // touched Config/alert-definitions.json up to 11e6f88; the project's private evidence archive holds
                // evidence/alerts-that-cannot-fire-2026-09-18/builder/sig-history.py and its .out.txt): the
                // body as it shipped from 6f15efe (2026-03-27) through 11e6f88 (build 4078), captured
                // verbatim into Tests/.../Fixtures/prelane-q14-alerts-11e6f88.json; and the same body as
                // v0.80.0 (a0c9566) shipped it, with no "operator" property, which the model reads as
                // greater_than. Proved to re-base by AlertDefinitionMigratorQ14Tests. What ships in
                // their place is held to the invariant by AlertQueryResultSetCensusTests and
                // AlertQueryPropertyNameCensusTests.
                //
                // sql_response_time: ExecuteScalar reads the FIRST result set, and the query returned
                // a constant SELECT 1 before its DATEDIFF, so the value was always 1 against 1000/2000
                // ms. PROVED live on .\NEW2022 and .\OLD2017 (scout wf_ee2a97c4-5b3). Re-based onto
                // 01:40); queryMode is a CatalogueFactProperty, so the routing travels with the query.
                // SupersededDefinitionCarries below.
                ["sql_response_time"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "0f728df191c74564bd86620de3be12a386980d568cf0142d87e03f228bd4cf40",
                    "7c8f504e94535b11b641ea98c2ef6b05f9bafe929e2c29bce524111837e98813",

                    // body shipped from 4082 (f1c821e) through 4088 (5435f4e), with canBaseline true. The
                    // alert is handler-routed, so a learned baseline on it is inert today and a latent
                    // re-enable the day it is un-routed. Registered so SupersededDefinitionCarries can move
                    // canBaseline to false on an existing install. A2 changes no hashed field, so this is
                    // ALSO the signature of the body that ships now (as processor_under_utilization's was
                    // until class K3 changed its query); WouldChange keeps a carried install from being repaired again.
                    // The accepted cost: an operator who hand-edits this alert's name, description or
                    // canBaseline in the JSON after the upgrade is reset to the shipped value on the next
                    // start. Guarded by AlertDefinitionMigratorLane2Tests, which computes this value from
                    // the 4082 fixture (prelane-alert-correctness-l2-alerts-5435f4e.json).
                    "96d19bed5c88506cf1c46af17710fcf0e743c8bcb4e27ebc1e829e1b995bb2b9",

                    "c4b0ce036e45190b50048fa97352dcdcdabc9292e8a829e286b921d450bc5af7",
                },

                // connection_count: divided by SERVERPROPERTY('MaxConnections'), which is not a
                // property, so the value was NULL on every server. PROVED live on both instances
                // (the project's private evidence archive, evidence/alerts-that-cannot-fire-2026-09-18/builder/live/probe-r2-and-props.out.txt).
                // Re-based onto the percentage of the configured 'user connections' limit, or 32767 when
                // SupersededDefinitionCarries below.
                ["connection_count"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "52d1ee63db087cada1374328d16fe367536b823108182a4269ab9b3f2030f1f9",
                    "8897c0379045cdbb39e770809fbee18ea6b5193b074bbdd625dd97a5f8abddec",
                },

                // DATABASEPROPERTYEX(name, 'LastGoodCheckDbTime') and nothing else, filtered the NULLs
                // out and answered ISNULL(MAX(...), 0). On .\OLD2017 (14.0.2130.4, RTM, no CU) that
                // property is NULL for all 8 databases and behaves exactly like an invented property
                // name, while 'Status' on the same databases is not NULL, so the alert read 0 hours for
                // ever and could not fire. DBCC DBINFO's dbi_dbccLastKnownGood on the same instance read
                // real dates (2026-07-29) for 7 of them, and on .\NEW2022 it agreed with the property on
                // all 11 databases. PROVED 2026-09-18 04:29 NZST (the project's private evidence archive,
                // evidence/alerts-that-cannot-fire-2026-09-18/fix2/w3/m1-integrity-sources.out.txt and
                // m2-dbinfo-by-name.out.txt). Re-based onto the property with a DBCC DBINFO fallback that
                // answers no reading, never 0, when neither can be read. THREE signatures, one per body
                // this alert has shipped with, hashed at every commit that touched the file up to 11e6f88
                // (fix2/w3/sig-history-integrity.out.txt): 15 commits e15cb4e..11e6f88 (ISNULL and
                // CONVERT), 2 commits 6f15efe..ea00b7d (no ISNULL, no CONVERT, operator present) and
                // v0.80.0 a0c9566 (no operator). All three shipped the same thresholds and unit.
                ["integrity_check_overdue"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "cf2d11e2914cde94086f2d53e5bde018c521ff3e043b1e58eff786b49d6f74fa",
                    "bebec2779b7c641b3e927b044c46e8eb1700479837bb8b936368b7c85a0c92a1",
                    "8c500d9b701d9d1bc8697cb9fdbc9e415edbc48d4d989b54ebb3c486e5201ef2",

                    // the body shipped from 4082 (f1c821e) through 4088 (5435f4e). With no online user
                    // database readable it answered NULL, which the engine treats as a completed query with
                    // no value, so an alert that could not read its evidence looked like one that read it and
                    // found nothing wrong. PROVED on .\OLD2017 as a login without sysadmin: neither the
                    // property nor DBCC DBINFO yields a date for that login. The shipped query now THROWs a user error
                    // before its final SELECT, which the engine records as an evaluation failure (Unknown)
                    // and ServerAnswerClassifier reads as an answer. Guarded by AlertDefinitionMigratorLane2Tests
                    // and IntegrityUnreadableIsUnknownTests.
                    "39b7e60ef3c5afbc73a1ebfea152b537113588a824bb82ff0ae7d9f971138f1d",

                    // Lane sweep2-class1-1 (2026-09-24). Why: the block before the backup_full_overdue key, at the end of this table.
                    // The body shipped cc24c11..4646c96 (the base 4646c96 body, before this lane's guards):
                    "f005a1275af59db596c516441662958c26d95c8ec2c5ad9d121798a9b2a70a46",
                },

                // ── Lane sweep2-class1-1 (2026-09-24): the database-visibility guards ─────────────────
                // INVARIANT I-1: an alert never gives a reading from a login that cannot SEE every database it
                // reads. The 13 alerts that name sys.databases now open with guard G1 (THROW 50002 when the
                // login lacks VIEW ANY DATABASE); the six that call HAS_DBACCESS add G2 (THROW 50003 when the
                // login can see user databases but enter none); database_unavailable also counts user databases
                // that have sys.master_files rows but no visible sys.databases row (an OFFLINE database on a
                // version that hides its row; a completeness improvement, not a guard). PROVED live on .\OLD2017
                // and .\NEW2022: a login with DENY VIEW ANY DATABASE saw zero user databases and every unguarded
                // body answered 0 or a system-database-only reading.
                // Guarded by AlertDatabaseVisibilityGuardCensusTests. EVERY body these 13 shipped with from
                // v0.80.0 a0c9566 to 4646c96 is registered (10 ids already had a key, and the new hashes are in
                // THOSE sets above, never a second entry for the same id; these three had none), including the
                // eight v0.80.0 bodies with no operator property. Every hash was computed from git at each of the
                // 24 commits that touched the file (34 with merges), and each is proved to re-base onto the guarded body by
                // AlertDefinitionMigratorVisibilityGuardTests over the fixture prelane-class1-1-alerts-4646c96.json.
                // An install where only a threshold was tuned keeps the old query (the signature covers the
                // thresholds); A_threshold_only_edit_keeps_the_old_unguarded_query pins that limit.
                ["backup_full_overdue"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // The v0.80.0 a0c9566 body (no operator property):
                    "b43608472d62eed6e7a94fbce6525f8422f7dccdc5879e7dbf83b32c12720555",
                    // The body shipped 6f15efe..4646c96 (the base 4646c96 body, before this lane's guards):
                    "53891410581c385aa9177280d23346b5acddbb4fffc708d5fba286091d5c83fb",
                    // Lane backup-overdue-alerts-measure-oldest-backup (2026-10-19): the guarded body shipped
                    // 4646c96..bb3e3c9c, which read MAX(DATEDIFF(...)) per database: the age of the OLDEST retained
                    // backupset row. Census: OverdueAlertAgesNewestEventCensusTests (I1). Re-base proved by
                    // BackupOverdueMigratorTests over the fixture prelane-backup-overdue-alerts-bb3e3c9c.json.
                    "0e065ba1254647b9f530988f336c4982ce80f3baf2330af1cf7f6affeabf2363",
                },
                ["backup_diff_overdue"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // The v0.80.0 a0c9566 body (no operator property):
                    "32ef768ccf57574b33089b8d9d457f15034d3efaae45897e42ce043d6c4b03e7",
                    // The body shipped 6f15efe..4646c96 (the base 4646c96 body, before this lane's guards):
                    "59261e54ee1f12556fad1de76672b2bfcca465a613ba358d71fe04be7d325d9c",
                    // Lane backup-overdue-alerts-measure-oldest-backup (2026-10-19): the guarded body shipped
                    // 4646c96..bb3e3c9c, which read MAX(DATEDIFF(...)) per database: the age of the OLDEST retained
                    // backupset row. Census: OverdueAlertAgesNewestEventCensusTests (I1). Re-base proved by
                    // BackupOverdueMigratorTests over the fixture prelane-backup-overdue-alerts-bb3e3c9c.json.
                    "d0ee76847d6cf8b885886af5a9bb635424ab557f41038cf0bdbd0a50bf0aa2d0",
                },
                ["backup_log_overdue"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // The v0.80.0 a0c9566 body (no operator property):
                    "9a881352c3c3363922703f3894ad23186d64b439fec8b0bdd30b49ebc66757ef",
                    // The body shipped 6f15efe..4646c96 (the base 4646c96 body, before this lane's guards):
                    "3fbed8822d7255e00d78b2bf39d76bfe66a205445d0d1e05dc8ebdc7c6185006",
                    // Lane backup-overdue-alerts-measure-oldest-backup (2026-10-19): the guarded body shipped
                    // 4646c96..bb3e3c9c, which read MAX(DATEDIFF(...)) per database: the age of the OLDEST retained
                    // backupset row. Census: OverdueAlertAgesNewestEventCensusTests (I1). Re-base proved by
                    // BackupOverdueMigratorTests over the fixture prelane-backup-overdue-alerts-bb3e3c9c.json.
                    "9912da063f5b17130d3ef49427ab87df59367932650ef3097336b0d11f8c3947",
                },

                // ── Lane vss-blind-alerts (2026-09-25): guard G4 on the alerts that read other sessions ──
                // INVARIANT I-V1: an alert never gives a reading from a login that cannot see the other
                // sessions it reads. SQL Server FILTERS sys.dm_exec_requests and sys.server_event_sessions
                // for a login without VIEW SERVER STATE (it shows only the login's own session) instead of
                // refusing them, so these alerts read 0, no value, or a false "session absent" while the
                // server looked healthy. Each now opens with guard G4 (THROW 50005 when the login lacks
                // VIEW SERVER STATE), so such a login reads Unknown. AlertServerStateGuardCensusTests
                // requires G4 on every such alert; AlertDefinitionMigratorServerStateGuardTests recomputes
                // every hash below from the fixture prelane-vss-blind-alerts-7a6b71a.json (extracted from
                // git) with DefinitionSignature and drives the re-base. Each key holds the v0.80.0
                // a0c9566..23bc0a1 body (no operator property) and the body shipped 6f15efe..7a7d22f.
                // failed_login_xevent_session is keyed above: its pre-G4 body is added INTO that set,
                // because a duplicate key in this initializer throws at type initialisation.
                ["long_running_query"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // The v0.80.0 a0c9566 body (no operator property):
                    "76be85e8ddc6cefdd75b54881d19de0e0dc6b978eb318dd7f8715d222aa28d25",
                    // The body shipped 6f15efe..7a7d22f (before this lane's guard):
                    "cf86e10b9f3fffe6623b03787f9cb17d35a94ba1a4d4e7075e52a8101f7ca80a",
                    // Lane service-first-U2 (2026-09-29), G2-1 (E24-E25): the body shipped until U2 commit 3, from gen-2/unregistered.json:
                    "59a30614e38e6b88a6bc1fc754d275eacc1849c0c90e8981e17d5c9e74ec3af9",
                },
                ["blocked_sessions_count"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // The v0.80.0 a0c9566 body (no operator property):
                    "998bcdf31d2935f5152969497f76f0961c704e4ae3ff4fb5d1f09824bcea2988",
                    // The body shipped 6f15efe..7a7d22f (before this lane's guard):
                    "f9f1b0fe12555e65e09a651fbe30bac3960cfd1b922363c80f033cf236091051",
                },
                ["blocking_process"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // The v0.80.0 a0c9566 body (no operator property):
                    "c5217e6320fef03268800473e7a6036df84c735f0e07a83016c454e1d4b122fe",
                    // The body shipped 6f15efe..7a7d22f (before this lane's guard):
                    "fd899ee6b58d65614c49bd09c0a34139b2ae9c7a4f68003edb445696e91f42d6",
                },
                // INVARIANT: every non-current body any shipped build carried is registered (see the
                // declaration's summary). Each hash below was computed by DefinitionSignature over every
                // commit that touched Config/alert-definitions.json (ShippedConfigBodyHistoryCensusTests.
                // Generate_the_history_file_from_git); deadlock_rate is the one an upgraded build-3301 install kept.
                ["ag_estimated_data_loss"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "4158e5014a8cbd57ce30a799e79e3c4a1bd1bb50960171d77c6db834f4a75459",
                    "e30ff7f50674e31b68ceb638c6fa61db6e3f15a6751714ae4414ebd00e60459d",
                },
                ["ag_query_slowdown_primary"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "c838603fb578eda067ec4a97cc6851e0ce35387251b0c8584a20751e31b79cd1",
                    // Lane service-first-U2 (2026-09-29), G2-1 (E24-E25): the body shipped until U2 commit 3, from gen-2/unregistered.json:
                    "94c99dd50ade57ea55eda63ee0e877d7e396c91e88ca4cfd8f5606a7da7d1cbd",
                },
                ["ag_redo_queue"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "cc518645bdb113f7e02c26887fffb5a4397669aac4dead9f659be68d0ceaba69",
                    "9273a0def37652cea7cf7b197c52ffee8e6bbfd3428edbaf01e12631c671263b",
                },
                ["ag_sync_behind"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "866c951c69aa5e955d334a5d9a02ec6d064341fa6f4debc1d73bd0c0d2329e04",
                    "d8a9a236118662278d2c47a5e8cdb6b95953376089f044243ba84d6e9b1cbd22",
                },
                ["batch_requests"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "d0ca4790408af84b14c6c2be9adba2bcf53d6fe0383d6e58ddfd86c998b3860e",
                },
                ["cpu_os_usage"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // Lane antigravity-waves-1-7-land (2026-12-01, class K3, W3-03): the body shipped through 1e948d59, which took the newest
                    // scheduler monitor record whether or not it carried SystemHealth; the current body filters SystemHealth first.
                    "005bacc5828fa3b859a78f55d28e1a3995ebbfd5d64b0b7165afe5860dce2e94",

                    "f3dfc45dde7b8fac21454ea5e23815e7a33fa80c968c76a9c3483d915f3f4747",
                },
                ["cpu_sql_usage"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // Lane antigravity-waves-1-7-land (2026-12-01, class K3, W3-03): the body shipped through 1e948d59, which took the newest
                    // scheduler monitor record whether or not it carried SystemHealth; the current body filters SystemHealth first.
                    "2decac7e467a49c23413e96ddef19008d7bd51f6ab864bdee241fb14fc31761c",

                    "752f4ed309cf4cd2f69c816c9016df01e38608876107cdcfcc071a561c89fff7",
                },
                ["deadlock_rate"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "c369ebfe3f7d685704647773b7375dc6f69123ead383352f828f6aae6cb0acdd",
                    "7678bb2f05431285b2a2513c4783436ed8fe6277d518e075995158b36b3dc6ee",
                },
                ["index_fragmentation"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "879f0deda4ec7922aab3b90480ada8751ea046e27ea89daa13ff087966664e53",

                    // (the alert model writes operator "greater_than"); ShippedConfigBodyHistoryCensusTests' history, savedSignature.
                    "9d462b25efa03801287996286d049093bced66097ed9685a4b9f86cf08d0f674",

                    // Lane own-query-cost-tune-and-guard (2026-10-14): the sp_MSforeachdb body that shipped 6f15efe..5ce0a4fe
                    // (saved signature identical), and the lane's own intermediate body (d185a57f, a per-database CATCH that
                    // was removed before landing; it never shipped, registering it is harmless). The current body walks one
                    // database at a time; ShippedConfigBodyHistoryCensusTests holds the set.
                    "6cf367cba380222c44511102d7d2ebbdfcfa6ee7aac4866f246bf30945c4fd70",
                    "7f23ecce26196cf12d6c62929af909ee1a82293e71bf5e31af5e9856e0ecfbaf",
                },
                ["job_duration_unusual"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "d84f46ad8a46043a8564c76f4f0d42a7fba7886596feb1528c1e053f721a1773",

                    // Lane bundle-sp-triage-and-alerts (2026-11-25), member job-duration-alert-reads-run-duration-as-seconds:
                    // the body first shipped at e15cb4e2 (current at the lane's base 7856dced) averaged run_duration as if it were seconds (it is HHMMSS)
                    // and mixed the job's step rows into the average. The measurement changed, so installed copies are
                    // re-based. Raw and saved signatures are equal in ShippedConfigBodyHistoryCensusTests' history.
                    "4630a628e55cadf83a348a06eadfb31213eafa3457a6d2558e22a28b00f45eb9",
                },
                ["logon_failure"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "9632a4adbefc0290ccfa259e5ea7ebfd84762b7f2f2334527970a57f96f7fd9b",

                    // (the alert model writes operator "greater_than"); ShippedConfigBodyHistoryCensusTests' history, savedSignature.
                    "dabffac95f6758a99ee6a866bb365dadbdf0bdfe89397962dfdf413b9936a213",
                },
                ["os_memory_usage"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "d216c175b7534282eec97ccf1ea96ab8225cfef6b6a3eb4419b463ee3103e268",
                },
                ["os_paging"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "462a0f2f4b9a6089aab9ebff16363c9071f9e6caa0de239aa7576e117634d809",

                    // Lane service-first-U2 (2026-09-29), L1 stage B (INV-D2, Q-c, Q-d): the body shipped until U2 E13, from gen-1/unregistered.json:
                    "b3ba9cf6199e24d6548f13ecdaa421401cfbe18f8a9696c9513e90b8d5a5fd40",
                },
                // past 2,500 ms of PAGEIOLATCH waiting in a 5 s window. ONE entry per id: a second
                // ["page_life_expectancy"] = line would silently replace this set.
                ["page_life_expectancy"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    // Lane service-first-U2 (2026-09-29), L1 stage B (INV-D2, Q-c, Q-d): every body shipped before U2 E13, from gen-1/unregistered.json:
                    "e36bd3c2f36b4821e8bbb3271fcd8eab2e2cb4068d9367cbdcd358a4180f6b01",
                },
                ["page_splits"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "eb5529c651f94e55bf56dd9eea55cca613c6598854eef981b9e0f2b28f9bca63",
                },
                ["query_recompilations"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "671912d9c7814563dc30c30edc49af2c239bea65b7cbf3ffc26841a350cdc783",
                },
                ["sql_memory_usage"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "53185937e3655156a845edb4b9ae4423fdef2863d1e6e3f5167c536f8af229a1",
                    "1f980db0dfb00fc397880d556742891eee62d3a7e47def4eaae557f7ccd3cb9e",
                },
                ["tempdb_files_unequal"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "4aea5fab14278f538017529fa24c5201d49795ba3aec92c72b2ce2e19fd7fa14",

                    // NOT registered here, by ruling (fix round 2, A2-1): the a0c9566 body as the app saves it, add8c287...,
                    // equals an operator's warning=10 edit on the current query, so registering it reverts that edit on every
                    // start. It is a reviewed exemption in ShippedConfigBodyHistoryCensusTests' history file instead;
                    // Upgrade3301ConfigRebaseTests.An_operator_warning_of_10_on_tempdb_files_unequal_saved_through_the_app_is_kept.
                },
                ["tempdb_space_used"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "7b84ed22c761f19fa285fa77b474dd71cbcf50b4ed69b89fea4a8e7cae0510df",

                    // (the alert model writes operator "greater_than"); ShippedConfigBodyHistoryCensusTests' history, savedSignature.
                    "4c272f398c6c0f25be9355d285e3bb60b45cd7a4ff55fbdd14835a2addccd36a",
                },
                ["tempdb_version_store"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "f7dcc58751d1d16177766c4368cb3db5b33280f21ec4f6444b7f1d2668b14f6a",
                },

            };

        /// <summary>
        /// Per alert id, the <see cref="CatalogueFactsSignature"/> of old bodies this product SHIPPED whose
        /// measurement (<see cref="DefinitionSignature"/>) is already the current one and whose name,
        /// Adrian, 2026-09-26). The signature deliberately leaves the prose out, so a prose-only correction
        /// could reach an install only by registering the id's CURRENT signature, which would also reset an
        /// operator's own rename or description. This rule matches only an alert whose every catalogue fact
        /// equals a version this product shipped, so an operator-renamed alert or an operator-rewritten
        /// description matches nothing HERE, and is kept while its query and thresholds are current. When
        /// the SIGNATURE rule re-bases an alert's query, its name and description move to the current
        /// wording too, over an operator's rename (ruling G3 by Adrian, 2026-09-26: reset wording with the
        /// query). A current body is never registered here
        /// (ShippedConfigBodyHistoryCensusTests goes red on one), and WouldChange keeps the repair idempotent
        /// either way.
        ///
        /// <para>Same invariant as <see cref="SupersededDefinitionSignatures"/>, enforced by the same census
        /// from the same history file.</para>
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> SupersededCatalogueFacts =
            new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["batch_requests"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "575069f2747a01de9045ab01e3280f76f63e0b9ebc7d10c076b71042917fa458",
                },

                ["connection_count"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "1ec94953154a8504b966c6f50f46c15b43fbe3970464036acfcfb418cee7b814",
                    "7e9259b42927f333b179e33c68d5f606818d7d3ad3ade3386a9a839ca4c78088",
                },

                // service-first-U2 E13 changed os_paging's query; also covered by SupersededDefinitionSignatures b3ba9cf6):
                ["os_paging"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "b0cef7eaab13cbb5d85026a05f99ecd055626b2c80e27bbab443fad4f8e8ac21",
                },

                ["page_splits"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "fad75b99d05d22dde71fccf88e9fef24baa96c10e264bbdfff11aee664f408bb",
                },

                ["query_recompilations"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "e73c1288f777d2b18f8e4fa51dfd88bf50aafbbcde78240d6c0b3c0087e35938",
                },

                ["wait_time_anomaly"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "92387b8a924821c4e7e304d1f4dc8472b291bda11789b19ab7e2bcaf2d49d2bc",
                },

                // today), whose description said it counted xml_deadlock_report events in the system_health ring buffer
                // over the last 5 minutes; the counter has fed it since lane alerts-blind-under-load, and the window now
                // follows the period:
                ["deadlock"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "c8e37e4c5ca786e469d3c58d5fb0e541bdce676a5cd69cb883b1980e5b8323cf",
                },

                // Lane collector-cadence-and-report (2026-11-20, gate G-5): the bodies at 7f564b52 (same measurement as
                // today) whose description ran two sentences together ("... issues Read from the default trace ..."):
                ["data_file_autogrow"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "e8cdbe1bc33aa462e1aacb4ff1bc40ff3a17b265e5568d69637f9e0ab8bf9fd6",
                },
                ["log_file_autogrow"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "edc1ae22d61933b320eaba0594f75e4c62f7054e999caf1fa592210cafc3a05c",
                },
                ["tempdb_autogrow"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "dac214df8ab5a117dff77127e449c85c693a26ecb5466a6df325a4c9b7a8c618",
                },
            };

        /// <summary>
        /// One operator-owned field OUTSIDE the definition signature that a re-base also moves:
        /// <paramref name="Property"/> goes from <paramref name="OldValueJson"/> (a raw JSON token, or
        /// null for "absent") to <paramref name="NewValueJson"/>.
        /// </summary>
        internal sealed record OperatorFieldCarry(string Property, string? OldValueJson, string NewValueJson);

        /// <summary>
        /// Per alert id, the operator-owned fields a re-base carries to the new shipped value.
        ///
        /// <para><b>THE CARRY RULE (orchestrator ruling, decisions 2026-09-18 04:21).</b> A field outside
        /// the signature is an operator SETTING, so a re-base normally leaves it alone (see
        /// <see cref="CatalogueFactProperties"/>). It moves ONLY when BOTH hold: the installed body
        /// matches a registered <see cref="SupersededDefinitionSignatures"/> (or <see cref="SupersededCatalogueFacts"/>) entry, AND the installed
        /// field still equals the value this product shipped (<c>OldValueJson</c>, compared as a raw
        /// JSON token, absent included). An operator who changed the field keeps their value, and an
        /// operator who edited the body keeps everything, because nothing on a mismatched alert moves.
        /// It moves to the SHIPPED value, and only when that equals <c>NewValueJson</c>, so a declaration
        /// that has gone stale moves nothing rather than something nobody declared.
        /// AlertDefinitionMigratorQ14Tests.Every_declared_carry_is_registered_and_names_the_shipped_value
        /// enumerates this table and goes red when an entry has no signature, or its new value is not
        /// what ships.</para>
        ///
        /// <para>One mechanism for every entry: <see cref="TryRepairSupersededDefinitions"/> applies it,
        /// and WouldChange counts it, so a carry pending on an otherwise-current body is still a repair
        /// and a carried body is not repaired twice.</para>
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, IReadOnlyList<OperatorFieldCarry>> SupersededDefinitionCarries =
            new Dictionary<string, IReadOnlyList<OperatorFieldCarry>>(StringComparer.OrdinalIgnoreCase)
            {
                // Ruling 1, 04:21: no learned or trend firing. PROVED defect (gate 2, X4): with baselines
                // on by default, +25 connections (0.1556 percent) fired a learned Critical and a rising
                // series fired a trend Critical at 0.0824 percent, on both instances. Every body this
                // alert shipped with before the lane carried canBaseline true, or no canBaseline at all,
                // which the model reads as false already.
                ["connection_count"] = new[] { new OperatorFieldCarry("canBaseline", "true", "false") },

                // Ruling 2, 04:21: stay high for 2 minutes before firing. No shipped body ever carried
                // holdSeconds (the property is new in this round), so the old value is absent.
                //
                // baseline on a handler-routed alert. Every body it shipped with carried canBaseline
                // true, or no canBaseline at all, which the model reads as false already (21 commits of
                // the shipped file up to 5435f4e: 15 true, 6 absent). ONE entry per id: a second
                // ["sql_response_time"] = line would silently replace
                // this array and drop the holdSeconds carry.
                ["sql_response_time"] = new[]
                {
                    new OperatorFieldCarry("holdSeconds", null, "120"),
                    new OperatorFieldCarry("canBaseline", "true", "false"),
                },

                // flag that learns nothing and fires only when a signal holds 5 minutes (A-01: holdSeconds is the
                // nothing. ONE entry per id. No io_stall_time carry: it keeps canBaseline true (Q4-1 a,
                ["os_paging"] = new[]
                {
                    new OperatorFieldCarry("holdSeconds", null, "300"),
                    new OperatorFieldCarry("canBaseline", "true", "false"),
                },
                ["page_life_expectancy"] = new[] { new OperatorFieldCarry("canBaseline", "true", "false") },
            };

        private static IReadOnlyList<OperatorFieldCarry> CarriesFor(string id) =>
            SupersededDefinitionCarries.TryGetValue(id, out var carries) ? carries : Array.Empty<OperatorFieldCarry>();

        /// <summary>The raw JSON token of an installed property, or null when the property is absent.</summary>
        private static string? RawToken(JsonObject alert, string property) =>
            alert.TryGetPropertyValue(property, out var value) ? (value?.ToJsonString() ?? "null") : null;

        /// <summary>True when this carry would move the installed field: it still holds the value this
        /// product shipped, and the shipped alert now holds exactly the declared new value.</summary>
        private static bool CarryPending(JsonObject installedAlert, JsonObject shippedAlert, OperatorFieldCarry carry) =>
            RawToken(installedAlert, carry.Property) == carry.OldValueJson
            && RawToken(shippedAlert, carry.Property) == carry.NewValueJson
            && carry.OldValueJson != carry.NewValueJson;

        /// <summary>
        /// The SHA-256 of an alert's MEASUREMENT and FIRING facts, as lowercase hex: query (line
        /// endings normalised to LF, so a config saved with CRLF still matches), unit, operator, and
        /// the two thresholds as their raw JSON tokens. The projection is fixed and labelled so it
        /// cannot collide across fields. Property lookup is case-insensitive, matching the app's own
        /// reader.
        ///
        /// <para>NAME AND DESCRIPTION ARE DELIBERATELY NOT HASHED, though the re-base does replace
        /// them. They are client-facing PROSE that this product rewords across releases, and hashing
        /// them would fragment one broken population into one signature per wording. PROVED by copy-
        /// reading the live service's own installed alert-definitions.json (2026-08-26): its
        /// wait_time_anomaly holds the identical old query/unit/thresholds but an EARLIER description
        /// than the a4c3a1c fixture, so a description-inclusive signature would have re-based the
        /// fixture population and missed the real install. The measurement facts are what prove the
        /// operator has not tuned what the alert measures or when it fires; the prose is corrected
        /// along with the measurement it describes.</para>
        /// </summary>
        internal static string DefinitionSignature(JsonObject alert)
        {
            var sb = new StringBuilder();
            sb.Append("query=").Append(SignatureField(alert, "query").Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\n');
            sb.Append("unit=").Append(SignatureField(alert, "unit")).Append('\n');
            sb.Append("operator=").Append(SignatureField(alert, "operator")).Append('\n');
            sb.Append("warning=").Append(ThresholdToken(alert, "warning")).Append('\n');
            sb.Append("critical=").Append(ThresholdToken(alert, "critical")).Append('\n');

            var bytes = SHA256.HashData(new UTF8Encoding(false).GetBytes(sb.ToString()));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        /// <summary>The <see cref="CatalogueFactProperties"/> that <see cref="DefinitionSignature"/> already
        /// covers.</summary>
        private static readonly string[] SignatureProperties = { "query", "unit", "operator", "thresholds" };

        /// <summary>
        /// The SHA-256 of an alert's CATALOGUE FACTS, as lowercase hex: its <see cref="DefinitionSignature"/>
        /// plus every other <see cref="CatalogueFactProperties"/> entry (name, description, queryMode) as its
        /// JSON token, with absent and JSON null both written as absent (the way WouldChange compares them).
        /// Enumerated from <see cref="CatalogueFactProperties"/>, so a fact added there is hashed here too.
        ///
        /// <para><see cref="MergeableProperties"/> (valueKind) is left out, deliberately:
        /// <see cref="EnsureShippedProperties"/> runs first on every start and fills an ABSENT valueKind from
        /// the shipped catalogue, so by the time the re-base reads an untouched old body it no longer holds
        /// the valueKind it shipped with (query_recompilations, batch_requests, page_splits and os_paging
        /// shipped at 6f15efe without one). No operator surface sets valueKind, so leaving it out cannot let
        /// an operator's edit match. Backs <see cref="SupersededCatalogueFacts"/>.</para>
        /// </summary>
        internal static string CatalogueFactsSignature(JsonObject alert)
        {
            var sb = new StringBuilder();
            sb.Append("signature=").Append(DefinitionSignature(alert)).Append('\n');
            foreach (var property in CatalogueFactProperties)
            {
                if (SignatureProperties.Contains(property, StringComparer.Ordinal)
                    || MergeableProperties.Contains(property, StringComparer.Ordinal)) continue;
                sb.Append(property);
                if (alert.TryGetPropertyValue(property, out var value) && value is not null)
                    sb.Append('=').Append(value.ToJsonString());
                else
                    sb.Append(" absent");
                sb.Append('\n');
            }

            var bytes = SHA256.HashData(new UTF8Encoding(false).GetBytes(sb.ToString()));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        private static string SignatureField(JsonObject alert, string property)
        {
            if (!alert.TryGetPropertyValue(property, out var value) || value is null) return string.Empty;
            try { return value.GetValue<string>(); }
            catch (Exception) { return string.Empty; }
        }

        private static string ThresholdToken(JsonObject alert, string which)
        {
            if (!alert.TryGetPropertyValue("thresholds", out var t) || t is not JsonObject thresholds) return string.Empty;
            if (!thresholds.TryGetPropertyValue(which, out var value) || value is null) return string.Empty;
            return value.ToJsonString();
        }

        /// <summary>
        /// The pure half of the re-base. For every installed alert whose id has a known superseded
        /// signature AND whose current signature matches it, replaces that alert's
        /// <see cref="CatalogueFactProperties"/> with the shipped definition's values (removing any
        /// the shipped alert does not carry), and leaves every operator setting untouched. Returns
        /// false, with <paramref name="mergedJson"/> null, when nothing matched OR either input is not
        /// a usable definitions document — the caller writes only on true. Idempotent: once repaired,
        /// an alert's signature is the current one, which is not in the superseded set.
        /// </summary>
        internal static bool TryRepairSupersededDefinitions(
            string installedJson,
            string shippedJson,
            out string? mergedJson,
            out IReadOnlyList<string> repaired)
        {
            mergedJson = null;
            repaired = Array.Empty<string>();

            var installedRoot = ParseObject(installedJson);
            var shippedRoot = ParseObject(shippedJson);
            if (installedRoot is null || shippedRoot is null) return false;

            var installedAlerts = ReadAlerts(installedRoot);
            var shippedAlerts = ReadAlerts(shippedRoot);
            if (installedAlerts is null || shippedAlerts is null) return false;

            var shippedById = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in shippedAlerts)
            {
                if (node is not JsonObject obj) continue;
                var id = ReadString(obj, "id");
                if (id is null || shippedById.ContainsKey(id)) continue;
                shippedById[id] = obj;
            }

            var repairedIds = new List<string>();
            foreach (var node in installedAlerts)
            {
                if (node is not JsonObject installedAlert) continue;
                var id = ReadString(installedAlert, "id");
                if (id is null) continue;
                var bySignature = SupersededDefinitionSignatures.TryGetValue(id, out var knownOld);
                var byFacts = SupersededCatalogueFacts.TryGetValue(id, out var knownFacts);
                if (!bySignature && !byFacts) continue;
                if (!shippedById.TryGetValue(id, out var shippedAlert)) continue;    // shipped no longer defines it

                // Two match rules, each an EXACT match against something this product shipped: the
                // measurement (the signature), or every catalogue fact (SupersededCatalogueFacts, for an old
                // body whose measurement is already current and only its prose or routing is not).
                if (!(bySignature && knownOld!.Contains(DefinitionSignature(installedAlert)))
                    && !(byFacts && knownFacts!.Contains(CatalogueFactsSignature(installedAlert))))
                    continue;                                                          // edited, or already current

                // Nothing to do is not a repair (2026-08-28, strings lane cluster 2). The signature
                // covers MEASUREMENT facts only - deliberately, so one broken population does not
                // fragment into one signature per wording - which means a correction to the PROSE
                // alone leaves the signature unchanged. processor_under_utilization was exactly that
                // case when it was registered (class K3 has since changed its query too): it read the SQL Server process's CPU share under a description that said
                // "Total processor utilization", and only the words were wrong. Without this guard
                // its registration would match its own repaired body for ever, so every start would
                // "repair" it again and rewrite the file. Comparing what would actually change keeps
                // the repair idempotent by OBSERVATION rather than by assuming the signature moved,
                // and it is what lets a prose-only fix reach an existing install at all.
                if (!WouldChange(installedAlert, shippedAlert)) continue;

                // Decided BEFORE anything is written: a carry reads the installed field as the operator
                // left it.
                var pendingCarries = CarriesFor(id).Where(c => CarryPending(installedAlert, shippedAlert, c)).ToList();

                foreach (var property in CatalogueFactProperties)
                {
                    if (shippedAlert.TryGetPropertyValue(property, out var shippedValue) && shippedValue is not null)
                        installedAlert[property] = shippedValue.DeepClone();
                    else
                        installedAlert.Remove(property);
                }

                foreach (var carry in pendingCarries)
                    installedAlert[carry.Property] = shippedAlert[carry.Property]!.DeepClone();

                repairedIds.Add(id);
            }

            if (repairedIds.Count == 0) return false;

            var text = installedRoot.ToJsonString(WriteOptions);
            if (installedJson.Contains("\r\n", StringComparison.Ordinal))
                text = text.Replace("\n", "\r\n", StringComparison.Ordinal);

            mergedJson = text;
            repaired = repairedIds;
            return true;
        }

        /// <summary>
        /// Whether re-basing this alert onto the shipped one would alter any
        /// <see cref="CatalogueFactProperties"/> value, presence included. Compared as serialised
        /// JSON so a value's TYPE is part of the comparison: a threshold that moved from <c>1</c> to
        /// <c>1.0</c>, or a property that changed from a string to null, are both real changes and
        /// neither should read as equal. A pending <see cref="SupersededDefinitionCarries"/> entry is a
        /// change too, so a carry still owed on a body whose facts already match is delivered once, and a
        /// carried body is not repaired again.
        /// </summary>
        private static bool WouldChange(JsonObject installedAlert, JsonObject shippedAlert)
        {
            var id = ReadString(installedAlert, "id");
            if (id != null && CarriesFor(id).Any(c => CarryPending(installedAlert, shippedAlert, c)))
                return true;

            foreach (var property in CatalogueFactProperties)
            {
                var shippedHas = shippedAlert.TryGetPropertyValue(property, out var shippedValue) && shippedValue is not null;
                var installedHas = installedAlert.TryGetPropertyValue(property, out var installedValue) && installedValue is not null;

                if (shippedHas != installedHas) return true;
                if (!shippedHas) continue;
                if (!string.Equals(shippedValue!.ToJsonString(), installedValue!.ToJsonString(), StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The IO half of the re-base, called from the loader immediately after
        /// <see cref="EnsureShippedProperties"/>. Announces and returns rather than throwing or
        /// overwriting; writes only when at least one alert was re-based, so a second run is a no-op.
        /// </summary>
        internal static IReadOnlyList<string> RepairSupersededDefinitions(string configPath, ILogger logger)
        {
            try
            {
                if (!File.Exists(configPath)) return Array.Empty<string>();

                var shipped = ReadShippedDefaults();
                if (shipped is null) return Array.Empty<string>();

                string installed;
                Encoding encoding;
                try
                {
                    using var reader = new StreamReader(
                        configPath, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
                    installed = reader.ReadToEnd();
                    encoding = reader.CurrentEncoding;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Could not read {Path} to check it for superseded alert definitions. It has NOT been replaced or rewritten - whatever is in it is still what runs",
                        configPath);
                    return Array.Empty<string>();
                }

                if (ParseObject(installed) is null)
                {
                    logger.LogWarning(
                        "{Path} is not a plain JSON object this migration can read, so a superseded alert definition cannot be re-based in it. It has NOT been replaced with the shipped defaults",
                        configPath);
                    return Array.Empty<string>();
                }

                if (!TryRepairSupersededDefinitions(installed, shipped, out var merged, out var repaired) || merged is null)
                    return Array.Empty<string>();

                File.WriteAllText(configPath, merged, encoding);

                logger.LogInformation(
                    "Re-based {Count} superseded alert definition(s) in {Path} to the shipped catalogue: {Ids}. Each held, byte for byte, a definition this product shipped and has since corrected; an operator-tuned alert matches no shipped signature and was left exactly as it is, and every enable/disable, cooldown and channel setting is unchanged. The only operator-owned fields that can move are the ones this product declares per alert (SupersededDefinitionCarries), and each moved only where it still held the value this product shipped",
                    repaired.Count, configPath, string.Join(", ", repaired));

                return repaired;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Could not check {Path} for superseded alert definitions. The installed file is unchanged",
                    configPath);
                return Array.Empty<string>();
            }
        }


        // ── Moving shipped SETTINGS to the cadence tiers (lane alert-cadence-tiers, 2026-10-15; ruling R3, I7) ─────────

        /// <summary>One shipped setting this product moved: an installed <paramref name="Property"/> whose raw JSON token is
        /// in <paramref name="PriorShipped"/> (null = absent) moves to <paramref name="NewValueJson"/> (null = remove).</summary>
        internal sealed record ShippedSettingMove(string Property, IReadOnlySet<string?> PriorShipped, string? NewValueJson);

        private const string? Absent = null;

        private static ShippedSettingMove Frequency(string newValue, params string?[] prior)
            => new("frequencySeconds", new HashSet<string?>(prior, StringComparer.Ordinal), newValue);

        private static ShippedSettingMove Cooldown(string? newValue, params string?[] prior)
            => new("cooldownMinutes", new HashSet<string?>(prior, StringComparer.Ordinal), newValue);

        /// <summary>
        /// I7: every value this product has EVER shipped for an alert's <c>frequencySeconds</c> and <c>cooldownMinutes</c>
        /// (Absent and "null" count), and the value the cadence tiers ship now. An installed value in the prior set is the
        /// product's own and moves; any other value is an operator's edit, left alone and named once per start.
        /// <para><b>DERIVED, not typed:</b> <c>derive-shipped-settings.py</c> read
        /// <c>git log --format=%H 604d8152 -- Config/alert-definitions.json</c> (37 commits, every one parsed) and
        /// <c>gen-settings-table.py</c> wrote these lines (lane evidence, meta evidence/alert-cadence-2026-10-15).
        /// The new value of each entry equals the shipped file:
        /// AlertCadenceTierCensusTests.Every_shipped_alert_has_a_settings_move_whose_new_value_is_the_shipped_value goes red
        /// when one does not.</para>
        /// <para><b>Accepted limitation:</b> an operator who typed exactly a value this product once shipped (say 60 on
        /// an alert that shipped 60) cannot be told from the default, and is moved.</para>
        /// <para><b>Lane bundle-alert-windows (2026-10-26):</b> the nine event-window alerts
        /// (AlertCadence.EventWindowAlerts) moved from 300 to their tier, and "300" joined each prior set (where it was not
        /// already there) by hand, because 300 is what every build from the cadence tiers until this lane shipped for them.
        /// The five whose window is in their own query move only with that query (<see cref="FrequencyMayMove"/>).</para>
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, ShippedSettingMove[]> SupersededSettingValues =
            new Dictionary<string, ShippedSettingMove[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["ag_estimated_data_loss"] = new[] { Frequency("60", "60"), Cooldown(Absent, Absent, "null") },
                ["ag_failover"] = new[] { Frequency("60", "30"), Cooldown(Absent, Absent, "null") },
                ["ag_listener_offline"] = new[] { Frequency("60", "30"), Cooldown(Absent, Absent, "null") },
                ["ag_not_ready_automatic_failover"] = new[] { Frequency("60", "30"), Cooldown(Absent, Absent) },
                ["ag_query_slowdown_primary"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent) },
                ["ag_redo_queue"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["ag_replica_unhealthy"] = new[] { Frequency("60", "30"), Cooldown(Absent, Absent, "null") },
                ["ag_sync_behind"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["agent_job_completion"] = new[] { Frequency("21600", "60", "300"), Cooldown(Absent, Absent, "null") },
                ["agent_job_failure"] = new[] { Frequency("3600", "60", "300"), Cooldown(Absent, Absent, "null") },
                // Typed by hand, lane bundle-sp-triage-and-alerts (2026-11-25): a NEW alert, so the one value ever shipped is the current one.
                ["agent_job_history_limiter_long"] = new[] { Frequency("60", "60"), Cooldown(Absent, Absent) },
                ["agent_job_long_running"] = new[] { Frequency("3600", "300"), Cooldown(Absent, Absent, "null") },
                ["agent_stopped"] = new[] { Frequency("60", "60"), Cooldown(Absent, Absent, "null") },
                ["auto_update_stats_async"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, Absent) },
                ["backup_diff_overdue"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, "60") },
                ["backup_full_overdue"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, "60") },
                ["backup_log_overdue"] = new[] { Frequency("3600", "3600"), Cooldown(Absent, "60") },
                ["batch_requests"] = new[] { Frequency("900", "300"), Cooldown(Absent, Absent, "null") },
                ["blocked_sessions_count"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["blocking_process"] = new[] { Frequency("60", "30"), Cooldown(Absent, Absent, "null") },
                ["browser_stopped"] = new[] { Frequency("21600", "300"), Cooldown(Absent, Absent, "null") },
                ["buffer_cache_hit"] = new[] { Frequency("21600", "300"), Cooldown(Absent, Absent, "null") },
                ["cluster_failover"] = new[] { Frequency("60", "30"), Cooldown(Absent, Absent, "null") },
                ["config_change"] = new[] { Frequency("3600", "300"), Cooldown(Absent, "30") },
                ["connection_count"] = new[] { Frequency("21600", "60"), Cooldown(Absent, Absent, "null") },
                ["cpu_os_usage"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["cpu_sql_usage"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["data_file_autogrow"] = new[] { Frequency("21600", "60", "300", "3600"), Cooldown(Absent, "30") },
                ["database_mail_not_configured"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, Absent) },
                ["database_space_full"] = new[] { Frequency("21600", "300", "3600"), Cooldown(Absent, Absent, "null") },
                ["database_unavailable"] = new[] { Frequency("60", "30"), Cooldown(Absent, Absent, "null") },
                ["deadlock"] = new[] { Frequency("900", "30", "60", "300"), Cooldown(Absent, Absent, "null") },
                ["deadlock_rate"] = new[] { Frequency("60", "60"), Cooldown(Absent, Absent, "null") },
                ["disk_latency_read"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["disk_latency_write"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["disk_space_low"] = new[] { Frequency("60", "300"), Cooldown(Absent, Absent, "null") },
                ["dtc_stopped"] = new[] { Frequency("21600", "300"), Cooldown(Absent, Absent, "null") },
                ["error_log_fatal"] = new[] { Frequency("900", "30", "300"), Cooldown(Absent, Absent, "null") },
                ["error_log_severity"] = new[] { Frequency("3600", "60", "300"), Cooldown(Absent, "15") },
                ["failed_login_xevent_session"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, Absent) },
                ["filegroup_space"] = new[] { Frequency("21600", "300", "3600"), Cooldown(Absent, Absent, "null") },
                ["fulltext_stopped"] = new[] { Frequency("21600", "300"), Cooldown(Absent, Absent, "null") },
                ["high_risk_linked_servers"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, Absent) },
                ["implicit_column_conversions"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, Absent) },
                ["index_fragmentation"] = new[] { Frequency("86400", "86400"), Cooldown(Absent, "1440") },
                ["instance_unreachable"] = new[] { Frequency("60", "30"), Cooldown(Absent, Absent, "null") },
                ["integrity_check_overdue"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, "60") },
                ["io_error"] = new[] { Frequency("900", "30", "300"), Cooldown(Absent, Absent, "null") },
                ["io_stall_time"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["job_duration_unusual"] = new[] { Frequency("21600", "300", "3600"), Cooldown(Absent, Absent) },
                ["log_file_autogrow"] = new[] { Frequency("21600", "60", "300", "3600"), Cooldown(Absent, "30") },
                ["log_space_full"] = new[] { Frequency("60", "300"), Cooldown(Absent, Absent, "null") },
                ["logon_failure"] = new[] { Frequency("900", "300"), Cooldown(Absent, "30") },
                ["long_running_query"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["low_compression_success_rates"] = new[] { Frequency("86400", "3600", "21600"), Cooldown(Absent, Absent) },
                ["machine_unreachable"] = new[] { Frequency("60", "30"), Cooldown(Absent, Absent) },
                ["mirror_status_change"] = new[] { Frequency("21600", "60"), Cooldown(Absent, Absent, "null") },
                ["orphaned_sql_agent_jobs"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, Absent) },
                ["os_memory_usage"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["os_paging"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["page_life_expectancy"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["page_splits"] = new[] { Frequency("21600", "300"), Cooldown(Absent, Absent, "null") },
                ["page_verify_disabled"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, "60") },
                ["processor_under_utilization"] = new[] { Frequency("21600", "60"), Cooldown(Absent, Absent) },
                ["public_role_dangerous_permissions"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, Absent) },
                ["query_recompilations"] = new[] { Frequency("21600", "300"), Cooldown(Absent, Absent, "null") },
                ["sql_agent_jobs_without_notifications"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, Absent) },
                ["sql_analysis_service_stopped"] = new[] { Frequency("21600", "300"), Cooldown(Absent, Absent) },
                ["sql_memory_usage"] = new[] { Frequency("900", "300"), Cooldown(Absent, Absent, "null") },
                ["sql_reporting_service_stopped"] = new[] { Frequency("21600", "300"), Cooldown(Absent, Absent) },
                ["sql_response_time"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["ssis_stopped"] = new[] { Frequency("21600", "300"), Cooldown(Absent, Absent, "null") },
                ["tempdb_autogrow"] = new[] { Frequency("21600", "60", "300", "3600"), Cooldown(Absent, "30") },
                ["tempdb_contention"] = new[] { Frequency("900", "60"), Cooldown(Absent, Absent, "null") },
                ["tempdb_files_unequal"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, "60") },
                ["tempdb_space_used"] = new[] { Frequency("900", "300"), Cooldown(Absent, Absent, "null") },
                ["tempdb_version_store"] = new[] { Frequency("900", "300"), Cooldown(Absent, Absent, "null") },
                ["unencrypted_tcp_connections"] = new[] { Frequency("21600", "300"), Cooldown(Absent, Absent) },
                ["vlf_count"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, "60") },
                ["wait_time_anomaly"] = new[] { Frequency("21600", "300"), Cooldown(Absent, Absent, "null") },
                ["windows_power_plan"] = new[] { Frequency("21600", "3600"), Cooldown(Absent, Absent) },
            };

        /// <summary>I3/I7: <c>globalDefaults.cooldownMinutes</c>, the reminder period. Every commit of the file shipped 5
        /// (derived by the same script); the cadence tiers ship 360.</summary>
        internal static readonly ShippedSettingMove GlobalReminderMove =
            new("cooldownMinutes", new HashSet<string?>(new[] { "5" }, StringComparer.Ordinal),
                SQLTriage.Data.Services.AlertCadence.ReminderMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture));

        /// <summary>
        /// The pure half of the settings move. For each installed alert with an entry in
        /// <see cref="SupersededSettingValues"/>: (A3) when <c>nextAlertDelayMinutes</c> equals <c>cooldownMinutes</c> and
        /// both equal a cooldown this product shipped for that id (the pair the Alerts edit form writes when it syncs the
        /// two), both go to the shipped state: the delay to the shipped token and the cooldown REMOVED (a property is
        /// removed with <see cref="JsonObject.Remove(string)"/>; <see cref="OperatorFieldCarry"/> can only write a
        /// value); then each move applies where the installed token is a prior shipped one and the shipped file holds
        /// the declared new value. <paramref name="kept"/> names every operator value left alone. Returns false, and
        /// writes nothing, when nothing moved, so a second start is a no-op.
        /// </summary>
        internal static bool TryMoveShippedSettings(string installedJson, string shippedJson, out string? mergedJson,
            out IReadOnlyList<string> moved, out IReadOnlyList<string> kept)
        {
            mergedJson = null;
            var movedList = new List<string>();
            var keptList = new List<string>();
            moved = movedList;
            kept = keptList;
            var installed = ParseObject(installedJson);
            var shipped = ParseObject(shippedJson);
            if (installed is null || shipped is null) return false;

            if (ReadProperty(installed, "globalDefaults") is JsonObject installedGlobal
                && ReadProperty(shipped, "globalDefaults") is JsonObject shippedGlobal)
                ApplySettingMove(installedGlobal, shippedGlobal, GlobalReminderMove, "globalDefaults", movedList, keptList);

            var installedAlerts = ReadAlerts(installed);
            var shippedAlerts = ReadAlerts(shipped);
            if (installedAlerts is not null && shippedAlerts is not null)
            {
                var shippedById = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
                foreach (var node in shippedAlerts)
                    if (node is JsonObject a && ReadString(a, "id") is { } sid) shippedById.TryAdd(sid, a);

                foreach (var node in installedAlerts)
                {
                    if (node is not JsonObject alert || ReadString(alert, "id") is not { } id) continue;
                    if (!SupersededSettingValues.TryGetValue(id, out var moves) || !shippedById.TryGetValue(id, out var shippedAlert)) continue;

                    var cooldown = moves.FirstOrDefault(m => m.Property == "cooldownMinutes");
                    var delay = RawToken(alert, "nextAlertDelayMinutes");
                    if (cooldown is not null && delay is not null && delay != "0" && delay != "null"
                        && delay == RawToken(alert, "cooldownMinutes") && cooldown.PriorShipped.Contains(delay)
                        && RawToken(shippedAlert, "cooldownMinutes") == cooldown.NewValueJson)
                    {
                        SetOrRemove(alert, "nextAlertDelayMinutes", RawToken(shippedAlert, "nextAlertDelayMinutes"));
                        SetOrRemove(alert, "cooldownMinutes", cooldown.NewValueJson);
                        movedList.Add(id + ".nextAlertDelayMinutes+cooldownMinutes");
                    }

                    // A3: an operator's own delay (any other non-zero delay) is an edit; the cooldown beside it is part
                    // of the same edit (the form writes both) and stays with it. The frequency still moves on its own.
                    var keptDelay = RawToken(alert, "nextAlertDelayMinutes");
                    var operatorDelay = keptDelay is not null && keptDelay != "0" && keptDelay != "null";
                    if (operatorDelay) keptList.Add($"{id}.nextAlertDelayMinutes={keptDelay}");

                    foreach (var move in moves)
                    {
                        if (move.Property == "frequencySeconds" && !FrequencyMayMove(id, alert, shippedAlert))
                        {
                            var keptFrequency = RawToken(alert, move.Property);
                            if (keptFrequency != move.NewValueJson)
                                keptList.Add($"{id}.frequencySeconds={keptFrequency ?? "absent"} (its query is not the shipped one, so it may read a window shorter than {move.NewValueJson} s)");
                            continue;
                        }
                        if (operatorDelay && move.Property == "cooldownMinutes")
                        {
                            var keptCooldown = RawToken(alert, move.Property);
                            if (keptCooldown != move.NewValueJson) keptList.Add($"{id}.cooldownMinutes={keptCooldown ?? "absent"}");
                            continue;
                        }
                        var movedBefore = movedList.Count;
                        ApplySettingMove(alert, shippedAlert, move, id, movedList, keptList);
                        if (move.Property == "frequencySeconds" && movedList.Count > movedBefore)
                            FollowShippedTier(alert, shippedAlert, id, movedList);
                    }
                }
            }

            if (movedList.Count == 0) return false;
            mergedJson = installed.ToJsonString(WriteOptions);
            return true;
        }

        /// <summary>
        /// Lane collector-cadence-and-report, gate G-2 (rows T1-T6). When a frequency move was APPLIED to an alert this
        /// start and its installed <c>cadenceTier</c> is a tier this product ships (<see cref="SQLTriage.Data.Services.AlertCadence.TryGetPeriod"/>),
        /// the tier follows the shipped file's tier for that alert, so the Alerts page and the collection report never show
        /// a moved frequency beside its old tier (T1, T6). No operator surface sets the tier, so a shipped tier name is never
        /// an operator's choice. A frequency that was kept leaves the tier alone (T2); a tier text this product never ships
        /// is kept (T4); an absent tier is filled earlier by <see cref="EnsureShippedProperties"/> (T3); a second start moves
        /// no frequency, so it changes no tier (T5). Guards: CollectorCadenceAlertMoveTests (A1, A6, T2, T4, T5).
        /// </summary>
        private static void FollowShippedTier(JsonObject installed, JsonObject shipped, string id, List<string> moved)
        {
            var installedTier = ReadString(installed, "cadenceTier");
            var shippedTier = ReadString(shipped, "cadenceTier");
            if (installedTier is null || shippedTier is null) return;
            if (!SQLTriage.Data.Services.AlertCadence.TryGetPeriod(installedTier, out _)
                || !SQLTriage.Data.Services.AlertCadence.TryGetPeriod(shippedTier, out _)) return;
            if (string.Equals(installedTier.Trim(), shippedTier.Trim(), StringComparison.OrdinalIgnoreCase)) return;
            installed["cadenceTier"] = shippedTier;
            moved.Add($"{id}.cadenceTier");
        }

        /// <summary>
        /// the window its own query reads. The five event alerts whose window is a literal in their JSON query
        /// (<see cref="SQLTriage.Data.Services.AlertCadence.EventWindowReader.ShippedQuery"/>) read a window of their
        /// period plus a minute only in the CURRENT shipped body; every earlier body read 5 minutes. The frequency move is
        /// independent of the body re-base (which needs the thresholds untouched too, <see cref="DefinitionSignature"/>),
        /// so for those five the frequency may move only when the installed query, after this start's repair, IS the
        /// shipped one (re-based, or already current). Otherwise the installed frequency stays and is named in the kept
        /// list. Every other alert's frequency moves freely: the three error-log scans and deadlock read their window in
        /// C# from their own frequency (AlertEvaluationService.EventWindowSeconds). Guards:
        /// AlertCadenceMigratorTests.An_operator_tuned_event_query_keeps_its_frequency_and_is_named and
        /// AlertCadenceMigratorTests.A_rebased_event_query_moves_to_its_tier.
        /// </summary>
        internal static bool FrequencyMayMove(string id, JsonObject installed, JsonObject shipped) =>
            !(SQLTriage.Data.Services.AlertCadence.EventWindowAlerts.TryGetValue(id, out var reader)
              && reader == SQLTriage.Data.Services.AlertCadence.EventWindowReader.ShippedQuery)
            || string.Equals(SignatureField(installed, "query").Replace("\r\n", "\n", StringComparison.Ordinal),
                             SignatureField(shipped, "query").Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);

        private static void ApplySettingMove(JsonObject installed, JsonObject shipped, ShippedSettingMove move, string owner,
            List<string> moved, List<string> kept)
        {
            if (RawToken(shipped, move.Property) != move.NewValueJson) return;   // never apply a table the shipped file disowns
            var token = RawToken(installed, move.Property);
            if (token == move.NewValueJson) return;
            if (move.PriorShipped.Contains(token))
            {
                SetOrRemove(installed, move.Property, move.NewValueJson);
                moved.Add($"{owner}.{move.Property}");
            }
            else
            {
                kept.Add($"{owner}.{move.Property}={token ?? "absent"}");
            }
        }

        private static void SetOrRemove(JsonObject obj, string property, string? valueJson)
        {
            if (valueJson is null) obj.Remove(property);
            else obj[property] = JsonNode.Parse(valueJson);
        }

        /// <summary>
        /// The IO half of the settings move, called from the loader after <see cref="RepairSupersededDefinitions"/>.
        /// Writes only when something moved; names every operator value it kept in ONE Information line per start.
        /// </summary>
        internal static IReadOnlyList<string> MoveShippedSettings(string configPath, ILogger logger)
        {
            try
            {
                if (!File.Exists(configPath)) return Array.Empty<string>();
                var shipped = ReadShippedDefaults();
                if (shipped is null) return Array.Empty<string>();

                string installed;
                Encoding encoding;
                try
                {
                    using var reader = new StreamReader(
                        configPath, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
                    installed = reader.ReadToEnd();
                    encoding = reader.CurrentEncoding;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Could not read {Path} to move shipped alert schedules to the cadence tiers. It has NOT been rewritten - whatever is in it is still what runs",
                        configPath);
                    return Array.Empty<string>();
                }

                var changed = TryMoveShippedSettings(installed, shipped, out var merged, out var moved, out var kept);
                if (kept.Count > 0)
                    logger.LogInformation(
                        "Kept {Count} alert schedule value(s) in {Path}. Each is either a value this product never shipped (an operator's own), or the 5-minute schedule of a file-growth or Agent job alert whose own query still looks back only 5 minutes, kept so no event falls between two checks (marked \"its query is not the shipped one\"): {Kept}",
                        kept.Count, configPath, string.Join(", ", kept));
                if (!changed || merged is null) return Array.Empty<string>();

                File.WriteAllText(configPath, merged, encoding);
                logger.LogInformation(
                    "Moved {Count} shipped alert schedule value(s) in {Path} to the cadence tiers (checks every 1 min to 6 h, a reminder every 6 h while an alert stays open): {Moved}. Each held a value this product shipped; a value an operator set is unchanged",
                    moved.Count, configPath, string.Join(", ", moved));
                return moved;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not move shipped alert schedules in {Path}. The installed file is unchanged", configPath);
                return Array.Empty<string>();
            }
        }

        private static JsonObject? ParseObject(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                return JsonNode.Parse(json, NodeOptions, DocumentOptions) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static JsonArray? ReadAlerts(JsonObject root)
            => root.TryGetPropertyValue("alerts", out var value) ? value as JsonArray : null;

        private static bool HasProperty(JsonObject obj, string property)
            => obj.TryGetPropertyValue(property, out _);

        private static JsonNode? ReadProperty(JsonObject obj, string property)
            => obj.TryGetPropertyValue(property, out var value) ? value : null;

        private static string? ReadString(JsonObject obj, string property)
        {
            if (!obj.TryGetPropertyValue(property, out var value) || value is null) return null;
            try
            {
                var text = value.GetValue<string>();
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
            catch (Exception)
            {
                return null;                                 // a non-string id is not a key
            }
        }
    }
}
