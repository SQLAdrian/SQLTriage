/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

#pragma warning disable CA1416 // Windows-only API: shell links exist only on Windows
namespace SQLTriage.Data.Services
{
    /// <summary>One folder to scan for <c>*.lnk</c> files.</summary>
    /// <param name="Path">The folder. A folder that does not exist is skipped.</param>
    /// <param name="Recursive">Scan subfolders too (the Start menu keeps shortcuts in subfolders).</param>
    /// <param name="AllUsers">An all-users folder: an access-denied write there needs an administrator.</param>
    public sealed record ShortcutRoot(string Path, bool Recursive, bool AllUsers);

    /// <summary>A shortcut the rewriter could not write, and why. Never thrown, never retried elevated.</summary>
    public sealed record ShortcutIconFailure(string Path, string Reason, bool NeedsAdministrator);

    // BM:ShortcutIconReport.Class — what one shortcut icon pass did
    /// <summary>What one pass of <see cref="ShortcutIconRewriter"/> did, shortcut by shortcut.</summary>
    public sealed class ShortcutIconReport
    {
        public List<string> Changed { get; } = new();
        public List<string> AlreadyCorrect { get; } = new();
        /// <summary>Shortcuts to this exe whose icon is the user's own: never touched (I2).</summary>
        public List<string> SkippedNotOurs { get; } = new();
        public List<ShortcutIconFailure> Failed { get; } = new();

        /// <summary>Set when no scan ran at all (a browser-hosted circuit, or no exe path).</summary>
        public string? NotApplicableReason { get; init; }

        public static ShortcutIconReport NotApplicable(string reason) => new() { NotApplicableReason = reason };

        /// <summary>One short, plain line for Settings and the log.</summary>
        public string Summary()
        {
            if (NotApplicableReason != null) return NotApplicableReason;

            var parts = new List<string>();
            if (Changed.Count > 0) parts.Add("Updated " + Count(Changed.Count, "shortcut") + ".");
            else if (AlreadyCorrect.Count > 0) parts.Add("Your shortcuts already match.");

            var admin = Failed.Count(f => f.NeedsAdministrator);
            if (admin > 0)
                parts.Add(Count(admin, "all-users shortcut") + (admin == 1 ? " needs" : " need") + " an administrator.");
            var other = Failed.Count - admin;
            if (other > 0) parts.Add(Count(other, "shortcut") + " could not be updated.");
            if (SkippedNotOurs.Count > 0)
                parts.Add("Left " + Count(SkippedNotOurs.Count, "shortcut") + " with a custom icon alone.");

            return parts.Count == 0 ? "No shortcuts point at this copy of SQLTriage." : string.Join(" ", parts);
        }

        private static string Count(int n, string noun) => n + " " + noun + (n == 1 ? "" : "s");
    }

    // BM:ShortcutIconRewriter.Class — rewrites the icon of shortcuts that point at this exe
    /// <summary>
    /// Points the icon of this app's own shortcuts at the chosen logo mark.
    ///
    /// <para><b>Invariant I2 (lane alt-logo-swap): it can only change an icon it owns.</b> It touches
    /// only existing <c>*.lnk</c> files whose target, after
    /// <c>Environment.ExpandEnvironmentVariables</c> then <c>Path.GetFullPath</c>, is the running
    /// exe (OrdinalIgnoreCase). It changes ONLY the icon location, and ONLY when the current
    /// location is one it owns: empty, the exe itself, or a path under the owned folder
    /// (<c>AppLogoCatalog.OwnedIconFolder</c>). Any other location is the user's own custom icon and
    /// is reported as skipped-not-ours. It never creates, deletes, moves, renames or retargets a
    /// shortcut, and never touches arguments or the working directory. A file it cannot write is
    /// REPORTED in <see cref="ShortcutIconReport.Failed"/>, never thrown and never retried
    /// elevated. <c>ShortcutIconRewriterTests</c> pins every clause, and its specimen control
    /// proves the "other shortcut is byte-identical" check can fail.</para>
    ///
    /// <para><b>Invariant I6: "already standard" is an EMPTY location (index 0) or the exe
    /// (index 0).</b> The installer's shortcuts set no icon, so for a user who never chose a mark
    /// the startup pass writes nothing.</para>
    /// </summary>
    public sealed class ShortcutIconRewriter
    {
        private readonly Func<string?, string, bool> _targetMatches;
        private readonly Action _notifyShell;

        /// <summary>The production rewriter: the real target match and one shell refresh after any change.</summary>
        public ShortcutIconRewriter() : this(null, null) { }

