/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using SQLTriage.Components.Layout;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-A and INV-D (lane bundle-dashboard-refresh-default, 2026-10-26). Every dashboard's refresh comes from ONE
    /// number, the install-wide refresh setting, whose default is ONE constant
    /// (<see cref="UserSettingsService.UserSettings.DefaultRefreshIntervalSeconds"/>, 300 s). An install whose saved
    /// interval is exactly the old default, 15 s, moves ONCE to 300 s; every other saved value is kept; and loading a
    /// Missing settings file never creates or writes it (any entry in the settings folder makes
    /// InstallProvenanceService read the install as EXISTING, which opens the no-password admin gate).
    ///
    /// <para>Behavioural over a temp settings file, except the last two facts, which are TRIPWIRES over files: the
    /// Production appsettings value (a consistency check on a file NO HOST LOADS: every ConfigurationBuilder loads only
    /// config/appsettings.json, and the installer copies Production with onlyifdoesntexist, so existing installs keep
    /// their value either way) and the two dropdowns' option text (a character check on markup).</para>
    /// </summary>
    public sealed class RefreshDefaultTests : IDisposable
    {
        private readonly string _dir;
        private readonly string _path;

        public RefreshDefaultTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "refresh-default-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _path = Path.Combine(_dir, "user-settings.json");
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private JsonObject OnDisk() => JsonNode.Parse(File.ReadAllText(_path))!.AsObject();

        [Fact]
        public void The_default_is_five_minutes_everywhere_it_is_named()
        {
            Assert.Equal(300, UserSettingsService.UserSettings.DefaultRefreshIntervalSeconds);
            Assert.Equal(300, new UserSettingsService(_path).GetRefreshInterval());
            Assert.Equal(300, new UserSettingsService.UserSettings().RefreshIntervalSeconds);

            // AutoRefreshService's startup fallback (config/appsettings.json has no RefreshIntervalSeconds).
            using var timer = new AutoRefreshService(new ConfigurationBuilder().Build());
            Assert.Equal(300, timer.IntervalSeconds);
        }

        [Fact]
        public void A_saved_15_with_no_flag_moves_once_to_300_and_the_file_records_the_move()
        {
            File.WriteAllText(_path, "{\"RefreshIntervalSeconds\":15}");

            var svc = new UserSettingsService(_path);

            Assert.Equal(300, svc.GetRefreshInterval());
            var disk = OnDisk();
            Assert.Equal(300, (int)disk["RefreshIntervalSeconds"]!);
            Assert.True((bool)disk["RefreshDefaultMovedTo300"]!, "the move must be recorded so it never runs again");
        }

        [Fact]
        public void Any_other_saved_value_is_kept()
        {
            File.WriteAllText(_path, "{\"RefreshIntervalSeconds\":30}");

            Assert.Equal(30, new UserSettingsService(_path).GetRefreshInterval());
            Assert.Equal(30, (int)OnDisk()["RefreshIntervalSeconds"]!);
            Assert.Equal(30, new UserSettingsService(_path).GetRefreshInterval());
        }

        [Fact]
        public void A_15_chosen_after_the_move_is_kept()
        {
            File.WriteAllText(_path, "{\"RefreshIntervalSeconds\":15,\"RefreshDefaultMovedTo300\":true}");

            Assert.Equal(15, new UserSettingsService(_path).GetRefreshInterval());
        }

        [Fact]
        public void A_missing_file_is_never_created_by_loading_it()
        {
            Assert.False(File.Exists(_path));

            var svc = new UserSettingsService(_path);

            Assert.Equal(300, svc.GetRefreshInterval());
            // The predicate InstallProvenanceService.FindEvidenceOfPriorRun uses: ANY entry is evidence of a prior run.
            Assert.Empty(Directory.EnumerateFileSystemEntries(_dir));

            // The first ordinary save persists the in-memory flag, so the move never runs over a later 15.
            svc.SetRefreshInterval(15);
            Assert.True((bool)OnDisk()["RefreshDefaultMovedTo300"]!);
            Assert.Equal(15, new UserSettingsService(_path).GetRefreshInterval());
        }

        [Fact]
        public void An_empty_or_unreadable_file_is_left_alone()
        {
            File.WriteAllText(_path, "");
            new UserSettingsService(_path);
            Assert.Equal("", File.ReadAllText(_path));

            File.WriteAllText(_path, "{ this is not json");
            new UserSettingsService(_path);
            Assert.Equal("{ this is not json", File.ReadAllText(_path));
        }

        [Fact]
        public void After_a_reset_a_chosen_15_survives_a_restart()
        {
            File.WriteAllText(_path, "{\"RefreshIntervalSeconds\":30}");
            var svc = new UserSettingsService(_path);

            svc.ResetToDefaults();
            Assert.Equal(300, svc.GetRefreshInterval());
            svc.SetRefreshInterval(15);

            Assert.Equal(15, new UserSettingsService(_path).GetRefreshInterval());
        }

        [Fact]
        public void The_License_section_survives_the_move_with_the_same_keys_and_values()
        {
            File.WriteAllText(_path,
                "{\n    \"RefreshIntervalSeconds\": 15,\n    \"License\": {\n        \"ClientName\": \"TEST_FAKE\",\n"
                + "        \"EncryptedKey\": \"AAAA\",\n        \"Extra\": [1, 2, {\"x\": null}]\n    }\n}");
            var before = JsonNode.Parse(File.ReadAllText(_path))!["License"];

            var svc = new UserSettingsService(_path);

            Assert.Equal(300, svc.GetRefreshInterval());
            var after = OnDisk()["License"];
            Assert.True(JsonNode.DeepEquals(before, after),
                "the move's save must carry the License section through (compared by keys and values, not bytes: the "
                + "save re-serialises the whole object). Before: " + before?.ToJsonString() + " After: " + after?.ToJsonString());
        }

        /// <summary>TRIPWIRE on an UNREAD file: kept consistent with the constant so nobody reads 5 there and believes it.</summary>
        [Fact]
        public void The_unread_production_appsettings_value_matches_the_constant()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "appsettings.Production.json");
            var json = JsonNode.Parse(File.ReadAllText(path))!;
            Assert.Equal(UserSettingsService.UserSettings.DefaultRefreshIntervalSeconds, (int)json["RefreshIntervalSeconds"]!);
        }

        /// <summary>TRIPWIRE (character check on markup): both refresh dropdowns offer the default.</summary>
        [Theory]
        [InlineData("Components", "Layout", "DashboardToolbar.razor")]
        [InlineData("Pages", "Settings.razor", null)]
        public void Both_refresh_dropdowns_offer_five_minutes(string a, string b, string? c)
        {
            var parts = new[] { RawPassedScan.RepoRoot().FullName, a, b, c }.Where(p => p != null).Cast<string>().ToArray();
            var text = File.ReadAllText(Path.Combine(parts));
            Assert.Contains("<option value=\"300\"", text);
            Assert.Contains(">5 min</option>", text);
        }

        [Theory]
        [InlineData(5, "5 sec")]
        [InlineData(45, "45 sec")]
        [InlineData(60, "1 min")]
        [InlineData(90, "90 sec")]
        [InlineData(300, "5 min")]
        [InlineData(900, "15 min")]
        public void The_read_only_toolbar_label_says_minutes_for_whole_minutes(int seconds, string expected)
        {
            Assert.Equal(expected, DashboardToolbar.IntervalText(seconds));
        }
    }
}
