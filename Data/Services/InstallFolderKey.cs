/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// The one derivation of a short, stable key for a FOLDER, used to name per-folder kernel objects
    /// (named mutexes, events). SHA-256 of <c>Path.GetFullPath(dir).ToLowerInvariant()</c> (UTF-8), first
    /// 8 bytes as upper-case hex: so two spellings of the same folder ("C:\X\", "c:\x") give one key, and
    /// two install folders never share one.
    ///
    /// <para>Two callers, deliberately one copy (lane desktop-service-folder-hang, 2026-10-09):
    /// <c>AuditLogService.TryCreateAppendMutex</c> (the audit-log append lock, keyed on the log folder) and
    /// <c>DesktopSingleInstance</c> (one desktop window per install folder, keyed on the exe folder). A
    /// second copy of the hash would let the two drift and key the same folder two ways. Pinned by
    /// <c>DesktopSingleInstanceTests</c> (the derivation) and <c>DesktopSingleInstanceIlCensusTests</c> (both callers
    /// call this, neither hashes a folder itself).</para>
    /// </summary>
    public static class InstallFolderKey
    {
        /// <summary>The 16-hex-char key for <paramref name="directory"/>, or <c>"default"</c> when the path
        /// cannot be normalised (the audit lock's historical fallback, kept so its mutex name is unchanged).</summary>
        public static string Of(string directory)
        {
            try
            {
                return Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(Path.GetFullPath(directory).ToLowerInvariant())), 0, 8);
            }
            catch
            {
                return "default";
            }
        }
    }
}