        /// <summary>
        /// Test seam. <paramref name="targetMatches"/> replaces the target match (the specimen
        /// control hands it one that ignores the target); <paramref name="notifyShell"/> replaces
        /// the <c>SHChangeNotify</c> call so a test can count it without refreshing the desktop.
        /// </summary>
        internal ShortcutIconRewriter(Func<string?, string, bool>? targetMatches, Action? notifyShell)
        {
            _targetMatches = targetMatches ?? TargetIsExe;
            _notifyShell = notifyShell ?? NotifyShellOfIconChange;
        }

        /// <summary>
        /// Sets the icon of every owned shortcut to this exe under <paramref name="roots"/>.
        /// </summary>
        /// <param name="exePath">The running exe. Only shortcuts that target it are considered.</param>
        /// <param name="iconPath">The chosen mark's <c>.ico</c>, index 0; null means standard: (exe, 0).</param>
        /// <param name="ownedIconFolder">Icons under this folder were written by this app and may be replaced.</param>
        /// <param name="roots">The folders to scan.</param>
        public ShortcutIconReport Rewrite(string exePath, string? iconPath, string ownedIconFolder, IEnumerable<ShortcutRoot> roots)
        {
            var report = new ShortcutIconReport();
            var exe = Normalise(exePath);
            if (exe == null) return ShortcutIconReport.NotApplicable("The app's own path is unknown, so no shortcut was changed.");

            var wantPath = iconPath == null ? exe : Normalise(iconPath);
            if (wantPath == null) return ShortcutIconReport.NotApplicable("The chosen logo has no usable icon file, so no shortcut was changed.");

            var ownedPrefix = Normalise(ownedIconFolder);
            if (ownedPrefix != null && !ownedPrefix.EndsWith(System.IO.Path.DirectorySeparatorChar))
                ownedPrefix += System.IO.Path.DirectorySeparatorChar;

            foreach (var root in roots)
            {
                foreach (var lnk in EnumerateShortcuts(root))
                    RewriteOne(lnk, root, exe, wantPath, iconPath == null, ownedPrefix, report);
            }

            if (report.Changed.Count > 0)
            {
                try { _notifyShell(); }
                catch (Exception ex) { Serilog.Log.Debug(ex, "[ShortcutIcons] SHChangeNotify failed"); }
            }
            return report;
        }

        private void RewriteOne(string lnk, ShortcutRoot root, string exe, string wantPath, bool wantStandard,
                                string? ownedPrefix, ShortcutIconReport report)
        {
            ShellLinkInfo info;
            try
            {
                info = ShellLinkInterop.Read(lnk);
            }
            catch (Exception ex)
            {
                // Unreadable means we cannot tell whether it is ours, so it is left alone and not
                // counted: it may be another app's shortcut, and "could not be updated" would be false.
                Serilog.Log.Debug(ex, "[ShortcutIcons] Could not read {Shortcut}; left alone", lnk);
                return;
            }

            if (!_targetMatches(info.Target, exe)) return;   // another app's shortcut: not even reported

            var current = Normalise(info.IconPath);
            var currentIsEmpty = string.IsNullOrWhiteSpace(info.IconPath);
            var currentIsExe = current != null && string.Equals(current, exe, StringComparison.OrdinalIgnoreCase);
            var currentIsOurs = currentIsEmpty || currentIsExe
                || (current != null && ownedPrefix != null && current.StartsWith(ownedPrefix, StringComparison.OrdinalIgnoreCase));

            if (!currentIsOurs)
            {
                report.SkippedNotOurs.Add(lnk);
                return;
            }

            var alreadyCorrect = wantStandard
                ? info.IconIndex == 0 && (currentIsEmpty || currentIsExe)
                : info.IconIndex == 0 && current != null && string.Equals(current, wantPath, StringComparison.OrdinalIgnoreCase);
            if (alreadyCorrect)
            {
                report.AlreadyCorrect.Add(lnk);
                return;
            }

            try
            {
                if ((File.GetAttributes(lnk) & FileAttributes.ReadOnly) != 0)
                {
                    report.Failed.Add(new ShortcutIconFailure(lnk, "the shortcut file is read-only", false));
                    return;
                }
                ShellLinkInterop.SetIconLocation(lnk, wantPath, 0);
                report.Changed.Add(lnk);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException
                                       || (ex is COMException com && com.HResult == unchecked((int)0x80070005)))
            {
                report.Failed.Add(new ShortcutIconFailure(lnk,
                    root.AllUsers ? "an all-users shortcut, which needs an administrator" : "access denied: " + SafeErrorText.ForSharedStore(ex, null),
                    root.AllUsers));
            }
            catch (Exception ex)
            {
                report.Failed.Add(new ShortcutIconFailure(lnk, "could not be written: " + SafeErrorText.ForSharedStore(ex, null), false));
            }
        }

