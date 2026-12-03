/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>Records every log line with its level (lane service-first-U3). The house CapturingLogger shape,
/// kept here once so the U3 test classes share one copy.</summary>
internal sealed class U3CapturingLogger<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Text)> _lines = new();

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_lines) _lines.Add((logLevel, formatter(state, exception)));
    }

    public List<string> At(LogLevel level)
    {
        lock (_lines) return _lines.Where(l => l.Level == level).Select(l => l.Text).ToList();
    }

    public List<string> All()
    {
        lock (_lines) return _lines.Select(l => l.Text).ToList();
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }
}

/// <summary>Temp-file helpers for the alert-definitions store (lane service-first-U3).</summary>
internal static class U3DefinitionsFiles
{
    /// <summary>Writes a definitions file with the given global defaults and alerts, the way the app saves one.</summary>
    internal static void Write(string path, AlertGlobalDefaults defaults, params AlertDefinition[] alerts)
    {
        var file = new AlertDefinitionsFile { GlobalDefaults = defaults, Alerts = alerts.ToList() };
        File.WriteAllText(path, JsonSerializer.Serialize(file, AlertDefinitionService.JsonOptions));
    }

    /// <summary>Makes sure the next write moves the last-write stamp, whatever the file system's resolution.</summary>
    internal static void BumpStamp(string path, DateTime? previous = null)
    {
        var before = previous ?? File.GetLastWriteTimeUtc(path);
        var now = File.GetLastWriteTimeUtc(path);
        if (now <= before) File.SetLastWriteTimeUtc(path, before.AddSeconds(2));
    }

    internal static AlertDefinitionService Service(string path, ILogger<AlertDefinitionService>? logger = null)
        => new(logger ?? NullLogger<AlertDefinitionService>.Instance, path);
}
