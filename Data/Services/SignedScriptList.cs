/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// THE one parser of a signed script manifest (<c>scripts-manifest.json</c>; U8 C13.7a/C13.7b; lane
    /// service-first-u8-stage2b ruling R8, critic C-12). Community, so <see cref="ScriptHashSource"/> can recognise a
    /// script a signed update wrote in every build; the private <c>ScriptUpdateManifest.Parse</c> calls
    /// <see cref="ParseFull"/>, so there is no second parser.
    ///
    /// <para><b>A safety check (rule 6 surface):</b> it says no to anything it does not fully understand. Null for: no
    /// bytes; a UTF-8 BOM; JSON that does not parse; a root that is not an object; a schema other than
    /// <see cref="SchemaV1"/>; a missing or non-string release; a generatedUtc that is not an ISO-8601 UTC time ending
    /// in Z; a missing or non-array files; any entry that is not an object, whose name is not a bare <c>*.sql</c> file
    /// name, whose sha256 is not exactly 64 lower-case hex digits, or whose bytes is not a non-negative integer; and
    /// any duplicate name (OrdinalIgnoreCase). Never throws. Its decision table is
    /// <c>ScriptUpdateSignedManifestTests.Parse_decision_table</c> (private builds, through ScriptUpdateManifest.Parse)
    /// and <c>ScriptHashSourceTests</c> (community).</para>
    /// </summary>
    internal static class SignedScriptList
    {
        internal const string SchemaV1 = "sqltriage-script-manifest/1";
        internal const string FileName = "scripts-manifest.json";
        internal const string SignatureFileName = "scripts-manifest.json.sig";

        internal sealed record Entry(string Name, string Sha256, long Bytes);

        internal sealed record Parsed(string Release, DateTime GeneratedUtc, IReadOnlyList<Entry> Files);

        /// <summary>The listed files, name to sha256 (OrdinalIgnoreCase), or null when the manifest is refused.</summary>
        internal static IReadOnlyDictionary<string, string>? Parse(byte[]? utf8) =>
            ParseFull(utf8) is { } p ? p.Files.ToDictionary(f => f.Name, f => f.Sha256, StringComparer.OrdinalIgnoreCase) : null;

        /// <summary>The whole manifest, or null (the rules in the class summary).</summary>
        internal static Parsed? ParseFull(byte[]? utf8)
        {
            if (utf8 == null || utf8.Length == 0) return null;
            if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF) return null;

            try
            {
                using var doc = JsonDocument.Parse(utf8);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;

                if (!root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.String
                    || !string.Equals(schema.GetString(), SchemaV1, StringComparison.Ordinal))
                    return null;

                if (!root.TryGetProperty("release", out var release) || release.ValueKind != JsonValueKind.String)
                    return null;

                if (!root.TryGetProperty("generatedUtc", out var generated) || generated.ValueKind != JsonValueKind.String)
                    return null;
                var generatedText = generated.GetString() ?? "";
                if (!generatedText.EndsWith("Z", StringComparison.Ordinal)
                    || !DateTime.TryParse(generatedText, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var generatedUtc))
                    return null;
                generatedUtc = DateTime.SpecifyKind(generatedUtc, DateTimeKind.Utc);

                if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                    return null;

                var list = new List<Entry>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in files.EnumerateArray())
                {
                    if (f.ValueKind != JsonValueKind.Object) return null;
                    if (!f.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String) return null;
                    if (!f.TryGetProperty("sha256", out var h) || h.ValueKind != JsonValueKind.String) return null;
                    if (!f.TryGetProperty("bytes", out var b) || b.ValueKind != JsonValueKind.Number
                        || !b.TryGetInt64(out var bytes) || bytes < 0)
                        return null;

                    var name = n.GetString() ?? "";
                    var sha = h.GetString() ?? "";
                    if (!IsBareSqlFileName(name) || !IsLowerHex64(sha)) return null;
                    if (!seen.Add(name)) return null;
                    list.Add(new Entry(name, sha, bytes));
                }

                return new Parsed(release.GetString() ?? "", generatedUtc, list);
            }
            catch (Exception)
            {
                // Fail closed: anything the reader cannot fully understand is not a manifest.
                return null;
            }
        }

        /// <summary>A bare file name that ends in .sql: no folder part, no invalid file-name character.</summary>
        internal static bool IsBareSqlFileName(string name) =>
            name.Length > ".sql".Length
            && name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal)
            && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && name.Trim() == name
            && !name.EndsWith(".", StringComparison.Ordinal);

        internal static bool IsLowerHex64(string s) =>
            s.Length == 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }
}
