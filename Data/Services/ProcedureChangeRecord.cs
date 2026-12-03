/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// <b>INVARIANT (lane bundle-client-reported-sqltriage-bugs, GAP-3).</b> Output is never reused across a changed procedure,
    /// even when the run that changed it did not finish: that run's ALTER leaves before = after for the next run to read, and
    /// ExecutionTest's ToRun=0 would then reuse rows from the old text. So <see cref="DiagnosticProcedureInstallCheck"/> opens
    /// an entry here before it installs and closes it when the run's EXEC reaches its end; an open entry, or one that cannot
    /// be read or written, means no reuse. Tests: DiagnosticProcedureInstallCheckTests; live: DiagnosticProcedureInstallCheckLiveTests.
    ///
    /// <para>Local only: nothing is written to the server. One file per server and script, so parallel scripts in one run
    /// cannot lose each other's entries. The name is a hash and the file holds only a time: no server name, no credential.
    /// It lives beside user-settings.json, which is per Windows account.</para>
    ///
    /// <para><b>LIMIT.</b> Another machine's interrupted run is not seen, and neither is another Windows account's on this
    /// machine (the desktop app and the service keep separate records). Two names for one server are two keys. A script ScriptDom
    /// cannot parse names no procedure, so a clean install of a changed text is not seen. Two runs of one script on one server
    /// share one entry; the first to finish closes it.</para>
    /// </summary>
    public sealed class ProcedureChangeRecord
    {
        private readonly string _folder;
        private readonly ILogger? _logger;

        public ProcedureChangeRecord(string folder, ILogger? logger = null)
        {
            _folder = folder;
            _logger = logger;
        }

        /// <summary>The record for a host whose settings file is <paramref name="settingsFilePath"/>.</summary>
        public static ProcedureChangeRecord BesideSettings(string settingsFilePath, ILogger? logger) =>
            new(Path.Combine(Path.GetDirectoryName(settingsFilePath) ?? "", "procedure-changes"), logger);

        internal string PathOf(string server, string script) =>
            Path.Combine(_folder, ScriptHash.Of(server.ToUpperInvariant() + "\n" + script.ToUpperInvariant()) + ".open");

        /// <summary>True when an entry is open for this server and script, or when that cannot be told (the fresh side).</summary>
        public bool IsOpen(string server, string script)
        {
            try
            {
                File.ReadAllBytes(PathOf(server, script));
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[FullAudit] the procedure-change record for {Script} on {Server} could not be read", script, LogAnon.S(server));
                return true;
            }
        }

        /// <summary>Opens the entry, atomically (temp, then one move). False when it could not be written.</summary>
        public bool TryOpen(string server, string script)
        {
            string? temp = null;
            try
            {
                Directory.CreateDirectory(_folder);
                var path = PathOf(server, script);
                temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, DateTime.UtcNow.ToString("O"));
                SQLTriage.Data.AtomicFileMover.MoveOverTarget(temp, path);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[FullAudit] the procedure-change record for {Script} on {Server} could not be written", script, LogAnon.S(server));
                return false;
            }
            finally
            {
                if (temp != null)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
                }
            }
        }

        /// <summary>Closes the entry. A failure leaves it open, which only costs the next run its reuse.</summary>
        public void Close(string server, string script)
        {
            try { File.Delete(PathOf(server, script)); }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[FullAudit] the procedure-change record for {Script} on {Server} could not be closed", script, LogAnon.S(server));
            }
        }
    }
}
