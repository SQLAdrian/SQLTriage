/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace SQLTriage.Data.Services
{
    // BM:ShortcutIconService.Class — applies the chosen app logo to this exe's shortcuts
    /// <summary>
    /// Applies the current app logo (<see cref="AppLogoCatalog"/> plus
    /// <c>UserSettingsService.GetAppLogoId</c>) to the Start menu, desktop and pinned-taskbar
    /// shortcuts that point at THIS exe, through <see cref="ShortcutIconRewriter"/>.
    ///
    /// <para><b>Registered in <c>AddSharedServices</c></b>, the one method all three containers
    /// call, because Settings renders in all three. <b>Invariant I4:</b> in a browser-hosted
    /// container (the headless host, or the desktop's in-process Server mode, which shares the
    /// desktop's UserSettingsService) it returns not-applicable WITHOUT scanning, so a remote
    /// caller can never change the desktop's shortcuts. The mode comes from
    /// <see cref="HostEnvironmentInfo.IsBrowserHosted"/>, never from probing for a window.</para>
    ///
    /// <para>⚠ Never forward it from the WPF container with <c>ServerModeService</c>'s
    /// <c>TryAdd</c>: the forwarded instance would carry the DESKTOP's HostEnvironmentInfo into the
    /// container that serves browsers, and a remote caller could then rewrite the desktop's shortcuts.</para>
    ///
    /// <para>Stateless: it holds no report and no selection, so sharing it across circuits shares nothing.</para>
    /// </summary>
    public sealed class ShortcutIconService
    {
        private readonly HostEnvironmentInfo _host;
        private readonly UserSettingsService _settings;

        public ShortcutIconService(HostEnvironmentInfo host, UserSettingsService settings)
        {
            _host = host;
            _settings = settings;
        }

        /// <summary>Re-applies the current mark to this exe's shortcuts. Desktop only; see the class notes.</summary>
        public ShortcutIconReport ApplyCurrent()
        {
            if (_host.IsBrowserHosted)
                return ShortcutIconReport.NotApplicable("Shortcuts change only from the SQLTriage desktop app.");

            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe))
                return ShortcutIconReport.NotApplicable("The app's own path is unknown, so no shortcut was changed.");

            var webRoot = AppLogoCatalog.WebRoot;
            var entry = AppLogoCatalog.ResolveUsable(_settings.GetAppLogoId(), webRoot);
            return new ShortcutIconRewriter().Rewrite(
                exe,
                AppLogoCatalog.IconFullPath(entry, webRoot),
                AppLogoCatalog.OwnedIconFolder(webRoot),
                DefaultRoots());
        }

        /// <summary><see cref="ApplyCurrent"/> off the calling thread (it reads and writes shortcut files).</summary>
        public Task<ShortcutIconReport> ApplyCurrentAsync() => Task.Run(ApplyCurrent);

        /// <summary>
        /// Where this user's shortcuts live. Built with <c>Environment.GetFolderPath</c>, never hand
        /// joined, because a Desktop can be redirected (to OneDrive, for one). The Start menu roots
        /// are recursive. The two all-users roots are expected to refuse an unelevated write, and are
        /// reported as needing an administrator.
        /// </summary>
        internal static IReadOnlyList<ShortcutRoot> DefaultRoots()
        {
            var roots = new List<ShortcutRoot>
            {
                new(Environment.GetFolderPath(Environment.SpecialFolder.Programs), true, false),
                new(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), false, false),
                new(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), true, true),
                new(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), false, true),
            };
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrEmpty(appData))
                roots.Add(new(Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"),
                              false, false));
            return roots;
        }
    }
}
