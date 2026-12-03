/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SQLTriage.Data.Services
{
    // BM:AppLogoEntry.Class — one app logo mark the operator can pick
    /// <summary>
    /// One mark in Settings, General tab, App logo. Every path is WEB-RELATIVE (forward slashes,
    /// relative to the web root); <see cref="AppLogoCatalog.PhysicalPath"/> turns one into a file.
    /// </summary>
    /// <param name="Id">Stable id, stored as <c>AppLogoId</c> in user-settings.json.</param>
    /// <param name="DisplayName">The name Settings shows.</param>
    /// <param name="ImagePath">In-app image: nav bar, status bar, print header, the Settings picker.</param>
    /// <param name="FaviconPath">Favicon for the browser-hosted page (<c>Components/ServerApp.razor</c>).</param>
    /// <param name="IconPath">
    /// Window, tray and shortcut <c>.ico</c>. Null for <c>standard</c>, by design: its window icon is
    /// the WPF resource <see cref="AppLogoCatalog.StandardWindowIconUri"/> and its tray and shortcut
    /// icon is the exe's own icon, index 0. <c>SQLTriage.ico</c> does not ship, so there is no file.
    /// </param>
    public sealed record AppLogoEntry(string Id, string DisplayName, string ImagePath, string FaviconPath, string? IconPath)
    {
        /// <summary>True for the one entry with no <c>.ico</c> file: the exe's own mark.</summary>
        public bool IsStandard => IconPath is null;
    }

    // BM:AppLogoCatalog.Class — the one source of truth for the app logo
    /// <summary>
    /// THE ONE LIST of app logo marks, and the only code that names a logo file.
    ///
    /// <para><b>Invariant (lane alt-logo-swap, I1).</b> Every surface that shows the mark (the three
    /// Razor brand sites through <c>Components/Shared/AppLogoMark.razor</c>, the server-mode favicon,
    /// the WPF window and tray in <c>MainWindow.xaml.cs</c>, and the shortcut rewrite in
    /// <see cref="ShortcutIconService"/>) reads it from HERE plus the one setting
    /// <c>UserSettingsService.GetAppLogoId</c>. Add a mark by adding an entry and its three files
    /// under <c>wwwroot/images/logos/</c>; <c>AppLogoCatalogTests</c> checks the files exist and
    /// decode, and <c>InstallerCompileLiveTests</c> stubs and packages them by enumerating this list.</para>
    ///
    /// <para><b>Invariant I3.</b> An unknown id, or a non-standard entry with a file missing on disk,
    /// shows <c>standard</c> and logs ONE warning (per id or file, per process). Never a broken image.</para>
    /// </summary>
    public static class AppLogoCatalog
    {
        /// <summary>The default mark: today's S-mark.</summary>
        public const string StandardId = "standard";

        /// <summary>The standard window icon: the WPF resource <c>MainWindow.xaml</c> names as <c>/SQLTriage.png</c>.</summary>
        public const string StandardWindowIconUri = "pack://application:,,,/SQLTriage.png";

        /// <summary>The web-relative folder every non-standard mark lives in.</summary>
        private const string LogoFolder = "images/logos";

        /// <summary>All five marks, <c>standard</c> first.</summary>
        public static IReadOnlyList<AppLogoEntry> All { get; } = new[]
        {
            new AppLogoEntry(StandardId, "Standard", "images/sqltriage-mark.png", "favicon.ico", null),
            Mark("eli5", "ELI5 chalk"),
            Mark("d20", "Natural 20"),
            Mark("crest", "Crest"),
            Mark("sigil", "Arcane sigil"),
        };

        private static AppLogoEntry Mark(string id, string displayName) => new(
            id,
            displayName,
            LogoFolder + "/" + id + "-128.png",
            LogoFolder + "/" + id + "-favicon.ico",
            LogoFolder + "/" + id + ".ico");

        /// <summary>The <c>standard</c> entry.</summary>
        public static AppLogoEntry Standard => All[0];

        /// <summary>The entry for <paramref name="id"/>; <c>standard</c> for null, empty or unknown. Pure: logs nothing.</summary>
        public static AppLogoEntry Resolve(string? id)
        {
            if (string.IsNullOrWhiteSpace(id)) return Standard;
            var trimmed = id.Trim();
            return All.FirstOrDefault(e => string.Equals(e.Id, trimmed, StringComparison.OrdinalIgnoreCase)) ?? Standard;
        }

        /// <summary>
        /// The id to use for a STORED value: its catalogue id, or <c>standard</c> with one logged
        /// warning when the value is not blank and names no mark (a hand edit, or a newer build's id).
        /// </summary>
        public static string Normalise(string? storedId)
        {
            var entry = Resolve(storedId);
            if (entry.IsStandard && !string.IsNullOrWhiteSpace(storedId)
                && !string.Equals(storedId.Trim(), StandardId, StringComparison.OrdinalIgnoreCase))
            {
                WarnOnce("unknown:" + storedId,
                    "[AppLogo] The settings file names app logo '{Id}', which this build does not know. Showing the standard mark.",
                    storedId);
            }
            return entry.Id;
        }

        /// <summary>The web-relative files a mark needs: image, favicon and, for a non-standard mark, its <c>.ico</c>.</summary>
        public static IReadOnlyList<string> WebRelativeFiles(AppLogoEntry entry) =>
            entry.IconPath is null
                ? new[] { entry.ImagePath, entry.FaviconPath }
                : new[] { entry.ImagePath, entry.FaviconPath, entry.IconPath };

        /// <summary>A web-relative path as a file under <paramref name="webRoot"/>.</summary>
        public static string PhysicalPath(string webRoot, string webRelative) =>
            Path.Combine(webRoot, webRelative.Replace('/', Path.DirectorySeparatorChar));

        /// <summary>The full path of an entry's <c>.ico</c>; null for <c>standard</c>.</summary>
        public static string? IconFullPath(AppLogoEntry entry, string webRoot) =>
            entry.IconPath is null ? null : PhysicalPath(webRoot, entry.IconPath);

        /// <summary>
        /// The folder whose icons the shortcut rewriter may replace (I2): an icon location under it
        /// was written by this app. On an installed box this is <c>&lt;app&gt;\wwwroot\images\logos</c>.
        /// </summary>
        public static string OwnedIconFolder(string webRoot) => PhysicalPath(webRoot, LogoFolder);

        /// <summary>
        /// The web root this process serves: <c>&lt;app&gt;\wwwroot</c> when it exists (every
        /// published or installed build, P1), else the static-web-assets content root a dev build
        /// serves from. Same resolution the Kestrel hosts use (<see cref="WindowsServiceHost.ResolveWebRoot"/>).
        /// </summary>
        public static string WebRoot => _webRoot.Value;
        private static readonly Lazy<string> _webRoot = new(WindowsServiceHost.ResolveWebRoot);

        /// <summary>True when every file the entry needs exists under <paramref name="webRoot"/>. Logs nothing.</summary>
        public static bool IsAvailable(AppLogoEntry entry, string webRoot) =>
            entry.IsStandard || WebRelativeFiles(entry).All(r => File.Exists(PhysicalPath(webRoot, r)));

        /// <summary>
        /// The entry a surface should SHOW for <paramref name="id"/> (I3): unknown means
        /// <c>standard</c>, and a non-standard entry with a file missing means <c>standard</c> plus
        /// one logged warning. <paramref name="webRoot"/> defaults to <see cref="WebRoot"/>.
        /// </summary>
        public static AppLogoEntry ResolveUsable(string? id, string? webRoot = null)
        {
            var entry = Resolve(Normalise(id));
            if (entry.IsStandard) return entry;

            var root = webRoot ?? WebRoot;
            foreach (var relative in WebRelativeFiles(entry))
            {
                var path = PhysicalPath(root, relative);
                if (File.Exists(path)) continue;
                WarnOnce("missing:" + path,
                    "[AppLogo] App logo '{Id}' is missing {Path}. Showing the standard mark.", entry.Id, path);
                return Standard;
            }
            return entry;
        }

        private static readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.OrdinalIgnoreCase);

        private static void WarnOnce(string key, string template, params object?[] values)
        {
            if (_warned.TryAdd(key, 0)) Serilog.Log.Warning(template, values);
        }
    }
}
