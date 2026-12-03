/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using static SQLTriage.Tests.SqldbaUploadTestKit;

namespace SQLTriage.Tests;

/// <summary>
/// INV-U6-8 (lane service-first-U6): every SQLDBA.ORG default token that ever shipped is in
/// SqldbaDefaultUpload.LegacySigSha256, and an install whose config holds any of them moves to the default drop (the
/// marker), so it keeps uploading after the old keys are rotated. Both tokens are public and are NOT in this file:
/// each production entry is presented through SqldbaDefaultUpload's hash seam, and every token here is synthetic.
/// Every rewrite goes to a temporary fixture through AzureBlobExportService's config-path seam, never the runtime copy.
/// </summary>
public sealed class LegacySqldbaTokenMigrationTests : IDisposable
{
    private const string FakeLegacy = "sp=acw&st=2026-06-03T08:42:01Z&se=2028-06-03T16:57:01Z&spr=https&sv=2026-02-06&sr=d&sig=FAKEsigU6x0000";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "u6-migrate-" + Guid.NewGuid().ToString("N"));

    public LegacySqldbaTokenMigrationTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best-effort */ } }

    /// <summary>The section an earlier build's "Use SQLDBA.ORG Settings" wrote, plus an unrelated section.</summary>
    private string Fixture(string token, string account = "sqldbaorgstorage", string container = "raw", string prefix = "ready")
    {
        var path = Path.Combine(_dir, "appsettings.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            Unrelated = new { Keep = "yes" },
            AzureBlobExport = new
            {
                ConnectionString = "", SasToken = token, StorageAccountName = account, ContainerName = container,
                BlobPrefix = prefix, CompressUploads = "true", UploadMethod = "sdk", AzCopyPath = "", AutoUploadCsvs = "true",
            },
        }));
        return path;
    }

    private static AzureBlobExportService Load(string path) =>
        new(new RecordingLogger<AzureBlobExportService>(), new ConfigurationBuilder().AddJsonFile(path).Build());

    private static AzureBlobExportService Load(string path, SQLTriage.Data.Services.Licensing.IBundleAccessor bundle) =>
        new(new RecordingLogger<AzureBlobExportService>(), new ConfigurationBuilder().AddJsonFile(path).Build(), null, bundle);

    private static JsonElement Section(string path) =>
        JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("AzureBlobExport").Clone();

    /// <summary>
    /// NOT migrated: the section is the user's own, field for field, and stays in sastoken mode. Since lane
    /// bundle-alert-channels-and-sealed-secrets (I-S, R-H5) the first load seals a plain-text SasToken on disk, so
    /// the file's bytes change: the token is now stored sealed and decrypts back to the user's own token. Since that
    /// lane's fix round 1 (GATE-2) the re-seal rewrites ONLY the credential keys, so the section keeps exactly the keys
    /// it had (no AuthMode is added). StoredSecretResealAtLoadTests pins that re-seal.
    /// </summary>
    private static void AssertNotMigratedAndSealed(string path, string before)
    {
        var old = JsonDocument.Parse(before).RootElement.GetProperty("AzureBlobExport");
        var now = Section(path);
        now.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(old.EnumerateObject().Select(p => p.Name),
            "the load-time re-seal adds and drops no key");
        if (now.TryGetProperty("AuthMode", out var mode))
            mode.GetString().Should().NotBe(SqldbaDefaultUpload.AuthModeMarker, "the section is not migrated to the default drop");
        foreach (var p in old.EnumerateObject())
        {
            if (p.Name == "SasToken") continue;
            now.GetProperty(p.Name).GetString().Should().Be(p.Value.GetString(), $"{p.Name} is the user's own and is kept");
        }
        var token = now.GetProperty("SasToken").GetString();
        CredentialProtector.IsEncrypted(token).Should().BeTrue("a plain-text token on disk is sealed at the first load");
        CredentialProtector.Decrypt(token).Should().Be(old.GetProperty("SasToken").GetString(), "it is still the user's own token");
        File.ReadAllText(path).Should().NotContain("FAKEsigU6x0000").And.Contain("\"Keep\"");
    }

    private void AssertMigrated(string path, AzureBlobExportService svc)
    {
        svc.AuthMode.Should().Be(SqldbaDefaultUpload.AuthModeMarker);
        svc.StorageAccountName.Should().BeNullOrEmpty();
        var s = Section(path);
        s.GetProperty("AuthMode").GetString().Should().Be(SqldbaDefaultUpload.AuthModeMarker, "the marker is written to disk");
        s.GetProperty("SasToken").GetString().Should().Be("", "the old token leaves the file");
        File.ReadAllText(path).Should().NotContain("FAKEsigU6x0000").And.Contain("\"Keep\"");
    }

    [Fact]
    public void ALegacyHash_Migrates_AndIsRewrittenOnDisk()
    {
        var path = Fixture(FakeLegacy);
        var fakeHash = new string('a', 64);
        SqldbaDefaultUpload.IsLegacyDefault(FakeLegacy, new System.Collections.Generic.HashSet<string> { fakeHash }).Should().BeFalse();

        using var cfg = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        using var hash = SqldbaDefaultUpload.OverrideSigHashForThisAsyncFlow(s => s == FakeLegacy ? SqldbaDefaultUpload.LegacySigSha256.First() : null);
        var log = new RecordingLogger<AzureBlobExportService>();
        AssertMigrated(path, new AzureBlobExportService(log, new ConfigurationBuilder().AddJsonFile(path).Build()));

        // The startup migration says so in the log, at Information, naming no value (fix round 1, G-03/V-06).
        log.Entries.Should().ContainSingle(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Information
            && e.Message == "Azure Blob Export: moved a retired SQLDBA.ORG default token to the SQLDBA.ORG default drop");
        log.All.Should().NotContain("FAKEsigU6x0000");
    }

    [Fact]
    public void ALegacyTokenOnAnotherPrefix_DoesNotMigrate()
    {
        // E5.2: ALL must hold. A retired token on raw with a prefix other than ready is not the old default's config
        // (fix round 1, G-08).
        var path = Fixture(FakeLegacy, prefix: "mine");
        var before = File.ReadAllText(path);
        using var cfg = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        using var hash = SqldbaDefaultUpload.OverrideSigHashForThisAsyncFlow(s => s == FakeLegacy ? SqldbaDefaultUpload.LegacySigSha256.First() : null);
        Load(path).AuthMode.Should().Be("sastoken");
        AssertNotMigratedAndSealed(path, before);
    }

    [Fact]
    public void EachLegacyEntryMigrates()
    {
        var entries = SqldbaDefaultUpload.LegacySigSha256.ToList();
        entries.Should().NotBeEmpty();
        foreach (var entry in entries)
        {
            var path = Fixture(FakeLegacy);
            using var cfg = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
            using var hash = SqldbaDefaultUpload.OverrideSigHashForThisAsyncFlow(s => s == FakeLegacy ? entry : null);
            AssertMigrated(path, Load(path));
        }
    }

    [Fact]
    public void TheProductionSetHoldsExactlyTheTwoShippedTokens()
    {
        // Enumerated from git history (two literals: se-2028, pin prefix b02316; se-2033, prefix bf32e0). Pinned in full
        // (fix round 1, G-02): EachLegacyEntryMigrates feeds each entry back through the hash seam, so it migrates
        // whatever an entry holds, and a corrupted tail would silently stop a whole install population migrating. The
        // two values are hashes of public tokens, and the product source already carries them.
        SqldbaDefaultUpload.LegacySigSha256.Should().HaveCount(2);
        SqldbaDefaultUpload.LegacySigSha256.Should().OnlyContain(h => Regex.IsMatch(h, "^[0-9a-f]{64}$"));
        SqldbaDefaultUpload.LegacySigSha256.Should().BeEquivalentTo(new[]
        {
            "b023162f651e63acbe570a5c3e62ce4be7aeba3f1d73ae432ee808e32b03b980",
            "bf32e00dc70103bd1ffcdc26b60ee4514ec87d5f891b2885a01e73b8d5c544eb",
        });
    }

    [Fact]
    public void ADifferentTokenOnTheSameAccount_DoesNotMigrate()
    {
        // A user's own token on sqldbaorgstorage/raw/ready hashes differently: it stays theirs, in sastoken mode.
        var path = Fixture(FakeLegacy);
        var before = File.ReadAllText(path);
        using var cfg = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        var svc = Load(path);
        svc.AuthMode.Should().Be("sastoken");
        svc.StorageAccountName.Should().Be("sqldbaorgstorage");
        AssertNotMigratedAndSealed(path, before);
    }

    [Fact]
    public void ALegacyTokenOnAnotherContainer_DoesNotMigrate()
    {
        var path = Fixture(FakeLegacy, container: "mine");
        var before = File.ReadAllText(path);
        using var cfg = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        using var hash = SqldbaDefaultUpload.OverrideSigHashForThisAsyncFlow(s => s == FakeLegacy ? SqldbaDefaultUpload.LegacySigSha256.First() : null);
        Load(path).AuthMode.Should().Be("sastoken");
        AssertNotMigratedAndSealed(path, before);
    }

    [Fact]
    public void TheMarkerSurvivesALaterLoad()
    {
        var path = Fixture(FakeLegacy);
        using var cfg = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        using (SqldbaDefaultUpload.OverrideSigHashForThisAsyncFlow(s => s == FakeLegacy ? SqldbaDefaultUpload.LegacySigSha256.First() : null))
            Load(path);
        Load(path).AuthMode.Should().Be(SqldbaDefaultUpload.AuthModeMarker, "the rewritten section carries AuthMode");
    }

    [Theory]
    [InlineData(SQLTriage.Data.Services.Licensing.FullTierState.Available, "sqlt-paid")]
    [InlineData(SQLTriage.Data.Services.Licensing.FullTierState.FreeTier, "sqlt-community")]
    public void Migration_records_the_consent_container(SQLTriage.Data.Services.Licensing.FullTierState edition, string container)
    {
        // INV-U6-11 (stage D, E13 change 3): a migrated install agreed to the old SQLDBA.ORG upload, so the migration
        // records the container it moves the install into, in the same write, and the install is NOT paused.
        var path = Fixture(FakeLegacy);
        using var cfg = AzureBlobExportService.OverrideConfigPathForThisAsyncFlow(path);
        using var hash = SqldbaDefaultUpload.OverrideSigHashForThisAsyncFlow(s => s == FakeLegacy ? SqldbaDefaultUpload.LegacySigSha256.First() : null);
        var token = edition == SQLTriage.Data.Services.Licensing.FullTierState.Available ? PaidToken : CommunityToken;
        var svc = Load(path, Bundle(edition, token));

        AssertMigrated(path, svc);
        Section(path).GetProperty("SqldbaConsentContainer").GetString().Should().Be(container, "the migration writes the consent with the marker");
        svc.SqldbaConsentStale.Should().BeFalse();
        (svc.UnavailableReason ?? "").Should().NotContain("paused");
        svc.IsConfigured.Should().BeTrue(svc.UnavailableReason);
    }
}
