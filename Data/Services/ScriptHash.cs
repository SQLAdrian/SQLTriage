/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// THE one hash of a shipped script's text (critic B-05, lane service-first-u8-stage2 ruling R5): SHA-256 over the
    /// text exactly as the runner reads it (File.ReadAllText, BOM stripped), CRLF normalised to LF, UTF-8 without BOM,
    /// lowercase hex. It IS <see cref="ScriptConfigurationMigrator.Sha256OfNormalised"/>, so a CRLF and an LF checkout of
    /// the same script hash alike. The footprint, <see cref="ScriptHashSource"/> and <see cref="ScriptManifest"/> use it;
    /// no other sha256 of a scripts/ file may exist in the app.
    /// </summary>
    public static class ScriptHash
    {
        public static string Of(string decodedText) => ScriptConfigurationMigrator.Sha256OfNormalised(decodedText ?? "");
    }

    /// <summary>
    /// Where a script's text came from, as the journal records it (R5; agreed with stage 3 on 2026-10-10, which adds
    /// SignedUpdate). <see cref="SignedUpdate"/> = the file under scripts/ is listed in a signed script manifest that
    /// verifies, its raw bytes hash to the listed sha256, and that sha256 is the hash of the text being sent (C13.7b,
    /// stage 2b ruling R8, critic C-12); <see cref="Release"/> = the text hashes to the value the release shipped for
    /// that file, per the embedded footprint (<see cref="RawDiagnosticsFootprint.ShippedSha256"/>); anything else is
    /// <see cref="OperatorSupplied"/>, and its manifest carries the script in full.
    /// Guards: ScriptHashSourceTests, RawDiagnosticsFootprintTests.
    /// </summary>
    public static class ScriptHashSource
    {
        public const string Release = "release";
        public const string OperatorSupplied = "operator-supplied";
        public const string SignedUpdate = "signed update";

        /// <param name="relativePath">The file's path in the release, forward slashes: "scripts/sp_Blitz.sql",
        /// "BPScripts/01. MaintenanceSolution.sql".</param>
        /// <param name="sha256">The text's <see cref="ScriptHash.Of"/>.</param>
        public static string For(string relativePath, string sha256) =>
            For(relativePath, sha256, AppContext.BaseDirectory);

        internal static string For(string relativePath, string sha256, string baseDirectory) =>
            For(relativePath, sha256, baseDirectory, new Updates.UpdateSignatureVerifier().VerifyBytes);

        /// <summary>
        /// The seam (C-12): <paramref name="verifyManifest"/>(manifest bytes, signature file bytes). The signed-update arm
        /// runs FIRST and only for scripts/&lt;bare name&gt;. It falls through to the footprint check on any doubt: no
        /// manifest or signature file, a signature that does not verify (the placeholder key always fails closed), a
        /// manifest <see cref="SignedScriptList.Parse"/> refuses, a file not listed, raw bytes that do not hash to the
        /// listed sha256, or a listed sha256 that is not the hash of the text being sent.
        /// </summary>
        internal static string For(string relativePath, string sha256, string baseDirectory, Func<byte[], byte[], bool> verifyManifest)
        {
            if (IsSignedUpdate(relativePath, sha256, baseDirectory, verifyManifest)) return SignedUpdate;
            return RawDiagnosticsFootprint.ShippedSha256(relativePath) is { } shipped
                && string.Equals(shipped, sha256, StringComparison.OrdinalIgnoreCase)
                    ? Release
                    : OperatorSupplied;
        }

        private static bool IsSignedUpdate(string relativePath, string sha256, string baseDirectory, Func<byte[], byte[], bool> verifyManifest)
        {
            try
            {
                var rel = RawDiagnosticsFootprint.Normalise(relativePath);
                const string prefix = "scripts/";
                if (!rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
                var name = rel.Substring(prefix.Length);
                if (name.Length == 0 || name.Contains('/')) return false;
                var dir = Path.Combine(baseDirectory, "scripts");
                var manifestPath = Path.Combine(dir, SignedScriptList.FileName);
                var sigPath = Path.Combine(dir, SignedScriptList.SignatureFileName);
                if (!File.Exists(manifestPath) || !File.Exists(sigPath)) return false;
                var manifest = File.ReadAllBytes(manifestPath);
                if (!verifyManifest(manifest, File.ReadAllBytes(sigPath))) return false;
                if (SignedScriptList.Parse(manifest) is not { } files || !files.TryGetValue(name, out var listed)) return false;
                var filePath = Path.Combine(dir, name);
                if (!File.Exists(filePath)) return false;
                var raw = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(filePath))).ToLowerInvariant();
                return string.Equals(raw, listed, StringComparison.Ordinal)
                    && string.Equals(listed, sha256, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;   // any doubt: not a signed update
            }
        }
    }

    /// <summary>
    /// The release footprint of the shipped scripts (critic B-06): Config/raw-diagnostics-footprint.json, compiled into
    /// the assembly as an EMBEDDED resource and read ONLY from there, never from disk, so an edited copy beside the
    /// executable cannot vouch for itself. In stage 2a it holds one thing per file: the <see cref="ScriptHash"/> of every
    /// shipped .sql file under scripts/ and BPScripts/, keyed by relative path, stamped from the lane's final tree.
    /// Guard: RawDiagnosticsFootprintTests (every hash matches the file in the tree; the resource, not the disk, is read).
    /// </summary>
    public static class RawDiagnosticsFootprint
    {
        public const string ResourceName = "SQLTriage.RawDiagnosticsFootprint";

        private static readonly Lazy<IReadOnlyDictionary<string, string>> _files = new(Load);

        /// <summary>Every file in the footprint and its shipped hash. Empty when the resource is absent (a build defect).</summary>
        public static IReadOnlyDictionary<string, string> Files => _files.Value;

        /// <summary>The shipped hash of <paramref name="relativePath"/>, or null when the release did not ship it.</summary>
        public static string? ShippedSha256(string relativePath) =>
            Files.TryGetValue(Normalise(relativePath), out var sha) ? sha : null;

        internal static string Normalise(string relativePath) => (relativePath ?? "").Replace('\\', '/').TrimStart('/');

        /// <summary>THE one derivation of a Full Diagnostics script's footprint key (critic C-05): "scripts/" + its
        /// ScriptPath with forward slashes. The runner's journal source and ForSelected both call it.</summary>
        public static string KeyFor(ScriptConfiguration c) => "scripts/" + (c?.ScriptPath ?? "").Replace('\\', '/');

        private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<DisclosedObject>>> _runtime = new(LoadRuntime);

        /// <summary>The objects L8-E1 measured <paramref name="relativePath"/> creating at run time (R5, critics A-07,
        /// C-13). NULL when the footprint has no entry for it, or the entry carries no measured runtimeObjects list (the
        /// dialog then says the run-time objects were not measured: fail safe). An empty list = measured, none.</summary>
        public static IReadOnlyList<DisclosedObject>? RuntimeObjects(string relativePath) =>
            _runtime.Value.TryGetValue(Normalise(relativePath), out var list) ? list : null;

        private static readonly Lazy<IReadOnlySet<string>> _notMeasured = new(LoadNotMeasured);

        /// <summary>True when the footprint's runtimeObjects for <paramref name="relativePath"/> were READ from the script, not
        /// measured on a server: the entry has a runtimeObjects list and its measuredAt is absent or null (lane
        /// bundle-client-reported-sqltriage-bugs). The dialog then says so beside each such object.</summary>
        public static bool RuntimeObjectsNotMeasured(string relativePath) => _notMeasured.Value.Contains(Normalise(relativePath));

        /// <summary>The keys whose runtimeObjects list has no measuredAt. Internal for RawDiagnosticsDisclosureTests.</summary>
        internal static IReadOnlySet<string> LoadNotMeasured()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var stream = typeof(RawDiagnosticsFootprint).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null) return set;
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("files", out var files)) return set;
            foreach (var f in files.EnumerateObject())
                if (f.Value.TryGetProperty("runtimeObjects", out var ros) && ros.ValueKind == JsonValueKind.Array
                    && (!f.Value.TryGetProperty("measuredAt", out var at) || at.ValueKind != JsonValueKind.String))
                    set.Add(Normalise(f.Name));
            return set;
        }

        /// <summary>Reads every entry's runtimeObjects from the embedded resource. An entry with an object it cannot read
        /// (missing name, unknown kind) is treated as NOT measured. Internal for RawDiagnosticsFootprintTests.</summary>
        internal static IReadOnlyDictionary<string, IReadOnlyList<DisclosedObject>> LoadRuntime()
        {
            var d = new Dictionary<string, IReadOnlyList<DisclosedObject>>(StringComparer.OrdinalIgnoreCase);
            using var stream = typeof(RawDiagnosticsFootprint).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null) return d;
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("files", out var files)) return d;
            foreach (var f in files.EnumerateObject())
            {
                if (!f.Value.TryGetProperty("runtimeObjects", out var ros) || ros.ValueKind != JsonValueKind.Array) continue;
                var list = new List<DisclosedObject>();
                var ok = true;
                foreach (var o in ros.EnumerateArray())
                {
                    string? S(string p) => o.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    var name = S("name");
                    // Gate GT-07 (fix-1): a numeric kind ("7") parses but names nothing; only a defined name is read.
                    if (string.IsNullOrWhiteSpace(name) || !Enum.TryParse<DisclosedKind>(S("kind"), true, out var kind)
                        || !Enum.IsDefined(kind) || int.TryParse(S("kind"), out _)) { ok = false; break; }
                    list.Add(new DisclosedObject(S("schema") ?? "dbo", name, kind) { Database = S("database") ?? "master" });
                }
                if (ok) d[Normalise(f.Name)] = list;
            }
            return d;
        }

        /// <summary>Reads the embedded resource. Internal for RawDiagnosticsFootprintTests.Footprint_is_read_from_the_assembly.</summary>
        internal static IReadOnlyDictionary<string, string> Load()
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var stream = typeof(RawDiagnosticsFootprint).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null) return d;
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("files", out var files)) return d;
            foreach (var f in files.EnumerateObject())
                if (f.Value.TryGetProperty("sha256", out var sha) && sha.GetString() is { } s)
                    d[Normalise(f.Name)] = s;
            return d;
        }
    }
}
