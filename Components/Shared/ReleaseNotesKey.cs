/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace SQLTriage.Components.Shared
{
    /// <summary>One earlier What's new section: the version it shipped in and its items.</summary>
    internal sealed record ReleaseNotesSection(string Version, IReadOnlyList<string> Items);

    /// <summary>
    /// What the What's new window shows, read from config/version.json: <c>whatsnew</c> is the current version's items
    /// (the open section) and <c>whatsnewEarlier</c> is <c>[{ "version": "0.99.5", "items": [...] }, ...]</c>, newest
    /// first, each shown collapsed. ONE parse for the window (ReleaseNotesModal) and for the key that decides when it
    /// opens (<see cref="ReleaseNotesKey"/>), so the key changes exactly when the shown text changes.
    /// Shapes (lane bundle-whats-new-kit, brief rows S6-S9, S18, S19): a missing or unparsable file, or a root that is
    /// not an object, is <see cref="None"/>; an item that is not a JSON string is skipped; a whatsnewEarlier that is not an
    /// array is treated as absent; an earlier entry that is not an object, has no version, or has no item is skipped.
    /// Pinned by ReleaseNotesKeyTests and ReleaseNotesModalRenderTests; the shipped file by ReleaseNotesHeadlineTests and
    /// WhatsNewChangelogTieTests.
    /// </summary>
    internal sealed class ReleaseNotesContent
    {
        public static readonly ReleaseNotesContent None =
            new("", "", Array.Empty<string>(), Array.Empty<ReleaseNotesSection>());

        private ReleaseNotesContent(string version, string buildDate, IReadOnlyList<string> current,
            IReadOnlyList<ReleaseNotesSection> earlier)
        {
            Version = version;
            BuildDate = buildDate;
            Current = current;
            Earlier = earlier;
        }

        public string Version { get; }
        public string BuildDate { get; }

        /// <summary>The open section: the current version's items.</summary>
        public IReadOnlyList<string> Current { get; }

        /// <summary>The collapsed sections, in file order. Each has a version and at least one item.</summary>
        public IReadOnlyList<ReleaseNotesSection> Earlier { get; }

        /// <summary>Whether the window has anything to show: any section with an item (row S9).</summary>
        public bool HasAny => Current.Count > 0 || Earlier.Count > 0;

        /// <summary>Every item, the open section first and then each earlier section, in file order.</summary>
        public IEnumerable<string> AllItems => Current.Concat(Earlier.SelectMany(s => s.Items));

        public static ReleaseNotesContent Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return None;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return None;

                var earlier = new List<ReleaseNotesSection>();
                if (root.TryGetProperty("whatsnewEarlier", out var sections) && sections.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in sections.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.Object) continue;
                        var version = StringOf(entry, "version");
                        var items = StringsOf(entry, "items");
                        if (version.Length == 0 || items.Count == 0) continue;
                        earlier.Add(new ReleaseNotesSection(version, items));
                    }
                }

                return new ReleaseNotesContent(StringOf(root, "version"), StringOf(root, "buildDate"),
                    StringsOf(root, "whatsnew"), earlier);
            }
            catch (JsonException)
            {
                return None;
            }
        }

        private static string StringOf(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

        private static List<string> StringsOf(JsonElement obj, string name)
        {
            var list = new List<string>();
            if (obj.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array)
                foreach (var item in array.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
                        list.Add(text);
            return list;
        }
    }

    /// <summary>
    /// The key that decides whether the What's new window opens: <c>version + "#" + the first 12 hex characters of the
    /// SHA-256 of every item</c> (<see cref="ReleaseNotesContent.AllItems"/>, joined by "\n", UTF-8). MainLayout opens the
    /// window when the stored LastSeenVersion differs from <see cref="Current"/>, and stores <see cref="Current"/> when it
    /// closes. INVARIANT: all three MainLayout sites (OnInitializedAsync, OnOnboardingComplete, OnReleaseNotesClosed) call
    /// <see cref="Current"/> and nothing else, so the key stored and the key compared can never differ (a difference
    /// would open the window on every launch). Ruled 2026-11-10 (lane bundle-whats-new-kit, M3): a content key opens the
    /// window exactly when the text changes, so a new client kit with new items opens it once even when the version did
    /// not move, while a CI build or a re-cut with the same text does not. An install that stored the old form ("0.99.5")
    /// never matches a key, so it sees the window once. A version.json with no version gives "" and no window.
    /// Pinned by ReleaseNotesKeyTests and ReleaseNotesTriggerTests.
    /// </summary>
    internal static class ReleaseNotesKey
    {
        // TEST SEAM. Null everywhere except inside a test that called InstalledJsonForThisAsyncFlow. An AsyncLocal, not a
        // static, so a test that supplies its own version.json changes only its own flow, never a test running beside it
        // (several licensing tests write the test host's own config/version.json). No product code sets it.
        private static readonly AsyncLocal<JsonHolder?> JsonForThisFlow = new();

        private sealed record JsonHolder(string? Json);

        /// <summary>
        /// TEST SEAM. Makes <see cref="InstalledJson"/> return <paramref name="json"/> (null = no file) for the calling
        /// async flow only, until the result is disposed. Never called by product code.
        /// </summary>
        internal static IDisposable InstalledJsonForThisAsyncFlow(string? json)
        {
            var previous = JsonForThisFlow.Value;
            JsonForThisFlow.Value = new JsonHolder(json);
            return new Restore(previous);
        }

        private sealed class Restore : IDisposable
        {
            private readonly JsonHolder? _previous;
            public Restore(JsonHolder? previous) => _previous = previous;
            public void Dispose() => JsonForThisFlow.Value = _previous;
        }

        /// <summary>The installed config/version.json text, or null when it is missing or cannot be read.</summary>
        internal static string? InstalledJson()
        {
            if (JsonForThisFlow.Value is { } holder) return holder.Json;
            try
            {
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "version.json");
                if (!File.Exists(path))
                    path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config", "version.json");
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>The key of a version.json text. Pure. "" when the text has no version (or is missing or unparsable).</summary>
        internal static string From(string? json) => Of(ReleaseNotesContent.Parse(json));

        /// <summary>The key of parsed content. "" when it has no version.</summary>
        internal static string Of(ReleaseNotesContent content)
        {
            if (content.Version.Length == 0) return "";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", content.AllItems)));
            return content.Version + "#" + Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
        }

        /// <summary>The key of the installed version.json. Never throws.</summary>
        internal static string Current() => From(InstalledJson());
    }
}
