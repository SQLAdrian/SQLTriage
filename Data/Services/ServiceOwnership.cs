/* In the name of God, the Merciful, the Compassionate */
using System;
using System.IO;

namespace SQLTriage.Data.Services
{
    /// <summary>What the SCM says about the installed SQLTriage service. ImagePath is the raw BINARY_PATH_NAME.</summary>
    public sealed record ServiceSnapshot(bool Installed, bool Running, string? Account, string? ImagePath);

    /// <summary>Seam for the Service Management page's status read. Production uses <see cref="WindowsServiceSnapshotReader"/>;
    /// the page falls back to it when nothing is registered, so neither host needs a registration.</summary>
    public interface IServiceSnapshotReader
    {
        ServiceSnapshot Read();
    }

    public sealed class WindowsServiceSnapshotReader : IServiceSnapshotReader
    {
        public static readonly WindowsServiceSnapshotReader Instance = new();
        public ServiceSnapshot Read() => WindowsServiceHost.GetServiceSnapshot();
    }

    /// <summary>
    /// INVARIANT: every code path that can stop, start, restart, install over or uninstall the SQLTriage Windows
    /// service first proves the INSTALLED service's binary is THIS process's exe (<see cref="IsThisExe"/>), and refuses
    /// otherwise. It fails CLOSED: an unreadable or unparsable path is "not ours". The paths today are the
    /// Service Management page's handlers (one GuardOwned) and WindowsServiceHost.UninstallService (the CLI
    /// --service --uninstall, which the page's Uninstall also launches). Install over an existing service is refused by
    /// the SCM itself (CreateServiceW 1073). Born from U8 stage-3 gate finding G2-10: a lane copy's page offered
    /// Stop/Restart/Uninstall of the live service. Tests: ServiceOwnershipTests (both profiles) and
    /// ServiceManagementOwnershipRenderTests (full profile; the page is full-only).
    /// </summary>
    public static class ServiceOwnership
    {
        /// <summary>The exe part of a service ImagePath. The inverse of Win32ServiceInstaller.BuildBinaryPath
        /// (<c>"exe" --service</c>); an unquoted path is taken up to its first ".exe". Null when there is none.</summary>
        internal static string? ExtractExePath(string? imagePath)
        {
            if (string.IsNullOrWhiteSpace(imagePath)) return null;
            var s = imagePath.Trim();
            if (s.StartsWith('"'))
            {
                var close = s.IndexOf('"', 1);
                if (close <= 1) return null;
                return s.Substring(1, close - 1);
            }
            // The first ".exe" that ends the string or is followed by whitespace, so an unquoted
            // C:\a\x.exe2\y.exe is not cut at "x.exe" (gate G-1).
            for (var i = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); i > 0;
                 i = s.IndexOf(".exe", i + 4, StringComparison.OrdinalIgnoreCase))
            {
                var end = i + 4;
                if (end == s.Length || char.IsWhiteSpace(s[end])) return s.Substring(0, end);
            }
            return null;
        }

        /// <summary>True only when the installed ImagePath names exactly this exe (full paths, case-insensitive).</summary>
        internal static bool IsThisExe(string? imagePath, string? thisExePath)
        {
            var installed = ExtractExePath(imagePath);
            if (installed == null || string.IsNullOrWhiteSpace(thisExePath)) return false;
            try
            {
                return string.Equals(Path.GetFullPath(installed), Path.GetFullPath(thisExePath),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static string RefusalMessage(string? imagePath) =>
            $"This service runs from {ExtractExePath(imagePath) ?? "an unknown location"}; manage it from that install.";

        /// <summary>The value of the BINARY_PATH_NAME line of <c>sc qc</c> output, split on the FIRST colon only
        /// (the value itself holds the drive colon).</summary>
        internal static string? ParseBinaryPathFromScQc(string? scQcOutput)
        {
            if (string.IsNullOrEmpty(scQcOutput)) return null;
            foreach (var raw in scQcOutput.Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase)) continue;
                var colon = line.IndexOf(':');
                if (colon < 0) return null;
                var value = line.Substring(colon + 1).Trim();
                return value.Length == 0 ? null : value;
            }
            return null;
        }

        /// <summary>The one predicate every control path calls. With no image path the service may only be acted on
        /// when it is not installed at all (an install of THIS exe); installed but unreadable is refused.</summary>
        internal static bool MayControl(ServiceSnapshot snapshot, string? thisExePath) =>
            snapshot.ImagePath == null ? !snapshot.Installed : IsThisExe(snapshot.ImagePath, thisExePath);

        /// <summary>This process's exe, as the page and the CLI both use it.</summary>
        internal static string ThisExePath() =>
            System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName
            ?? Path.Combine(AppContext.BaseDirectory, "SQLTriage.exe");
    }
}
