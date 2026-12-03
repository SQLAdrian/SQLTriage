/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services;

/// <summary>One Extended Events capture the product started and has not seen stop.</summary>
public sealed class RunningCapture
{
    public string Server { get; set; } = string.Empty;
    public string SessionName { get; set; } = string.Empty;
    public string Kind { get; set; } = "xevents";
    public DateTime StartedUtc { get; set; }
}

/// <summary>The persisted shape: a list, so the file is plain JSON an operator can read.</summary>
public sealed class RunningCaptureFile
{
    public List<RunningCapture> Captures { get; set; } = new();
}

/// <summary>
/// Invariant I3 (lane server-capture-nopants-gate, 2026-10-09): while any XE capture THE PRODUCT STARTED is
/// running, the product shows a notice that it "may cause unexpected overhead" on that server (Adrian's words).
/// <see cref="XEventService"/> writes here on a successful start and removes on a successful stop or drop, and
/// reconciles a server's entries whenever it reads that server's running sessions. The banner is
/// <c>Components/Shared/CaptureOverheadBanner.razor</c>, rendered once in MainLayout. Server Configuration's
/// baseline sessions are NOT recorded here (critic C9: they get a line in the Apply preview instead).
///
/// <para>Persisted beside user-settings.json, in the folder <c>UserSettingsService.SettingsFilePath</c> resolves
/// (it honours <c>SQLTRIAGE_SETTINGS_DIR</c>), so a STARTUP_STATE capture's notice survives an app restart.
/// Tests: <c>SQLTriage.Tests.CaptureOverheadNoticeTests</c>.</para>
/// </summary>
public sealed class CaptureOverheadRegistry
{
    public const string FileName = "running-captures.json";

    private readonly object _lock = new();
    private readonly string _path;
    private readonly ILogger<CaptureOverheadRegistry>? _logger;
    private List<RunningCapture> _captures;

    public CaptureOverheadRegistry(string filePath, ILogger<CaptureOverheadRegistry>? logger = null)
    {
        _path = filePath;
        _logger = logger;
        _captures = SafeLoad();
    }

    /// <summary>Raised after any change, so the banner re-renders without a reload.</summary>
    public event Action? Changed;

    public IReadOnlyList<RunningCapture> Captures
    {
        get { lock (_lock) return _captures.Select(c => c).ToList(); }
    }

    public void Add(string server, string sessionName, string kind = "xevents")
    {
        lock (_lock)
        {
            if (_captures.Any(c => Same(c, server, sessionName))) return;
            _captures.Add(new RunningCapture { Server = server, SessionName = sessionName, Kind = kind, StartedUtc = DateTime.UtcNow });
            SafeSave();
        }
        Changed?.Invoke();
    }

    public void Remove(string server, string sessionName)
    {
        int removed;
        lock (_lock)
        {
            removed = _captures.RemoveAll(c => Same(c, server, sessionName));
            if (removed > 0) SafeSave();
        }
        if (removed > 0) Changed?.Invoke();
    }

    /// <summary>
    /// The server listed its running sessions: drop every entry for that server it does not list. Never ADDS an
    /// entry, so a session someone else started (or Server Configuration's baseline sessions) never joins the banner.
    /// </summary>
    public void Reconcile(string server, IEnumerable<string> runningSessionNames)
    {
        var running = new HashSet<string>(runningSessionNames, StringComparer.OrdinalIgnoreCase);
        int removed;
        lock (_lock)
        {
            removed = _captures.RemoveAll(c => string.Equals(c.Server, server, StringComparison.OrdinalIgnoreCase)
                                             && !running.Contains(c.SessionName));
            if (removed > 0) SafeSave();
        }
        if (removed > 0) Changed?.Invoke();
    }

    private static bool Same(RunningCapture c, string server, string session) =>
        string.Equals(c.Server, server, StringComparison.OrdinalIgnoreCase)
        && string.Equals(c.SessionName, session, StringComparison.OrdinalIgnoreCase);

    private List<RunningCapture> SafeLoad()
    {
        try
        {
            if (!File.Exists(_path)) return new List<RunningCapture>();
            return ConfigFileHelper.Load<RunningCaptureFile>(_path).Captures ?? new List<RunningCapture>();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not read the running-captures file {Path}; the overhead notice starts empty", _path);
            return new List<RunningCapture>();
        }
    }

    private void SafeSave()
    {
        try { ConfigFileHelper.Save(_path, new RunningCaptureFile { Captures = _captures.ToList() }); }
        catch (Exception ex)
        {
            // The notice stays correct in memory for this run; only its survival across a restart is lost.
            _logger?.LogWarning(ex, "Could not save the running-captures file {Path}", _path);
        }
    }
}
