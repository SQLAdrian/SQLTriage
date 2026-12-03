/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services.Licensing;

/// <summary>What <see cref="UserSettingsLicenseExtensions.WipeLicense"/> did: Removed, or the reason it failed.</summary>
public sealed record LicenceWipeResult(bool Removed, string? Error);

/// <summary>
/// Extension methods on <see cref="SQLTriage.Data.UserSettingsService"/> for reading and
/// writing the license section of user-settings.json.
///
/// The license is stored under a top-level "License" key in user-settings.json:
/// <code>
/// {
///   "License": {
///     "ClientName": "Acme Corp",
///     "EncryptedKey": "&lt;base64-DPAPI-wrapped-32-bytes&gt;"
///   }
/// }
/// </code>
///
/// Because <see cref="UserSettingsService"/> does not expose a generic property-bag API,
/// these extensions read and rewrite the settings file directly via <see cref="JsonNode"/>.
/// They acquire no lock on the service's internal state — callers should treat this as a
/// low-frequency operation (startup + activation only).
/// </summary>
public static class UserSettingsLicenseExtensions
{
    private const string LicenseSectionKey = "License";
    private const string ClientNameKey = "ClientName";
    private const string EncryptedKeyKey = "EncryptedKey";

    /// <summary>
    /// Reads the saved license from user-settings.json.
    /// Returns (null, null) if no license section is present or if either field is missing.
    /// </summary>
    public static (string? ClientName, byte[]? EncryptedKey) GetSavedLicense(
        this SQLTriage.Data.UserSettingsService userSettings)
    {
        var filePath = ResolveFilePath(userSettings);
        if (!File.Exists(filePath)) return (null, null);

        try
        {
            var json = File.ReadAllText(filePath);
            var root = JsonNode.Parse(json);
            if (root is null) return (null, null);

            var section = root[LicenseSectionKey];
            if (section is null) return (null, null);

            var clientName = section[ClientNameKey]?.GetValue<string>();
            var encKeyBase64 = section[EncryptedKeyKey]?.GetValue<string>();

            if (string.IsNullOrWhiteSpace(clientName) || string.IsNullOrWhiteSpace(encKeyBase64))
                return (null, null);

            byte[]? encKey = null;
            try { encKey = Convert.FromBase64String(encKeyBase64); }
            catch (FormatException) { return (null, null); }

            return (clientName, encKey);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[UserSettingsLicense] GetSavedLicense failed: {ex.Message}");
            return (null, null);
        }
    }

    /// <summary>
    /// Persists the license to user-settings.json, merging into any existing content.
    /// </summary>
    public static void SaveLicense(
        this SQLTriage.Data.UserSettingsService userSettings,
        string clientName,
        byte[] dpapiWrappedKey)
    {
        if (string.IsNullOrWhiteSpace(clientName))
            throw new ArgumentException("clientName is required", nameof(clientName));
        if (dpapiWrappedKey is null || dpapiWrappedKey.Length == 0)
            throw new ArgumentException("dpapiWrappedKey is required", nameof(dpapiWrappedKey));

        UpdateLicenseSection(userSettings, section =>
        {
            section[ClientNameKey] = clientName;
            section[EncryptedKeyKey] = Convert.ToBase64String(dpapiWrappedKey);
        });
    }