        private static IEnumerable<string> EnumerateShortcuts(ShortcutRoot root)
        {
            if (string.IsNullOrWhiteSpace(root.Path) || !Directory.Exists(root.Path)) return Array.Empty<string>();
            try
            {
                return Directory.EnumerateFiles(root.Path, "*.lnk", new EnumerationOptions
                {
                    RecurseSubdirectories = root.Recursive,
                    IgnoreInaccessible = true,
                    MatchType = MatchType.Simple,
                    MatchCasing = MatchCasing.CaseInsensitive,
                }).ToList();
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "[ShortcutIcons] Could not scan {Root}", root.Path);
                return Array.Empty<string>();
            }
        }

        /// <summary>The real target match: the shortcut's target, expanded and made full, is the exe.</summary>
        internal static bool TargetIsExe(string? target, string normalisedExe)
        {
            var t = Normalise(target);
            return t != null && string.Equals(t, normalisedExe, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary><c>Environment.ExpandEnvironmentVariables</c> then <c>Path.GetFullPath</c>; null when blank or unparseable.</summary>
        internal static string? Normalise(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
                return System.IO.Path.GetFullPath(expanded);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private const int SHCNE_ASSOCCHANGED = 0x08000000;
        private const uint SHCNF_IDLIST = 0x0000;

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        /// <summary>Tells Explorer icons changed, so the Start menu, desktop and taskbar redraw them.</summary>
        private static void NotifyShellOfIconChange() => SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>What a shortcut says, as read through <c>IShellLinkW</c>.</summary>
    internal sealed record ShellLinkInfo(string? Target, string? Arguments, string? WorkingDirectory, string? IconPath, int IconIndex);

    /// <summary>
    /// Raw COM interop over the shell's <c>ShellLink</c> object (<c>IShellLinkW</c> +
    /// <c>IPersistFile</c>). The only shell-link code in the app; the tests make their fixtures with
    /// <see cref="Create"/> so the files under test are real shortcuts.
    /// </summary>
    internal static class ShellLinkInterop
    {
        private const int MaxPath = 1024;
        private const uint SLGP_RAWPATH = 0x4;
        private const int STGM_READ = 0x0;

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLinkCoClass { }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        /// <summary>Reads a shortcut without writing it.</summary>
        internal static ShellLinkInfo Read(string lnkPath)
        {
            var link = (IShellLinkW)new ShellLinkCoClass();
            try
            {
                ((IPersistFile)link).Load(lnkPath, STGM_READ);
                var target = new StringBuilder(MaxPath);
                link.GetPath(target, target.Capacity, IntPtr.Zero, SLGP_RAWPATH);
                var args = new StringBuilder(MaxPath);
                link.GetArguments(args, args.Capacity);
                var dir = new StringBuilder(MaxPath);
                link.GetWorkingDirectory(dir, dir.Capacity);
                var icon = new StringBuilder(MaxPath);
                link.GetIconLocation(icon, icon.Capacity, out var index);
                return new ShellLinkInfo(target.ToString(), args.ToString(), dir.ToString(), icon.ToString(), index);
            }
            finally
            {
                Marshal.FinalReleaseComObject(link);
            }
        }

        /// <summary>Changes ONLY the icon location of an existing shortcut and saves it in place.</summary>
        internal static void SetIconLocation(string lnkPath, string iconPath, int iconIndex)
        {
            var link = (IShellLinkW)new ShellLinkCoClass();
            try
            {
                var file = (IPersistFile)link;
                file.Load(lnkPath, STGM_READ);
                link.SetIconLocation(iconPath, iconIndex);
                file.Save(lnkPath, true);
            }
            finally
            {
                Marshal.FinalReleaseComObject(link);
            }
        }

        /// <summary>Creates a shortcut. Test fixtures only: the app itself never creates one (I2).</summary>
        internal static void Create(string lnkPath, string target, string? arguments, string? workingDirectory,
                                    string? iconPath, int iconIndex)
        {
            var link = (IShellLinkW)new ShellLinkCoClass();
            try
            {
                link.SetPath(target);
                if (!string.IsNullOrEmpty(arguments)) link.SetArguments(arguments);
                if (!string.IsNullOrEmpty(workingDirectory)) link.SetWorkingDirectory(workingDirectory);
                if (!string.IsNullOrEmpty(iconPath)) link.SetIconLocation(iconPath, iconIndex);
                ((IPersistFile)link).Save(lnkPath, true);
            }
            finally
            {
                Marshal.FinalReleaseComObject(link);
            }
        }
    }
}
