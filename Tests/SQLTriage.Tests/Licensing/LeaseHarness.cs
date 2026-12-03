/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.Licensing.Fixtures;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests.Licensing;

/// <summary>A settable clock for the licence clock seam (LicenseService.TimeProviderForTests).</summary>
internal sealed class ManualTime : TimeProvider
{
    public DateTimeOffset Now { get; set; }
    public ManualTime(DateTime utc) => Now = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    /// <summary>Moves the WALL clock only (a clock change): running time does not advance.</summary>
    public void Set(DateTime utc) => Now = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    /// <summary>SQLTriage runs for <paramref name="d"/>: wall and running time both advance.</summary>
    public void Advance(TimeSpan d) { Now += d; Running += d.Ticks; }
    /// <summary>Running time only (the monotonic meter), for a restart gap or a clock held still.</summary>
    public long Running { get; set; }
    public override DateTimeOffset GetUtcNow() => Now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Running;
}

/// <summary>Collects every log line LicenseService writes.</summary>
internal sealed class LeaseLog : ILogger<LicenseService>
{
    private readonly List<(LogLevel Level, string Text)> _lines = new();
    public IReadOnlyList<(LogLevel Level, string Text)> All { get { lock (_lines) return _lines.ToList(); } }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_lines) _lines.Add((logLevel, formatter(state, exception)));
    }
}

/// <summary>
/// The lease lane's LicenseService harness: a scratch install folder and settings folder under %TEMP% (never the real
/// profile), the test signing keys (Full, Free, Lease), a manual clock, and helpers for bundles, leases and the key.
/// </summary>
internal sealed class LeaseHarness : IDisposable
{
    public static readonly DateTime T0 = new(2026, 10, 21, 0, 0, 0, DateTimeKind.Utc);
    public const string Id = "11111111-aaaa-bbbb-cccc-000000000001";
    public const string OtherId = "22222222-aaaa-bbbb-cccc-000000000002";
    public const string Client = BundleFixtureFactory.TestClientName;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sqlt-lease-" + Guid.NewGuid().ToString("N"));
    public string InstallDir => Path.Combine(_root, "install");
    public string SettingsDir => Path.Combine(_root, "settings");
    public string SettingsFile => Path.Combine(SettingsDir, "user-settings.json");
    public string ClockFile => Path.Combine(SettingsDir, LicenceClockStore.FileName);
    public ManualTime Time { get; }
    private readonly List<LicenseService> _made = new();

    public LeaseHarness(DateTime? nowUtc = null)
    {
        Time = new ManualTime(nowUtc ?? T0);
        Directory.CreateDirectory(InstallDir);
        Directory.CreateDirectory(SettingsDir);
        // ReadBuildNumber() reads Config\version.json from AppContext.BaseDirectory: the same synthetic file every
        // licensing suite writes, so the AAD build candidate matches the fixtures.
        var configDir = Path.Combine(AppContext.BaseDirectory, "Config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "version.json"),
            $"{{\"version\":\"0.90.2\",\"buildNumber\":{BundleFixtureFactory.TestBuildNumber}}}");
    }

    public UserSettingsService Settings() => new(SettingsFile);

    public void SaveKey(string client = Client)
    {
        var wrapped = ProtectedData.Protect((byte[])BundleFixtureFactory.TestKey.Clone(),
            Encoding.UTF8.GetBytes("SQLTriage.License.v1"), DataProtectionScope.CurrentUser);
        Settings().SaveLicense(client, wrapped);
    }

    public bool KeySaved => Settings().GetSavedLicense().ClientName is not null;

    public (LicenseService Svc, BundleAccessor Acc, LeaseLog Log) Make()
    {
        var acc = new BundleAccessor();
        var log = new LeaseLog();
        var svc = new LicenseService(log, Settings(), acc)
        { CommunityBuildForTests = false /* the Full-build licence rules on both test axes; the Community build: CommunityIgnoresFullLicenceTests */,
            InstallDirOverrideForTests = InstallDir,
            SigningKeysForTests = BundleFixtureFactory.TestSigningKeys,
            TimeProviderForTests = Time,
        };
        _made.Add(svc);
        return (svc, acc, log);
    }

    /// <summary>A fresh service, Initialize run, its result.</summary>
    public (LicenseService Svc, BundleAccessor Acc, LeaseLog Log) Boot()
    {
        var m = Make();
        m.Svc.Initialize(pickup: KeyFilePickupMode.Disabled);
        return m;
    }

    public static bool IsFull(BundleAccessor acc) => acc.IsUnlocked && acc.Tier == Tier.Full;

    public string Bundle(string? licenseId = Id, bool? leaseRequired = true, string? expiryUtc = null,
        string fileName = "client.aesgcm", string client = Client) =>
        BundleFixtureFactory.WriteFullBundle(InstallDir, clientName: client, licenseExpiryUtc: expiryUtc,
            licenseId: licenseId, leaseRequired: leaseRequired, fileName: fileName);

    public string Lease(string fileName, string status, DateTime issuedUtc, DateTime notAfterUtc, int graceHours = 168,
        string licenseId = Id, string customer = Client, bool reset = false) =>
        BundleFixtureFactory.WriteLease(InstallDir, fileName, licenseId, customer, status, issuedUtc, notAfterUtc,
            graceHours, reset);

    public void Dispose()
    {
        foreach (var s in _made) s.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }
}