    /// <summary>
    /// Removes the License section from user-settings.json entirely.
    /// </summary>
    public static void ClearLicense(this SQLTriage.Data.UserSettingsService userSettings)
    {
        var filePath = ResolveFilePath(userSettings);
        if (!File.Exists(filePath)) return;

        try
        {
            var json = File.ReadAllText(filePath);
            var root = JsonNode.Parse(json);
            if (root is null) return;

            var obj = root.AsObject();
            obj.Remove(LicenseSectionKey);

            WriteAtomic(filePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[UserSettingsLicense] ClearLicense failed: {ex.Message}");
        }
    }

    /// <summary>
    /// INV-L2 / decisions 2026-10-21-1919 (lane licence-leases-and-revocation): REMOVES the saved licence and PROVES it.
    /// Unlike <see cref="ClearLicense"/>, which swallows every failure, this removes the License section, re-reads the
    /// file and asserts <see cref="GetSavedLicense"/> is (null, null), logs the removal at Warning, and returns a result
    /// the caller logs at Error when it failed. Called for a revoked lease, and for a leased licence past
    /// notAfterUtc + graceHours. A later settings save does not resurrect the section (UserSettingsService writes its
    /// own properties over the file it re-reads). Guard: LeaseUnlockTests (the wipe assertion mutation).
    /// </summary>
    public static LicenceWipeResult WipeLicense(
        this SQLTriage.Data.UserSettingsService userSettings, string why, ILogger? logger = null)
    {
        var filePath = ResolveFilePath(userSettings);
        try
        {
            if (File.Exists(filePath))
            {
                var root = JsonNode.Parse(File.ReadAllText(filePath));
                if (root is JsonObject obj && obj.ContainsKey(LicenseSectionKey))
                {
                    obj.Remove(LicenseSectionKey);
                    WriteAtomic(filePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                }
            }

            // THE ASSERTION: re-read from disk. A wipe that did not land is a failure, never a silent success.
            var (name, key) = userSettings.GetSavedLicense();
            if (name is not null || key is not null)
                return new LicenceWipeResult(false, "the saved licence was still present after the wipe");

            logger?.LogWarning("[LicenseService] saved licence key removed ({Why}).", why);
            return new LicenceWipeResult(true, null);
        }
        catch (Exception ex)
        {
            return new LicenceWipeResult(false, SafeErrorText.ForSharedStore(ex, logger));
        }
    }

    // ── Private helpers ──────────────────────────────────────────────────────

    private static void UpdateLicenseSection(
        SQLTriage.Data.UserSettingsService userSettings,
        Action<JsonObject> mutate)
    {
        var filePath = ResolveFilePath(userSettings);

        try
        {
            JsonNode root;
            if (File.Exists(filePath))
            {
                var json = File.ReadAllText(filePath);
                root = JsonNode.Parse(json) ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            var rootObj = root.AsObject();

            JsonObject section;
            if (rootObj[LicenseSectionKey] is JsonObject existing)
            {
                section = existing;
            }
            else
            {
                section = new JsonObject();
                rootObj[LicenseSectionKey] = section;
            }

            mutate(section);

            var dir = Path.GetDirectoryName(filePath);
            if (dir is not null && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            WriteAtomic(filePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[UserSettingsLicense] UpdateLicenseSection failed: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Resolves the settings file path by ASKING the instance, via
    /// <c>UserSettingsService.SettingsFilePath</c>.
    ///
    /// <para>It used to take the service and discard it — the parameter was named <c>_</c> — and
    /// re-derive <c>%APPDATA%\SQLTriage\user-settings.json</c> itself, "mirroring" the constructor.
    /// Two copies of one path is a defect waiting for the day they disagree, and 2026-08-04 was
    /// that day: giving <see cref="UserSettingsService"/> a test seam moved the service's file
    /// without moving this one, so <see cref="ClearLicense"/> and <c>SaveLicense</c> would have gone
    /// on writing the operator's REAL profile while every test looked green. Derive the path from
    /// the object, never alongside it.</para>
    /// </summary>
    private static string ResolveFilePath(SQLTriage.Data.UserSettingsService userSettings)
        => userSettings.SettingsFilePath;

    private static void WriteAtomic(string filePath, string json)
    {
        var temp = filePath + ".lic.tmp";
        File.WriteAllText(temp, json);
        // K12 (R7): the one shared mover, synchronous and never cancellable (TransientHandleReplaceMoveCensusTests).
        SQLTriage.Data.AtomicFileMover.MoveOverTarget(temp, filePath);
    }
}
