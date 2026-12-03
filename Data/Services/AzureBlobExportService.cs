/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Core.Pipeline;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using SQLTriage.Data.Services.Licensing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services
{
    // BM:AzureBlobExportService.Class — exports CSV data to Azure Blob Storage
    /// <summary>
    /// Exports query results and assessment data as CSV files to Azure Blob Storage.
    /// Supports connection string and SAS token authentication.
    /// CSV files are organized by date and export type in the blob container.
    /// </summary>
    public class AzureBlobExportService
    {
        /// <summary>
        /// Fallback container name used whenever AzureBlobExport:ContainerName is absent or blank.
        /// MUST stay lowercase: Azure rejects a container name that is not 3–63 chars of
        /// [a-z0-9-] starting and ending alphanumeric, so the old "SQLTriage" fallback made every
        /// unconfigured upload fail at the service. Matches the value Config/appsettings.json ships.
        /// </summary>
        public const string DefaultContainerName = "sqltriage";

        /// <summary>
        /// The appsettings.json this service reads and writes: the RUNTIME copy beside the binary, which
        /// ConfigDefaultsSeeder creates from the shipped payload at startup (Program.Main). It is exposed so a
        /// test that must prove this file was NOT written asks the product for the path instead of naming the
        /// runtime folder itself, which ShippedConfigResolutionCensusTests forbids a test to do, and so the two
        /// cannot drift apart. Never use it to READ a shipped default: that is ShippedConfig.Path's job.
        /// </summary>
        internal static string ConfigFilePath =>
            ConfigPathForThisFlow.Value ?? Path.Combine(AppContext.BaseDirectory, "Config", "appsettings.json");

        // TEST SEAMS. Null everywhere except inside a test that called one of the two Override methods below. AsyncLocal,
        // so a test changes only its own flow (the shape of CredentialProtector.OverridePrimaryForThisAsyncFlow). No
        // product code sets either (UploadSinkRedactionCensusTests checks that from the IL).
        private static readonly AsyncLocal<string?> ConfigPathForThisFlow = new();
        private static readonly AsyncLocal<HttpPipelineTransport?> TransportForThisFlow = new();

        /// <summary>
        /// TEST SEAM. Points <see cref="ConfigFilePath"/> at a fixture file for the calling async flow until disposed,
        /// so the legacy-token migration can be driven without writing the runtime copy. Never called by product code.
        /// </summary>
        internal static IDisposable OverrideConfigPathForThisAsyncFlow(string path)
        {
            var previous = ConfigPathForThisFlow.Value;
            ConfigPathForThisFlow.Value = path;
            return new SqldbaDefaultUpload.SeamRestore(() => ConfigPathForThisFlow.Value = previous);
        }

        /// <summary>
        /// TEST SEAM. Gives the SQLDBA.ORG drop's blob client a recording HTTP transport for the calling async flow until
        /// disposed, so a test sees every request the real SDK would send, and nothing leaves the box. Never called by
        /// product code.
        /// </summary>
        internal static IDisposable OverrideTransportForThisAsyncFlow(HttpPipelineTransport transport)
        {
            var previous = TransportForThisFlow.Value;
            TransportForThisFlow.Value = transport;
            return new SqldbaDefaultUpload.SeamRestore(() => TransportForThisFlow.Value = previous);
        }

        private readonly ILogger<AzureBlobExportService> _logger;
        private readonly IConfiguration _configuration;
        private readonly AuditLogService? _auditLog;
        private readonly IBundleAccessor? _bundle;
        // INV-T2 (lane toast-broadcast-to-every-circuit): the skipped-upload notice is an install-state fact raised by page
        // runs AND by the scheduled-task engine (no circuit), once per process, so it is a broadcast. ToastRoutingCensusTests.
        private readonly ToastBroadcast? _toast;

        // Configuration — loaded from appsettings, updatable at runtime
        private string? _connectionString;
        private string? _sasToken;
        private string? _storageAccountName;
        private string? _containerName;
        private string? _blobPrefix;
        private string _uploadMethod = "sdk"; // "sdk" or "azcopy"
        private string? _azcopyPath;
        // Marker mode: AzureBlobExport:AuthMode is SqldbaDefaultUpload.AuthModeMarker. The SQLDBA.ORG default drop: the
        // token is read from the SQLTriage bundle at the moment of use and held in no field; account, container and
        // prefix come only from SqldbaDefaultUpload (EffectiveContainer, EffectivePrefix), never from a persisted field.
        private bool _useSqldbaDefault;
        // INV-U6-11 (lane service-first-U6, stage D): the SQLDBA.ORG container the user consented to
        // (AzureBlobExport:SqldbaConsentContainer). Not a credential. Set only by LoadConfiguration (the file, or the legacy
        // migration), UseSqldbaDefault(recordConsent: true) and Configure (clears it). Compared ONLY in
        // ConsentCoversThisUpload. Census: SqldbaConsentTests.
        private string? _sqldbaConsentContainer;
        // Set once the first skipped auto-upload of this (singleton) instance has raised its toast (NoteSkippedUpload).
        private int _skipNoticeRaised;
        private bool _compressUploads;
        private bool _autoUploadCsvs;

        /// <summary>
        /// Strips ".blob.core.windows.net" suffix if the user pasted the full hostname
        /// instead of just the storage account name.
        /// </summary>
        private static string NormalizeAccountName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return name ?? "";
            name = name.Trim();
            const string suffix = ".blob.core.windows.net";
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                name = name[..^suffix.Length];
            return name;
        }

        /// <summary>
        /// THE one gate on "is upload configured": every caller and every method of this class asks it. The field it
        /// replaced was deleted, so a direct read of a stale flag cannot compile. In marker mode it is true only while the
        /// bundle carries a valid token for this install's container (read now, not cached). Census:
        /// SqldbaDefaultUploadTests.MarkerModeUploadReachesTheContainer.
        /// </summary>
        public bool IsConfigured => ComputeIsConfigured();

        private bool ComputeIsConfigured() => _useSqldbaDefault
            ? MarkerToken(out _) is not null
            : !string.IsNullOrWhiteSpace(_connectionString)
              || (!string.IsNullOrWhiteSpace(_sasToken) && !string.IsNullOrWhiteSpace(_storageAccountName));

        /// <summary>
        /// Marker mode and not configured: why, in words that never hold the token. Null otherwise.
        /// </summary>
        public string? UnavailableReason => _useSqldbaDefault && MarkerToken(out var reason) is null ? reason : null;

        /// <summary>True when uploads go to the SQLDBA.ORG default drop (marker mode).</summary>
        public bool UsesSqldbaDefault => _useSqldbaDefault;

        /// <summary>
        /// The marker-mode token, read from the bundle at this moment and held in no field; null, with the reason, when
        /// the bundle has no upload block or its token is not valid for this install's container.
        /// </summary>
        private string? MarkerToken(out string reason)
        {
            // INV-U6-11: the consent comes FIRST. An upload goes only to the container the user consented to, so the
            // retention promise they read is the one that applies. Census: SqldbaConsentTests.
            if (!ConsentCoversThisUpload)
            {
                reason = ConsentPausedReason;
                return null;
            }
            if (_bundle?.UploadConfig is not { HasToken: true } upload)
            {
                reason = "The SQLDBA.ORG upload token is not in this SQLTriage bundle.";
                return null;
            }
            if (!SqldbaDefaultUpload.TryValidateDropToken(upload.Token, EffectiveContainer!, out var why))
            {
                reason = "The SQLDBA.ORG upload token in this SQLTriage bundle cannot be used here: " + why;
                return null;
            }
            reason = "";
            return upload.Token;
        }

        /// <summary>
        /// Why a marker-mode upload is paused (INV-U6-11): the consent on record is for another container, or there is
        /// none. The brief's text (E13, ruled E13-C05), verbatim. Census: SqldbaConsentTests.
        /// </summary>
        internal const string ConsentPausedReason =
            "The SQLDBA.ORG upload is paused until you agree again. Where uploads go and how long they are kept may have "
            + "changed. Open Settings, Integrations, Azure Blob Export, and choose Review.";

        /// <summary>
        /// THE one comparison of INV-U6-11: in marker mode, the consented container equals the container this upload
        /// would go to. Empty or missing consent fails CLOSED. <see cref="MarkerToken"/> and
        /// <see cref="SqldbaConsentStale"/> both call it; no second copy. Census: SqldbaConsentTests.
        /// </summary>
        private bool ConsentCoversThisUpload =>
            _useSqldbaDefault && string.Equals(_sqldbaConsentContainer, EffectiveContainer, StringComparison.Ordinal);

        /// <summary>
        /// Marker mode, and the consent on record does not cover the container uploads now go to (the edition changed,
        /// or no consent is on record): uploads are paused until the user agrees again. Settings shows Review.
        /// </summary>
        public bool SqldbaConsentStale => _useSqldbaDefault && !ConsentCoversThisUpload;

        /// <summary>The container an upload goes to: in marker mode always the code's, keyed on the edition.</summary>
        private string? EffectiveContainer =>
            _useSqldbaDefault ? SqldbaDefaultUpload.ContainerFor(SqldbaDefaultEdition) : _containerName;

        /// <summary>
        /// The edition the SQLDBA.ORG drop keys on (<see cref="FullTierGate.Evaluate"/> of this service's bundle, read
        /// now). It picks the container (<see cref="SqldbaDefaultUpload.ContainerFor"/>) and the Settings consent modal's
        /// retention sentence, so the two can never disagree.
        /// </summary>
        public FullTierState SqldbaDefaultEdition => FullTierGate.Evaluate(_bundle);

        /// <summary>The blob prefix an upload uses: in marker mode always the code's <c>ready</c>.</summary>
        private string? EffectivePrefix => _useSqldbaDefault ? SqldbaDefaultUpload.Prefix : _blobPrefix;

        public string? ContainerName => _containerName;
        public string? BlobPrefix => _blobPrefix;
        public bool CompressUploads { get => _compressUploads; set => _compressUploads = value; }
        public string UploadMethod { get => _uploadMethod; set => _uploadMethod = value; }
        public string? AzCopyPath { get => _azcopyPath; set => _azcopyPath = value; }
        public string? StorageAccountName => _storageAccountName;
        public bool AutoUploadCsvs { get => _autoUploadCsvs; set => _autoUploadCsvs = value; }

        /// <summary>
        /// Returns the auth mode: "connectionstring", "sastoken", or "none".
        /// </summary>
        public string AuthMode
        {
            get
            {
                if (_useSqldbaDefault) return SqldbaDefaultUpload.AuthModeMarker;
                if (!string.IsNullOrWhiteSpace(_connectionString)) return "connectionstring";
                if (!string.IsNullOrWhiteSpace(_sasToken) && !string.IsNullOrWhiteSpace(_storageAccountName)) return "sastoken";
                return "none";
            }
        }

        public event Action? OnConfigChanged;

        public AzureBlobExportService(
            ILogger<AzureBlobExportService> logger,
            IConfiguration configuration,
            AuditLogService? auditLog = null,
            IBundleAccessor? bundle = null,
            ToastBroadcast? toast = null)
        {
            _logger = logger;
            _configuration = configuration;
            _auditLog = auditLog;
            _bundle = bundle;
            _toast = toast;
            LoadConfiguration();
        }

        /// <summary>Set once this instance has ATTEMPTED the load-time re-seal of the file's credentials (see LoadConfiguration).</summary>
        private int _resealAttempted;

        /// <summary>
        /// Reads the <c>AzureBlobExport</c> section of the FILE at <see cref="ConfigFilePath"/> (not IConfiguration, which an
        /// environment variable can override) and reports whether its ConnectionString or SasToken is held in plain text.
        /// An absent or unreadable file, or no section, is nothing to seal.
        /// </summary>
        private static bool FileHoldsPlainSecret(out string? connectionString, out string? sasToken)
        {
            connectionString = null;
            sasToken = null;
            try
            {
                var path = ConfigFilePath;
                if (!File.Exists(path)) return false;
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                    || !doc.RootElement.TryGetProperty("AzureBlobExport", out var section)
                    || section.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
                connectionString = section.TryGetProperty("ConnectionString", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.String
                    ? c.GetString() : null;
                sasToken = section.TryGetProperty("SasToken", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String
                    ? t.GetString() : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                return false;
            }
            return StoredSecretSealer.IsPlain(connectionString) || StoredSecretSealer.IsPlain(sasToken);
        }

        private void LoadConfiguration()
        {
            _connectionString = DecryptIfNeeded(_configuration["AzureBlobExport:ConnectionString"]);
            _sasToken = DecryptIfNeeded(_configuration["AzureBlobExport:SasToken"]);
            _storageAccountName = NormalizeAccountName(_configuration["AzureBlobExport:StorageAccountName"]);
            var rawContainer = _configuration["AzureBlobExport:ContainerName"] ?? DefaultContainerName;
            var configPrefix = _configuration["AzureBlobExport:BlobPrefix"] ?? "";
            rawContainer = rawContainer.Trim('/');
            var slashIdx = rawContainer.IndexOf('/');
            if (slashIdx > 0)
            {
                _containerName = rawContainer[..slashIdx];
                var extraPath = rawContainer[(slashIdx + 1)..].TrimEnd('/');
                _blobPrefix = string.IsNullOrEmpty(configPrefix) ? extraPath : $"{extraPath}/{configPrefix.TrimStart('/')}";
            }
            else
            {
                _containerName = rawContainer;
                _blobPrefix = configPrefix;
            }
            _compressUploads = string.Equals(_configuration["AzureBlobExport:CompressUploads"], "true", StringComparison.OrdinalIgnoreCase);
            _uploadMethod = _configuration["AzureBlobExport:UploadMethod"] ?? "sdk";
            _azcopyPath = _configuration["AzureBlobExport:AzCopyPath"] ?? "";
            _autoUploadCsvs = string.Equals(_configuration["AzureBlobExport:AutoUploadCsvs"], "true", StringComparison.OrdinalIgnoreCase);
            _useSqldbaDefault = string.Equals(_configuration["AzureBlobExport:AuthMode"], SqldbaDefaultUpload.AuthModeMarker, StringComparison.Ordinal);
            // INV-U6-11: read before the migration and before the IsConfigured log below, so both see it.
            _sqldbaConsentContainer = _configuration["AzureBlobExport:SqldbaConsentContainer"];

            // A config written by an earlier build holds one of the retired SQLDBA.ORG default tokens (both public) in
            // sastoken mode. Migrate it to the marker so the install keeps uploading once the old key is rotated. ALL
            // must hold: the token is a retired default (by hash), and the persisted account, container and prefix are
            // the old default's. A user's own token on the same account (another hash) is NOT migrated. Census:
            // LegacySqldbaTokenMigrationTests.
            if (!_useSqldbaDefault
                && SqldbaDefaultUpload.IsLegacyDefault(_sasToken, SqldbaDefaultUpload.LegacySigSha256)
                && string.Equals(_storageAccountName, SqldbaDefaultUpload.ProductionAccount, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_containerName, "raw", StringComparison.Ordinal)
                && string.Equals((_blobPrefix ?? "").Trim('/'), SqldbaDefaultUpload.Prefix, StringComparison.Ordinal))
            {
                _useSqldbaDefault = true;
                _sasToken = null;
                _connectionString = null;
                _storageAccountName = "";
                _containerName = DefaultContainerName;
                _blobPrefix = "";
                // INV-U6-11 (E13 change 3): these installs agreed to the old SQLDBA.ORG upload, so the migration records
                // the container it moves them into, in memory first and in the same file write, and adds no pause.
                // Census: LegacySqldbaTokenMigrationTests.Migration_records_the_consent_container.
                _sqldbaConsentContainer = SqldbaDefaultUpload.ContainerFor(SqldbaDefaultEdition);
                try
                {
                    SaveToConfig("", "", "", "", "", _uploadMethod, _azcopyPath, _compressUploads, _autoUploadCsvs,
                        sqldbaDefault: true, sqldbaConsentContainer: _sqldbaConsentContainer);
                    _logger.LogInformation("Azure Blob Export: moved a retired SQLDBA.ORG default token to the SQLDBA.ORG default drop");
                }
                catch (CredentialProtectionException ex)
                {
                    // Censused by CredentialProtectionCallerCensusTests (Background): the in-memory marker stays, the
                    // file keeps the values it had, and the line names the cause, never a value.
                    _logger.LogWarning("Azure Blob Export: moved a retired SQLDBA.ORG default token to the default drop in "
                        + "memory only; appsettings.json was not rewritten ({Cause}) and keeps the values it had.", ex.Cause);
                }
            }
            // I-S (S2, ruling R-H5 as amended by fix round 1, GATE-2 option (i)): a ConnectionString or SasToken left in
            // plain text in the FILE (by hand, or by a build that wrote it unsealed) is sealed at the first load by
            // ResealFileCredentials, which rewrites ONLY those two keys inside the file's own JSON. Judged on the file's own
            // raw values (read from ConfigFilePath, never IConfiguration). Every other key keeps the value the file holds,
            // unknown keys included, so a value that came from an environment variable, the command line or any other
            // configuration source is never written. (SaveToConfig, the Settings page's writer, rewrites the whole section
            // from this instance's IConfiguration-derived values, which is why the re-seal no longer goes through it.) Once
            // per instance (a singleton), spent only when there is something to seal. Not after the legacy migration above,
            // which rewrote the section itself. Pinned by StoredSecretResealAtLoadTests (S2-3, S2-3b..S2-3g).
            else if (FileHoldsPlainSecret(out _, out _) && Interlocked.Exchange(ref _resealAttempted, 1) == 0)
            {
                ResealFileCredentials();
            }

            if (IsConfigured)
                _logger.LogInformation("Azure Blob Export configured: auth={AuthMode}, container={Container}, method={Method}",
                    AuthMode, EffectiveContainer, _uploadMethod);
            else if (_useSqldbaDefault)
                _logger.LogWarning("SQLDBA.ORG upload is unavailable: {UnavailableReason}", UnavailableReason);
            else
                _logger.LogDebug("Azure Blob Export not configured");
        }

        /// <summary>
        /// The load-time re-seal of the FILE's credentials (S2; fix round 1, GATE-2, option (i)). Reads the
        /// <c>AzureBlobExport</c> section of the file at <see cref="ConfigFilePath"/> and replaces a plain-text
        /// <c>ConnectionString</c> or <c>SasToken</c> with its sealed form, each assigned only after
        /// <see cref="CredentialProtector.Encrypt"/> returned, then writes the file back with <c>File.WriteAllText</c>, the
        /// writer <see cref="SaveToConfig"/> uses. NO other key is touched: every other value is the file's own (re-serialised,
        /// never changed), unknown keys included, and an absent key stays absent. On a refusal to protect, or a file that cannot
        /// be read, parsed or written, nothing is written, the file keeps the values it had, and a warning names the field or the
        /// error's type, never a value. Censused as Background by CredentialProtectionCallerCensusTests; pinned by
        /// StoredSecretResealAtLoadTests.
        /// </summary>
        private void ResealFileCredentials()
        {
            var field = "ConnectionString";
            try
            {
                var path = ConfigFilePath;
                if (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) is not System.Text.Json.Nodes.JsonObject root
                    || root["AzureBlobExport"] is not System.Text.Json.Nodes.JsonObject section) return;
                var sealedKeys = new List<string>();
                foreach (var key in new[] { "ConnectionString", "SasToken" })
                {
                    field = key;
                    if (section[key] is System.Text.Json.Nodes.JsonValue node && node.TryGetValue<string>(out var value)
                        && StoredSecretSealer.IsPlain(value))
                    {
                        section[key] = CredentialProtector.Encrypt(value);
                        sealedKeys.Add(key);
                    }
                }
                if (sealedKeys.Count == 0) return;
                File.WriteAllText(path, root.ToJsonString());
                _logger.LogInformation("[AzureBlobExport] appsettings.json held {Fields} in plain text; only those keys were "
                    + "rewritten, and they are now sealed on disk.", string.Join(", ", sealedKeys));
            }
            catch (CredentialProtectionException ex)
            {
                // Censused by CredentialProtectionCallerCensusTests (Background): nothing was written, so the file keeps the
                // values it had; the line names the field and the cause, never a value.
                _logger.LogWarning("[AzureBlobExport] appsettings.json still holds a credential in plain text: its "
                    + "AzureBlobExport.{Field} value could not be encrypted on this machine ({Cause}), so nothing was written "
                    + "and the file keeps the values it had. The next process tries again.", field, ex.Cause);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                       or ArgumentException)
            {
                _logger.LogWarning("[AzureBlobExport] appsettings.json still holds a credential in plain text: the load-time "
                    + "re-seal could not rewrite it ({Error}). The next process tries again.", ex.GetType().Name);
            }
        }

        /// <summary>
        /// The ONE member the three auto-upload callers (DiagnosticScriptRunner, ScheduledTaskEngine and
        /// SqlAssessmentService) call when they skip an upload because <see cref="IsConfigured"/> is false. In marker mode
        /// the first skip of this instance (a singleton, so of the process) logs one Warning and raises one BROADCAST toast
        /// (ToastBroadcast: every admitted circuit, desktop included, since the engine caller has no circuit) with
        /// <see cref="UnavailableReason"/>, so a missing token is visible off the Settings page too. Otherwise it does
        /// nothing. Census: SqldbaDefaultUploadTests.NoTokenIsVisiblyUnavailable.
        /// </summary>
        public void NoteSkippedUpload()
        {
            // Auto-upload off is the user's choice, not a missing token: say nothing then.
            if (!_useSqldbaDefault || !_autoUploadCsvs || IsConfigured) return;
            if (Interlocked.Exchange(ref _skipNoticeRaised, 1) != 0) return;
            var reason = UnavailableReason ?? "";
            _logger.LogWarning("SQLDBA.ORG upload skipped: {Reason}", reason);
            _toast?.ShowWarning("SQLDBA.ORG upload is unavailable", reason);
        }

        /// <summary>
        /// Updates the Azure Blob configuration at runtime.
        /// Credentials should be passed decrypted — they are stored encrypted in the config file by the caller.
        /// </summary>
        public void Configure(string? connectionString, string? sasToken, string? storageAccountName,
            string containerName, string? blobPrefix = null)
        {
            var next = Resolve(connectionString, sasToken, storageAccountName, containerName, blobPrefix);
            _connectionString = next.ConnectionString;
            _sasToken = next.SasToken;
            _storageAccountName = next.StorageAccountName;
            _containerName = next.ContainerName;
            _blobPrefix = next.BlobPrefix;
            // Configure is the "my own storage" path: it always leaves the SQLDBA.ORG default drop.
            _useSqldbaDefault = false;
            // Leaving the drop leaves its consent: a later switch back must be agreed again (INV-U6-11).
            _sqldbaConsentContainer = null;

            _logger.LogInformation("Azure Blob Export reconfigured: auth={AuthMode}, container={Container}", AuthMode, _containerName);
            OnConfigChanged?.Invoke();
        }

        /// <summary>
        /// The values <see cref="Configure"/> would hold, worked out WITHOUT holding them, so
        /// <see cref="SaveToConfig"/> can write them before anything is applied. One set of rules for
        /// both: null keeps the value held, the account name is normalised, and "container/path"
        /// splits into a container and a blob prefix.
        /// </summary>
        private (string? ConnectionString, string? SasToken, string? StorageAccountName, string ContainerName, string BlobPrefix)
            Resolve(string? connectionString, string? sasToken, string? storageAccountName, string containerName, string? blobPrefix)
        {
            // null means "keep existing": only overwrite if a value is explicitly provided
            var connection = connectionString ?? _connectionString;
            var sas = sasToken ?? _sasToken;
            var account = storageAccountName != null ? NormalizeAccountName(storageAccountName) : _storageAccountName;
            containerName = string.IsNullOrWhiteSpace(containerName) ? DefaultContainerName : containerName.Trim('/');
            // If the user entered "container/path", split into container + prefix
            var slashIndex = containerName.IndexOf('/');
            if (slashIndex > 0)
            {
                // Append the path portion to the blob prefix
                var extraPath = containerName[(slashIndex + 1)..].TrimEnd('/');
                return (connection, sas, account, containerName[..slashIndex],
                    string.IsNullOrEmpty(blobPrefix) ? extraPath : $"{extraPath}/{blobPrefix?.TrimStart('/')}");
            }
            return (connection, sas, account, containerName, blobPrefix ?? "");
        }

        /// <summary>
        /// Writes these settings to appsettings.json with credentials encrypted, WITHOUT applying them to
        /// this instance. The first five arguments mean what <see cref="Configure"/>'s mean (a null
        /// credential keeps the one held). The caller applies them only after this returns: until lane
        /// sweep2-sec1 this wrote the fields Configure had already set, so a refused save left the
        /// running process holding a credential the file never got.
        /// </summary>
        /// <exception cref="CredentialProtectionException">A credential could not be protected on this
        /// machine. Nothing was written, the file keeps the values it had, and this instance is
        /// unchanged (lane sweep2-sec1). The Settings page's catch shows the message.</exception>
        /// <param name="sqldbaDefault">Writes <c>AuthMode</c> as the SQLDBA.ORG marker when true, "" when false. A
        /// parameter, not the field, because <see cref="UseSqldbaDefault"/> writes the file BEFORE it applies the marker.
        /// This dictionary rewrites the section whole, so without the key a later save would drop the marker.</param>
        /// <returns>K7a: <see cref="StoreWriteOutcome.Saved"/> when appsettings.json was written;
        /// <see cref="StoreWriteOutcome.NothingToWrite"/> when there is no appsettings.json at <see cref="ConfigFilePath"/>
        /// (nothing to rewrite, as before); <see cref="StoreWriteOutcome.WriteFailed"/> when the read or the write threw
        /// (logged here, the file keeps what it had). The caller reads it before it shows success
        /// (SettingsSaveOutcomeCensusTests).</returns>
        /// <param name="sqldbaConsentContainer">INV-U6-11: written as <c>SqldbaConsentContainer</c> ONLY when
        /// <paramref name="sqldbaDefault"/> is true; otherwise the key is omitted, so leaving marker mode drops it.</param>
        public StoreWriteOutcome SaveToConfig(string? connectionString, string? sasToken, string? storageAccountName,
            string containerName, string? blobPrefix, string uploadMethod, string? azCopyPath,
            bool compressUploads, bool autoUploadCsvs, bool sqldbaDefault = false, string? sqldbaConsentContainer = null)
        {
            var field = "ConnectionString";
            try
            {
                var next = Resolve(connectionString, sasToken, storageAccountName, containerName, blobPrefix);

                // Protected FIRST, before the file is looked for, read or written. A value that cannot be
                // protected throws here and nothing is written. Until lane sweep2-sec1 Encrypt returned ""
                // on a total failure, and "" was written over the stored credential.
                var protectedConnectionString = !string.IsNullOrEmpty(next.ConnectionString) ? CredentialProtector.Encrypt(next.ConnectionString) : "";
                field = "SasToken";
                var protectedSasToken = !string.IsNullOrEmpty(next.SasToken) ? CredentialProtector.Encrypt(next.SasToken) : "";

                var configPath = ConfigFilePath;
                if (!File.Exists(configPath)) return StoreWriteOutcome.NothingToWrite;

                var json = File.ReadAllText(configPath);
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var root = new Dictionary<string, object>();
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name == "AzureBlobExport")
                    {
                        var section = new Dictionary<string, object>
                        {
                            ["AuthMode"] = sqldbaDefault ? SqldbaDefaultUpload.AuthModeMarker : "",
                            ["ConnectionString"] = protectedConnectionString,
                            ["SasToken"] = protectedSasToken,
                            ["StorageAccountName"] = next.StorageAccountName ?? "",
                            ["ContainerName"] = next.ContainerName,
                            ["BlobPrefix"] = next.BlobPrefix,
                            ["CompressUploads"] = compressUploads.ToString().ToLower(),
                            ["UploadMethod"] = uploadMethod,
                            ["AzCopyPath"] = azCopyPath ?? "",
                            ["AutoUploadCsvs"] = autoUploadCsvs.ToString().ToLower()
                        };
                        if (sqldbaDefault)
                            section["SqldbaConsentContainer"] = sqldbaConsentContainer ?? "";
                        root[prop.Name] = section;
                    }
                    else
                    {
                        root[prop.Name] = prop.Value;
                    }
                }

                var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = false };
                var updatedJson = System.Text.Json.JsonSerializer.Serialize(root, options);
                File.WriteAllText(configPath, updatedJson);
                _logger.LogInformation("Azure Blob Export config saved to appsettings.json (credentials encrypted)");
                return StoreWriteOutcome.Saved;
            }
            catch (CredentialProtectionException ex)
            {
                // Rethrown so the page that asked for the save says it did not happen. Censused by
                // CredentialProtectionCallerCensusTests.
                _logger.LogWarning(
                    "[AzureBlobExport] Did not write appsettings.json: its AzureBlobExport.{Field} value could "
                    + "not be encrypted on this machine ({Cause}), so nothing was written and the file keeps "
                    + "the values it had.", field, ex.Cause);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError("Failed to save Azure Blob Export config: {Error}", SasRedactor.Describe(ex));
                return StoreWriteOutcome.WriteFailed;
            }
        }

        /// <summary>
        /// Switches this install to the SQLDBA.ORG default drop: the marker, and no credential, account, container or
        /// prefix of its own. Written FIRST and applied only after the write returns (the sweep2-sec1 order), so a
        /// refused save changes nothing here.
        /// </summary>
        /// <exception cref="CredentialProtectionException">Let through from <see cref="SaveToConfig"/>: nothing was
        /// written and nothing was applied. Censused by CredentialProtectionCallerCensusTests (PassThrough).</exception>
        /// <param name="recordConsent">INV-U6-11. True ONLY from the consent modal's Accept (Settings.ApplySqldbaDefaults):
        /// writes the container this install's edition uploads to (<see cref="SqldbaDefaultUpload.ContainerFor"/>, never
        /// <see cref="EffectiveContainer"/>, which is the user's own container until the marker is applied) and holds it
        /// once the write returns. False (Save, Test Connection, Diagnostics) re-writes the consent on record unchanged and
        /// never renews it. Census: SqldbaConsentTests.</param>
        /// <returns>K7a: what <see cref="SaveToConfig"/> returned. On <see cref="StoreWriteOutcome.WriteFailed"/> NOTHING is
        /// applied here (the same order as a refused save), so the page and this service agree; on
        /// <see cref="StoreWriteOutcome.NothingToWrite"/> (no appsettings.json) the marker is applied in memory, as before.</returns>
        public StoreWriteOutcome UseSqldbaDefault(bool compress, bool autoUpload, bool recordConsent)
        {
            var consent = recordConsent ? SqldbaDefaultUpload.ContainerFor(SqldbaDefaultEdition) : _sqldbaConsentContainer;
            var outcome = SaveToConfig("", "", "", "", "", _uploadMethod, _azcopyPath, compress, autoUpload, sqldbaDefault: true,
                sqldbaConsentContainer: consent);
            if (outcome is StoreWriteOutcome.WriteFailed or StoreWriteOutcome.RefusedStoreUnreadable) return outcome;
            if (recordConsent) _sqldbaConsentContainer = consent;
            _useSqldbaDefault = true;
            _connectionString = null;
            _sasToken = null;
            _storageAccountName = "";
            _containerName = DefaultContainerName;
            _blobPrefix = "";
            _compressUploads = compress;
            _autoUploadCsvs = autoUpload;
            _logger.LogInformation("Azure Blob Export set to the SQLDBA.ORG default drop");
            OnConfigChanged?.Invoke();
            return outcome;
        }

        /// <summary>
        /// Tests connectivity to Azure Blob Storage by attempting to access the container.
        /// Creates the container if it doesn't exist.
        /// </summary>
        public async Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken ct = default)
        {
            if (!IsConfigured)
                return (false, _useSqldbaDefault
                    ? UnavailableReason ?? "The SQLDBA.ORG upload is unavailable."
                    : "Azure Blob Storage is not configured. Provide a connection string or SAS token.");

            // AzCopy test: just check the exe exists. The SQLDBA.ORG drop never uses azcopy (its token would sit in
            // azcopy's command line), so in marker mode the test says so instead of passing.
            if (_uploadMethod == "azcopy" && _useSqldbaDefault)
                return (false, AzCopyRefusal);
            if (_uploadMethod == "azcopy")
            {
                var azPath = ResolveAzCopyPath();
                if (azPath == null)
                    return (false, "AzCopy.exe not found. Specify the path or ensure it is on your system PATH.");
                return (true, $"AzCopy found at: {azPath}. Auth mode: {AuthMode}");
            }

            try
            {
                var containerClient = GetContainerClient();

                // 1. Try GetProperties — works with full account/container SAS
                try
                {
                    var properties = await containerClient.GetPropertiesAsync(cancellationToken: ct);
                    return (true, $"Connected to container '{EffectiveContainer}' ({AuthMode}). Last modified: {properties.Value.LastModified:u}");
                }
                catch (Azure.RequestFailedException) { /* SAS may not have read/list — try next */ }

                // 2. Try listing — works with list-scoped SAS
                try
                {
                    var effectivePrefix = EffectivePrefix;
                    var prefix = string.IsNullOrEmpty(effectivePrefix) ? null : effectivePrefix.TrimEnd('/') + "/";
                    int count = 0;
                    await foreach (var blob in containerClient.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix, ct))
                    {
                        count++;
                        if (count >= 1) break;
                    }
                    return (true, $"Connected to container '{EffectiveContainer}'{(prefix != null ? $"/{effectivePrefix}" : "")} ({AuthMode}). Listed {count} blob(s).");
                }
                catch (Azure.RequestFailedException) { /* SAS may be write-only — try probe upload */ }

                // 3. Write-only SAS: upload a tiny probe blob then delete it. In marker mode the token is create-only:
                // the probe gets a unique name, never overwrites, and is not deleted (the token cannot delete).
                var probePrefix = EffectivePrefix;
                var probeLeaf = _useSqldbaDefault ? $".test-probe-{Guid.NewGuid():N}" : ".test-probe";
                var probeName = string.IsNullOrEmpty(probePrefix)
                    ? probeLeaf
                    : probePrefix.TrimEnd('/') + "/" + probeLeaf;
                var blobClient = containerClient.GetBlobClient(probeName);
                using var probeStream = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("probe"));
                if (_useSqldbaDefault)
                {
                    await blobClient.UploadAsync(probeStream, overwrite: false, ct);
                    return (true, $"Connected to container '{EffectiveContainer}' ({AuthMode}). Write access confirmed; the probe file stays.");
                }
                await blobClient.UploadAsync(probeStream, overwrite: true, ct);
                try { await blobClient.DeleteIfExistsAsync(cancellationToken: ct); } catch { /* best-effort */ }
                return (true, $"Connected to container '{EffectiveContainer}' ({AuthMode}). Write access confirmed.");
            }
            // K5: a cancelled test is not a failed one: no error line, and the text says what happened.
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct))
            {
                CancellationClassifier.LogCoincident(_logger, ex);
                return (false, "The connection test was cancelled.");
            }
            catch (Exception ex)
            {
                _logger.LogError("Azure Blob connection test failed: {Error}", SasRedactor.Describe(ex));
                return (false, FailureText(ex, "Connection failed"));
            }
        }

        private BlobContainerClient GetContainerClient()
        {
            if (_useSqldbaDefault)
            {
                // The token is read here, at the moment of use, and held in no field; host and container are code.
                var token = MarkerToken(out var reason) ?? throw new InvalidOperationException(reason);
                var markerUri = new Uri($"https://{SqldbaDefaultUpload.AccountName}.blob.core.windows.net?{token}");
                var options = TransportForThisFlow.Value is { } transport ? new BlobClientOptions { Transport = transport } : null;
                return new BlobServiceClient(markerUri, options).GetBlobContainerClient(EffectiveContainer);
            }

            if (!string.IsNullOrWhiteSpace(_connectionString))
            {
                var client = new BlobServiceClient(_connectionString);
                return client.GetBlobContainerClient(EffectiveContainer);
            }

            // SAS token auth — use BlobServiceClient so the container name isn't doubled
            var serviceUri = new Uri($"https://{_storageAccountName}.blob.core.windows.net?{_sasToken!.TrimStart('?')}");
            var serviceClient = new BlobServiceClient(serviceUri);
            return serviceClient.GetBlobContainerClient(EffectiveContainer);
        }

        // ──────────────── Export Methods ────────────────

        /// <summary>
        /// Exports a DataTable as a CSV file to Azure Blob Storage.
        /// Returns the blob URI on success.
        /// </summary>
        public async Task<ExportResult> ExportDataTableAsync(
            DataTable data,
            string exportName,
            string? serverName = null,
            CancellationToken ct = default)
        {
            if (!IsConfigured)
                return ExportResult.Fail(UnavailableReason ?? "Azure Blob Storage is not configured.");

            var csv = DataTableToCsv(data);
            var blobName = BuildBlobName(exportName, serverName);

            return await UploadCsvAsync(csv, blobName, exportName, data.Rows.Count, ct);
        }

        /// <summary>
        /// Exports a list of key-value results (e.g., Quick Check, audit results) as CSV.
        /// </summary>
        public async Task<ExportResult> ExportKeyValueResultsAsync(
            List<(string Category, string Check, string Status, string Detail)> results,
            string exportName,
            string? serverName = null,
            CancellationToken ct = default)
        {
            if (!IsConfigured)
                return ExportResult.Fail(UnavailableReason ?? "Azure Blob Storage is not configured.");

            var sb = new StringBuilder();
            sb.AppendLine("Category,Check,Status,Detail");
            foreach (var (category, check, status, detail) in results)
            {
                sb.AppendLine($"{EscapeCsv(category)},{EscapeCsv(check)},{EscapeCsv(status)},{EscapeCsv(detail)}");
            }

            var blobName = BuildBlobName(exportName, serverName);
            return await UploadCsvAsync(sb.ToString(), blobName, exportName, results.Count, ct);
        }

        /// <summary>
        /// Exports raw CSV content (pre-formatted) to Azure Blob Storage.
        /// </summary>
        public async Task<ExportResult> ExportRawCsvAsync(
            string csvContent,
            string exportName,
            int rowCount = 0,
            string? serverName = null,
            CancellationToken ct = default)
        {
            if (!IsConfigured)
                return ExportResult.Fail(UnavailableReason ?? "Azure Blob Storage is not configured.");

            var blobName = BuildBlobName(exportName, serverName);
            return await UploadCsvAsync(csvContent, blobName, exportName, rowCount, ct);
        }

        /// <summary>
        /// Uploads a single CSV file from disk to Azure Blob Storage.
        /// Called as a fire-and-forget step after local CSV generation.
        /// Returns silently on any error — never throws.
        /// </summary>
        public async Task<ExportResult> UploadLocalCsvAsync(string filePath, string? serverName = null, CancellationToken ct = default)
        {
            if (!IsConfigured || !_autoUploadCsvs)
                return ExportResult.Fail(UnavailableReason ?? "Auto-upload not enabled or Azure not configured.");

            try
            {
                if (!File.Exists(filePath))
                    return ExportResult.Fail($"File not found: {filePath}");

                // M14 (lane bundle-chain-ingest-hardening): the file's BYTES go up unchanged, so a triage-family file keeps its
                // UTF-8 BOM and the chain decodes it by that BOM (it used to be read as text and re-encoded without one). The
                // text is decoded here only for the rough row count. Guard: UploadBlobNameTests.A_local_file_uploads_its_bytes_unchanged.
                var rawBytes = await File.ReadAllBytesAsync(filePath, ct);
                string csvContent;
                using (var reader = new StreamReader(new MemoryStream(rawBytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                    csvContent = await reader.ReadToEndAsync(ct);
                var exportName = Path.GetFileNameWithoutExtension(filePath);
                var rowCount = csvContent.Split('\n').Length - 2; // rough: minus header and trailing newline

                // Local filename already contains server + timestamp — just prepend the blob prefix
                var fileName = Path.GetFileName(filePath);
                var parts = new List<string>();
                var prefix = EffectivePrefix;
                if (!string.IsNullOrEmpty(prefix))
                    parts.Add(prefix.TrimEnd('/'));
                parts.Add(fileName);
                var blobName = string.Join("/", parts);
                var result = await UploadCsvAsync(rawBytes, blobName, exportName, Math.Max(0, rowCount), ct);

                if (result.Success)
                    _logger.LogInformation("Auto-uploaded {FileName} to Azure Blob: {BlobName}", Path.GetFileName(filePath), result.BlobName);
                else if (!ct.IsCancellationRequested)   // K5: a cancelled upload is not a failed one
                    _logger.LogWarning("Auto-upload failed for {FileName}: {Message}", Path.GetFileName(filePath), result.Message);

                return result;
            }
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct))
            {
                CancellationClassifier.LogCoincident(_logger, ex);
                return new ExportResult { Success = false, Message = "Upload cancelled." };   // K5: says what happened; not logged as a failure
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Auto-upload failed for {FileName} (likely firewall/network issue): {Error}",
                    Path.GetFileName(filePath), SasRedactor.Describe(ex));
                return ExportResult.Fail(FailureText(ex, "Upload failed"));
            }
        }

        /// <summary>
        /// Batch-uploads all CSV files from the output folder to Azure Blob Storage.
        /// Designed to run after an audit sequence completes. Never throws.
        /// Returns a summary of successes/failures for notification purposes.
        /// </summary>
        public async Task<(int Uploaded, int Failed, List<string> Errors)> UploadOutputFolderCsvsAsync(
            IEnumerable<string> csvFilePaths, string? serverName = null, CancellationToken ct = default)
        {
            int uploaded = 0, failed = 0;
            var errors = new List<string>();

            if (!IsConfigured || !_autoUploadCsvs)
            {
                errors.Add(UnavailableReason ?? "Auto-upload not enabled or Azure not configured.");
                return (0, 0, errors);
            }

            foreach (var filePath in csvFilePaths)
            {
                if (ct.IsCancellationRequested) break;

                var result = await UploadLocalCsvAsync(filePath, serverName, ct);
                if (!result.Success && ct.IsCancellationRequested) break;   // K5: a cancelled upload is not counted as a failed one
                if (result.Success)
                    uploaded++;
                else
                {
                    failed++;
                    errors.Add($"{Path.GetFileName(filePath)}: {result.Message}");
                }
            }

            if (uploaded > 0)
                _logger.LogInformation("Azure auto-upload batch complete: {Uploaded} uploaded, {Failed} failed", uploaded, failed);
            if (failed > 0)
                _logger.LogWarning("Azure auto-upload: {Failed} file(s) failed — {Errors}", failed, string.Join("; ", errors));

            return (uploaded, failed, errors);
        }

        /// <summary>
        /// Lists recent exports in the blob container.
        /// </summary>
        public async Task<List<BlobExportInfo>> ListExportsAsync(int maxResults = 50, CancellationToken ct = default)
        {
            if (!IsConfigured)
                return new List<BlobExportInfo>();

            var results = new List<BlobExportInfo>();

            try
            {
                var containerClient = GetContainerClient();

                var effectivePrefix = EffectivePrefix;
                var prefix = string.IsNullOrEmpty(effectivePrefix) ? "" : effectivePrefix.TrimEnd('/') + "/";

                await foreach (var blob in containerClient.GetBlobsAsync(
                    traits: BlobTraits.Metadata, states: BlobStates.None,
                    prefix: prefix, cancellationToken: ct))
                {
                    results.Add(new BlobExportInfo
                    {
                        Name = blob.Name,
                        Size = blob.Properties.ContentLength ?? 0,
                        LastModified = blob.Properties.LastModified?.UtcDateTime ?? DateTime.MinValue,
                        ContentType = blob.Properties.ContentType
                    });

                    if (results.Count >= maxResults) break;
                }

                // Sort by most recent first
                results.Sort((a, b) => b.LastModified.CompareTo(a.LastModified));
            }
            // K5: a cancelled listing is not a failed one; what was listed so far is returned, as before.
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); }
            catch (Exception ex)
            {
                _logger.LogError("Failed to list blob exports: {Error}", SasRedactor.Describe(ex));
            }

            return results;
        }

        /// <summary>
        /// Deletes a specific export blob.
        /// </summary>
        public async Task<bool> DeleteExportAsync(string blobName, CancellationToken ct = default)
        {
            if (!IsConfigured) return false;

            try
            {
                var containerClient = GetContainerClient();
                var blobClient = containerClient.GetBlobClient(blobName);
                var response = await blobClient.DeleteIfExistsAsync(cancellationToken: ct);
                return response.Value;
            }
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(_logger, ex); return false; }
            catch (Exception ex)
            {
                _logger.LogError("Failed to delete blob {BlobName}: {Error}", blobName, SasRedactor.Describe(ex));
                return false;
            }
        }

        // ──────────────── Internal Helpers ────────────────

        // Text built in memory (the export members) goes up as UTF-8 without a BOM, as before.
        private Task<ExportResult> UploadCsvAsync(
            string csvContent, string blobName, string exportName, int rowCount, CancellationToken ct)
            => UploadCsvAsync(Encoding.UTF8.GetBytes(csvContent), blobName, exportName, rowCount, ct);

        // EVERY upload path ends here (the export members through the text overload above, UploadLocalCsvAsync with the
        // file's bytes), so the blob-name rule is applied once, here: UploadBlobName.ForUpload (I3, lane
        // bundle-chain-ingest-hardening; guard UploadBlobNameTests). The connection-test probe in TestConnectionAsync is the
        // one blob this class writes outside it, on purpose: its leading '.' keeps the chain from ever importing it.
        private async Task<ExportResult> UploadCsvAsync(
            byte[] rawBytes, string blobName, string exportName, int rowCount, CancellationToken ct)
        {
            try
            {
                blobName = UploadBlobName.ForUpload(blobName);

                // Marker mode: every upload gets its own blob name (SqldbaDefaultUpload.WithUploadSuffix), so two installs
                // that export a same-named server at the same second never compete for one name in a shared container.
                if (_useSqldbaDefault)
                    blobName = SqldbaDefaultUpload.WithUploadSuffix(blobName);

                byte[] uploadBytes;

                if (_compressUploads)
                {
                    uploadBytes = GzipCompress(rawBytes);
                    blobName += ".gz";
                }
                else
                {
                    uploadBytes = rawBytes;
                }

                // Every marker-mode upload is ONE Put Blob (a create-only token refuses block uploads), so a file
                // larger than one Put Blob carries is refused here, never split into blocks.
                if (_useSqldbaDefault && uploadBytes.LongLength > SqldbaDefaultUpload.MaxSinglePutBytes)
                    return ExportResult.Fail(
                        $"{Path.GetFileName(blobName)} is {FormatSize(uploadBytes.LongLength)}, more than the "
                        + $"{FormatSize(SqldbaDefaultUpload.MaxSinglePutBytes)} the SQLDBA.ORG upload sends in one request. SQLTriage did not upload it.");

                if (_uploadMethod == "azcopy")
                    return await UploadViaAzCopyAsync(uploadBytes, blobName, exportName, rowCount, rawBytes.Length, ct);

                return await UploadViaSdkAsync(uploadBytes, blobName, exportName, rowCount, rawBytes.Length, ct);
            }
            catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct))
            {
                CancellationClassifier.LogCoincident(_logger, ex);
                return new ExportResult { Success = false, Message = "Upload cancelled." };   // K5: says what happened; not logged as a failure
            }
            catch (Exception ex)
            {
                _logger.LogError("Failed to upload CSV to blob {BlobName}: {Error}", blobName, SasRedactor.Describe(ex));
                return ExportResult.Fail(FailureText(ex, "Upload failed"));
            }
        }

        private async Task<ExportResult> UploadViaSdkAsync(
            byte[] uploadBytes, string blobName, string exportName, int rowCount, long originalSize, CancellationToken ct)
        {
            var containerClient = GetContainerClient();
            var blobClient = containerClient.GetBlobClient(blobName);
            using var stream = new MemoryStream(uploadBytes);

            var headers = new BlobHttpHeaders
            {
                ContentType = "text/csv",
                // Content-Encoding names a compression coding (gzip/br). "utf-8" is not one, and
                // blobs served with it make browsers fail the download with a decoding error —
                // uncompressed uploads must carry NO Content-Encoding at all.
                ContentEncoding = _compressUploads ? "gzip" : null
            };

            await blobClient.UploadAsync(stream, BuildUploadOptions(_useSqldbaDefault, headers, new Dictionary<string, string>
            {
                ["exportName"] = exportName,
                ["rowCount"] = rowCount.ToString(),
                ["exportedAt"] = DateTime.UtcNow.ToString("o"),
                ["machineName"] = Environment.MachineName,
                ["appVersion"] = GetAppVersion(),
                ["compressed"] = _compressUploads.ToString(),
                ["originalSizeBytes"] = originalSize.ToString()
            }), ct);

            var uri = blobClient.Uri.ToString();
            return BuildResult(blobName, exportName, rowCount, uploadBytes.Length, originalSize, uri);
        }

        /// <summary>
        /// The SDK upload's options. In marker mode: never overwrite (If-None-Match: *; a create-only token refuses an
        /// overwrite anyway, and this keeps the request honest), and ONE Put Blob: the single-shot threshold is set to
        /// <see cref="SqldbaDefaultUpload.MaxSinglePutBytes"/>, so the SDK never splits a file into blocks, which a
        /// create-only token refuses. Census: SqldbaDefaultUploadTests.MarkerUploadIsOnePutBlob.
        /// </summary>
        internal static BlobUploadOptions BuildUploadOptions(bool sqldbaDefault, BlobHttpHeaders headers, IDictionary<string, string> metadata)
        {
            var options = new BlobUploadOptions { HttpHeaders = headers, Metadata = metadata };
            if (sqldbaDefault)
            {
                options.Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All };
                options.TransferOptions = new StorageTransferOptions { InitialTransferSize = SqldbaDefaultUpload.MaxSinglePutBytes };
            }
            return options;
        }

        private const string AzCopyRefusal = "The SQLDBA.ORG default upload uses the built-in uploader only.";

        /// <summary>
        /// The failure text for an upload-path exception, always through <see cref="SasRedactor"/>. In marker mode a
        /// refused token (403 AuthenticationFailed, which the W0-9 drill measured for a deleted policy) says what to do for
        /// this edition (a demo bundle gets no update remedy: an app update does not replace it), and a name collision
        /// under a create-only token (403 UnauthorizedBlobOverwrite, measured) says the file is already there and nothing
        /// was replaced, with no retry advice (the SDK's own retry reuses the name, so a lost response can meet this 403
        /// for a file that WAS stored); neither is reported as the other. Census:
        /// SqldbaDefaultUploadTests.RefusedTokenTextFollowsTheEdition.
        /// </summary>
        private string FailureText(Exception ex, string prefix)
        {
            if (_useSqldbaDefault && ex is RequestFailedException rfe)
            {
                if (string.Equals(rfe.ErrorCode, "AuthenticationFailed", StringComparison.Ordinal))
                    return SqldbaDefaultEdition switch
                    {
                        FullTierState.Available => "SQLDBA.ORG refused this install's upload token. Ask SQLDBA for a re-issued SQLTriage bundle.",
                        FullTierState.DemoLicence => "The SQLDBA.ORG upload token in this demo bundle was refused.",
                        _ => "SQLDBA.ORG refused this install's upload token. Update SQLTriage to get a new one.",
                    };
                if (string.Equals(rfe.ErrorCode, "UnauthorizedBlobOverwrite", StringComparison.Ordinal)
                    || string.Equals(rfe.ErrorCode, "BlobAlreadyExists", StringComparison.Ordinal))
                    return "SQLDBA.ORG storage already holds a file with this name. SQLTriage replaced nothing.";
            }
            return $"{prefix}: {SafeErrorText.ForResult(ex, _logger)}";
        }

        private async Task<ExportResult> UploadViaAzCopyAsync(
            byte[] uploadBytes, string blobName, string exportName, int rowCount, long originalSize, CancellationToken ct)
        {
            // The SQLDBA.ORG token would otherwise sit in azcopy's command line.
            if (_useSqldbaDefault) return ExportResult.Fail(AzCopyRefusal);

            var azPath = ResolveAzCopyPath()
                ?? throw new AuthoredInvalidOperationException("AzCopy.exe not found. Set the path in Azure Blob settings.");

            // Write to a temp file
            var tempFile = Path.Combine(Path.GetTempPath(), $"sqlha-export-{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(tempFile, uploadBytes, ct);

                // Build the destination URL
                string destUrl;
                if (!string.IsNullOrWhiteSpace(_connectionString))
                {
                    // Parse account name from connection string
                    var match = System.Text.RegularExpressions.Regex.Match(
                        _connectionString, @"AccountName=([^;]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    var account = match.Success ? match.Groups[1].Value : throw new AuthoredInvalidOperationException("Cannot parse AccountName from connection string for AzCopy");
                    // Extract account key for SAS generation — or use the connection string directly isn't possible with azcopy
                    // AzCopy with connection string needs env var AZURE_STORAGE_CONNECTION_STRING
                    destUrl = $"https://{account}.blob.core.windows.net/{_containerName}/{blobName}";
                }
                else
                {
                    destUrl = $"https://{_storageAccountName}.blob.core.windows.net/{_containerName}/{blobName}?{_sasToken!.TrimStart('?')}";
                }

                _logger.LogInformation("AzCopy: {AzPath} copy \"{TempFile}\" \"{DestUrl}\"",
                    azPath, tempFile, destUrl.Split('?')[0] + "?<sas-redacted>");

                var psi = new System.Diagnostics.ProcessStartInfo(azPath, $"copy \"{tempFile}\" \"{destUrl}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                // If using connection string, pass via env var
                if (!string.IsNullOrWhiteSpace(_connectionString))
                    psi.Environment["AZURE_STORAGE_CONNECTION_STRING"] = _connectionString;

                using var proc = System.Diagnostics.Process.Start(psi)
                    ?? throw new InvalidOperationException("Failed to start AzCopy process");
                // Read stdout and stderr concurrently to avoid deadlock
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                await proc.WaitForExitAsync(ct);
                var stdout = await stdoutTask;
                var stderr = await stderrTask;

                if (proc.ExitCode != 0)
                {
                    // AzCopy v10 writes errors to stdout, not stderr
                    var detail = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
                    _logger.LogWarning("AzCopy exit code {Code}.\nStdOut: {StdOut}\nStdErr: {StdErr}", proc.ExitCode,
                        SasRedactor.Redact(stdout), SasRedactor.Redact(stderr));
                    return ExportResult.Fail($"AzCopy failed (exit {proc.ExitCode}): {detail}");
                }

                return BuildResult(blobName, exportName, rowCount, uploadBytes.Length, originalSize, destUrl.Split('?')[0]);
            }
            finally
            {
                try { File.Delete(tempFile); } catch (Exception ex) { _logger.LogDebug("[AzureBlob] Failed to delete temp file: {Path}: {Error}", tempFile, SasRedactor.Describe(ex)); }
            }
        }

        private ExportResult BuildResult(string blobName, string exportName, int rowCount, long uploadSize, long originalSize, string uri)
        {
            var ratio = _compressUploads
                ? $" (compressed {FormatSize(originalSize)} -> {FormatSize(uploadSize)}, {(1.0 - (double)uploadSize / originalSize) * 100:F0}% saved)"
                : "";

            _logger.LogInformation("Exported {ExportName} to blob {BlobName} ({Rows} rows, {Size} bytes{Ratio})",
                exportName, blobName, rowCount, uploadSize, ratio);

            _auditLog?.LogExportOperation("AzureBlob", blobName, true);

            return new ExportResult
            {
                Success = true,
                BlobName = blobName,
                BlobUri = StripQuery(uri),
                RowCount = rowCount,
                SizeBytes = uploadSize,
                Message = _compressUploads
                    ? $"Exported {rowCount} rows to {blobName} ({FormatSize(originalSize)} -> {FormatSize(uploadSize)} compressed)"
                    : $"Exported {rowCount} rows to {blobName}"
            };
        }

        /// <summary>A blob URI without its query string: the SDK's blob URI carries the SAS.</summary>
        private static string StripQuery(string uri) => uri.Split('?', 2)[0];

        private string? ResolveAzCopyPath()
        {
            // User-configured path first
            if (!string.IsNullOrWhiteSpace(_azcopyPath) && File.Exists(_azcopyPath))
                return _azcopyPath;

            // Check common locations
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "azcopy.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft SDKs", "Azure", "AzCopy", "azcopy.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Azure", "AzCopy", "azcopy.exe")
            };
            foreach (var path in candidates)
                if (File.Exists(path)) return path;

            // Check PATH
            try
            {
                var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var full = Path.Combine(dir.Trim(), "azcopy.exe");
                    if (File.Exists(full)) return full;
                }
            }
            catch (Exception ex) { _logger.LogDebug("[AzureBlob] Error scanning PATH for azcopy: {Error}", SasRedactor.Describe(ex)); }

            return null;
        }

        private static byte[] GzipCompress(byte[] data)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(data, 0, data.Length);
            }
            return output.ToArray();
        }

        private static string FormatSize(long bytes)
        {
            if (bytes > 1024 * 1024) return $"{bytes / 1024.0 / 1024.0:F1} MB";
            if (bytes > 1024) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes} B";
        }

        private string BuildBlobName(string exportName, string? serverName)
        {
            var date = DateTime.UtcNow;
            var safeName = SanitizeBlobName(exportName);
            var safeServer = string.IsNullOrEmpty(serverName) ? "default" : SanitizeBlobName(serverName);
            var timestamp = date.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

            var parts = new List<string>();
            var prefix = EffectivePrefix;
            if (!string.IsNullOrEmpty(prefix))
                parts.Add(prefix.TrimEnd('/'));
            parts.Add($"{safeName}_{safeServer}_{timestamp}.csv");

            return string.Join("/", parts);
        }

        private static string SanitizeBlobName(string name)
        {
            var sb = new StringBuilder(name.Length);
            foreach (var c in name)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            return sb.ToString();
        }

        // ──────────────── CSV Generation ────────────────

        /// <summary>
        /// Converts a DataTable to a CSV string with proper escaping.
        /// </summary>
        public static string DataTableToCsv(DataTable table)
        {
            var sb = new StringBuilder();

            // Header row
            for (int i = 0; i < table.Columns.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(EscapeCsv(table.Columns[i].ColumnName));
            }
            sb.AppendLine();

            // Data rows
            foreach (DataRow row in table.Rows)
            {
                for (int i = 0; i < table.Columns.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    var val = row[i];
                    if (val == null || val == DBNull.Value)
                        sb.Append("");
                    else
                        sb.Append(EscapeCsv(val.ToString() ?? ""));
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }

        private static string EscapeCsv(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            {
                return "\"" + value.Replace("\"", "\"\"") + "\"";
            }
            return value;
        }

        private static string GetAppVersion()
        {
            try
            {
                var versionPath = Path.Combine(AppContext.BaseDirectory, "Config", "version.json");
                if (File.Exists(versionPath))
                {
                    var json = File.ReadAllText(versionPath);
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    return doc.RootElement.GetProperty("version").GetString() ?? "unknown";
                }
            }
            // The exception text, never the object: UploadSinkRedactionCensusTests reads every logger call in this class.
            catch (Exception ex) { Serilog.Log.Debug("[AzureBlob] Failed to read version.json: {Error}", SasRedactor.Describe(ex)); }
            return "unknown";
        }

        /// <summary>
        /// Returns a dictionary of connection diagnostics (no secrets) for troubleshooting.
        /// </summary>
        public Dictionary<string, string> GetDiagnostics()
        {
            var diag = new Dictionary<string, string>
            {
                ["Auth Mode"] = AuthMode,
                ["Is Configured"] = IsConfigured.ToString(),
                ["Container Name"] = EffectiveContainer ?? "(null)",
                ["Blob Prefix"] = string.IsNullOrEmpty(EffectivePrefix) ? "(none)" : EffectivePrefix!,
                ["Upload Method"] = _uploadMethod,
                ["Compress Uploads"] = _compressUploads.ToString(),
                ["Auto Upload CSVs"] = _autoUploadCsvs.ToString()
            };

            if (_useSqldbaDefault)
            {
                diag["Storage Account Name"] = SqldbaDefaultUpload.AccountName;
                diag["Constructed Endpoint"] = $"https://{SqldbaDefaultUpload.AccountName}.blob.core.windows.net/{EffectiveContainer}";
                diag["Token Source"] = _bundle?.UploadConfig is { HasToken: true } upload
                    ? $"SQLTriage bundle (si={(upload.PolicyName.Length > 0 ? upload.PolicyName : "none")})"
                    : "absent";
                if (UnavailableReason is { } unavailable) diag["Unavailable"] = unavailable;
            }
            else if (AuthMode == "connectionstring" && !string.IsNullOrWhiteSpace(_connectionString))
            {
                // Extract account name from connection string without revealing the key
                var match = System.Text.RegularExpressions.Regex.Match(
                    _connectionString, @"AccountName=([^;]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                diag["Account Name (from ConnStr)"] = match.Success ? match.Groups[1].Value : "(could not parse)";

                var endpointMatch = System.Text.RegularExpressions.Regex.Match(
                    _connectionString, @"BlobEndpoint=([^;]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (endpointMatch.Success)
                    diag["Blob Endpoint (from ConnStr)"] = endpointMatch.Groups[1].Value;

                var protocolMatch = System.Text.RegularExpressions.Regex.Match(
                    _connectionString, @"DefaultEndpointsProtocol=([^;]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                diag["Protocol"] = protocolMatch.Success ? protocolMatch.Groups[1].Value : "(default)";

                diag["Account Key Present"] = _connectionString.Contains("AccountKey=", StringComparison.OrdinalIgnoreCase) ? "Yes" : "No";
                diag["SharedAccessSignature in ConnStr"] = _connectionString.Contains("SharedAccessSignature=", StringComparison.OrdinalIgnoreCase) ? "Yes" : "No";
            }
            else if (AuthMode == "sastoken")
            {
                diag["Storage Account Name"] = _storageAccountName ?? "(null)";
                diag["Constructed Endpoint"] = $"https://{_storageAccountName}.blob.core.windows.net/{EffectiveContainer}";

                if (!string.IsNullOrWhiteSpace(_sasToken))
                {
                    // Parse SAS token parameters (these are not secret — only the sig is)
                    var token = _sasToken.TrimStart('?');
                    foreach (var param in token.Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var parts = param.Split('=', 2);
                        if (parts.Length != 2) continue;
                        var key = parts[0];
                        var val = parts[1];
                        var label = key switch
                        {
                            "sv" => "SAS API Version (sv)",
                            "ss" => "SAS Services (ss)",
                            "srt" => "SAS Resource Types (srt)",
                            "sp" => "SAS Permissions (sp)",
                            "se" => "SAS Expiry (se)",
                            "st" => "SAS Start (st)",
                            "spr" => "SAS Protocol (spr)",
                            "sig" => "SAS Signature (sig)",
                            "sr" => "SAS Resource (sr)",
                            _ => $"SAS {key}"
                        };
                        // Mask the signature
                        diag[label] = key == "sig" ? $"(present, {val.Length} chars)" : Uri.UnescapeDataString(val);
                    }
                }
                else
                {
                    diag["SAS Token"] = "(empty)";
                }
            }
            else
            {
                diag["Note"] = "No credentials configured";
            }

            if (_uploadMethod == "azcopy")
            {
                var azPath = ResolveAzCopyPath();
                diag["AzCopy Path"] = azPath ?? "(not found)";
            }

            return diag;
        }

        private static string DecryptIfNeeded(string? value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            if (CredentialProtector.IsEncrypted(value))
                return CredentialProtector.Decrypt(value);
            return value;
        }
    }

    public class ExportResult
    {
        public bool Success { get; set; }
        public string? BlobName { get; set; }
        public string? BlobUri { get; set; }
        public int RowCount { get; set; }
        public long SizeBytes { get; set; }
        private string _message = "";

        /// <summary>
        /// The ONE chokepoint for every failure and success text, whether set through <see cref="Fail"/> or an object
        /// initializer: the setter redacts any SAS signature. Census: AzureBlobExportSecretTwinTests.MessageSetterRedacts.
        /// </summary>
        public string Message { get => _message; set => _message = SasRedactor.Redact(value) ?? ""; }

        public static ExportResult Fail(string message) => new() { Success = false, Message = message };
    }

    public class BlobExportInfo
    {
        public string Name { get; set; } = "";
        public long Size { get; set; }
        public DateTime LastModified { get; set; }
        public string? ContentType { get; set; }
    }
}
