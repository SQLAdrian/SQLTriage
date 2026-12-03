/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (lane connection-store-legacy-plaintext-stays-at-rest, 2026-10-24): after the startup load
/// of <c>server-connections.json</c> migrates at least one legacy plain-text SQL password, the file on disk
/// holds no plain-text password, and the log says what is on disk rather than what is intended.
///
/// <para>Before this lane <c>ServerConnectionManager.LoadConnections</c> encrypted a legacy value in memory
/// only, so a file written by a build before dev <c>394f5e03</c> kept the password in plain text until the
/// operator next edited the server list. The refusal-path re-read (file changed on disk) deliberately does
/// NOT write; that half is pinned by <c>ConnectionStoreConcurrentWriteTests</c>, whose hash assertions go
/// red if it does. Protection failing at load is pinned by
/// <c>CredentialProtectionFailureTests.Connection_store_migration_with_protection_failing_keeps_the_legacy_plaintext</c>.</para>
/// </summary>
public sealed class ConnectionStoreLegacyPlaintextMigrationTests : IDisposable
{
    private const string PlainA = "Legacy-Plain-A-7f3c";
    private const string PlainB = "Legacy-Plain-B-91d2";

    private readonly string _dir;
    private readonly string _path;

    public ConnectionStoreLegacyPlaintextMigrationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "conn-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "server-connections.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    /// <summary>The shape an older build's onboarding wrote: Password as plain text, no prefix.</summary>
    private void WriteLegacyStore()
    {
        var rows = new List<Dictionary<string, object?>>
        {
            new() { ["Id"] = "sql-a", ["ServerNames"] = "LEGACY-A", ["UseWindowsAuthentication"] = false,
                    ["Username"] = "login_a", ["Password"] = PlainA },
            new() { ["Id"] = "sql-b", ["ServerNames"] = "LEGACY-B", ["UseWindowsAuthentication"] = false,
                    ["Username"] = "login_b", ["Password"] = PlainB },
            new() { ["Id"] = "win-c", ["ServerNames"] = "LEGACY-C", ["UseWindowsAuthentication"] = true },
        };
        File.WriteAllText(_path, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string Hash(string p) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p)));

    private List<string?> PasswordsOnDisk()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(_path));
        return doc.RootElement.EnumerateArray()
            .Select(e => e.TryGetProperty("Password", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null)
            .ToList();
    }

    [Fact]
    public void A_startup_load_that_migrates_leaves_no_plain_text_password_on_disk()
    {
        WriteLegacyStore();
        var before = Hash(_path);

        var log = new CapturingLogger();
        var manager = new ServerConnectionManager(log, seats: null, connectionsFilePath: _path);

        var onDisk = File.ReadAllText(_path);
        Assert.NotEqual(before, Hash(_path));                       // the load wrote the file
        Assert.DoesNotContain(PlainA, onDisk, StringComparison.Ordinal);
        Assert.DoesNotContain(PlainB, onDisk, StringComparison.Ordinal);

        var passwords = PasswordsOnDisk().Where(p => !string.IsNullOrEmpty(p)).ToList();
        Assert.Equal(2, passwords.Count);
        Assert.All(passwords, p => Assert.True(CredentialProtector.IsEncrypted(p), "stored value has no protection prefix"));

        // Nothing else moved: three connections, same ids, and the Windows-auth one still has no password.
        Assert.Equal(new[] { "sql-a", "sql-b", "win-c" }, manager.GetConnections().Select(c => c.Id).ToArray());
        Assert.True(string.IsNullOrEmpty(manager.GetConnections().Single(c => c.Id == "win-c").Password));

        // The log says what is on disk now.
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Information
            && l.Text.Contains("encrypted 2 plain-text SQL password(s)", StringComparison.Ordinal)
            && l.Text.Contains("holds no plain-text password now", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, l => l.Text.Contains(PlainA, StringComparison.Ordinal)
            || l.Text.Contains(PlainB, StringComparison.Ordinal));
    }

    [Fact]
    public void The_migrated_file_still_logs_in_with_the_same_password_and_is_written_once()
    {
        WriteLegacyStore();
        _ = new ServerConnectionManager(new CapturingLogger(), seats: null, connectionsFilePath: _path);
        var afterMigration = Hash(_path);

        // A second start (the other host, or a restart) reads ciphertext, decrypts the original password,
        // and has nothing to migrate, so it does not write.
        var log = new CapturingLogger();
        var second = new ServerConnectionManager(log, seats: null, connectionsFilePath: _path);

        Assert.Equal(afterMigration, Hash(_path));
        Assert.Equal(PlainA, second.GetConnections().Single(c => c.Id == "sql-a").GetDecryptedPassword());
        Assert.Equal(PlainB, second.GetConnections().Single(c => c.Id == "sql-b").GetDecryptedPassword());
        Assert.DoesNotContain(log.Lines, l => l.Text.Contains("plain-text SQL password", StringComparison.Ordinal));
    }

    [Fact]
    public void Decrypt_keeps_its_plain_text_branch_for_the_CLI()
    {
        // Ruling R1 of lane onboarding-stores-plaintext-sql-password: the CLI's memory-only connection
        // carries an unprefixed password and Decrypt must hand it back unchanged.
        Assert.Equal(PlainA, CredentialProtector.Decrypt(PlainA));
    }

    private sealed class CapturingLogger : ILogger<ServerConnectionManager>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }
}
