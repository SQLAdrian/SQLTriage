/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Text.Json;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    public sealed class RemovedSettingsLoadTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _settingsPath;

        public RemovedSettingsLoadTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "removed-settings-load-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _settingsPath = Path.Combine(_tempDir, "user-settings.json");
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp directory.
            }
        }

        [Fact]
        public void OldSettingsFile_WithRemovedDefaultDashboardIdAndRadzenUiTheme_LoadsAndRoundTripsViaForeignSections()
        {
            File.WriteAllText(
                _settingsPath,
                "{\"DefaultDashboardId\":\"x\",\"RadzenUiTheme\":\"dark\",\"LandingView\":\"guide\"}");

            var loaded = ConfigFileHelper.Load<UserSettingsService.UserSettings>(_settingsPath, null, out var outcome);

            Assert.Equal(ConfigLoadOutcome.Loaded, outcome);
            Assert.Equal("guide", loaded.LandingView);
            Assert.True(loaded.ForeignSections.ContainsKey("DefaultDashboardId"));
            Assert.Equal("x", loaded.ForeignSections["DefaultDashboardId"].GetString());
            Assert.True(loaded.ForeignSections.ContainsKey("RadzenUiTheme"));
            Assert.Equal("dark", loaded.ForeignSections["RadzenUiTheme"].GetString());

            ConfigFileHelper.Save(_settingsPath, loaded);

            using var doc = JsonDocument.Parse(File.ReadAllText(_settingsPath));
            Assert.Equal("guide", doc.RootElement.GetProperty("LandingView").GetString());
            Assert.True(doc.RootElement.TryGetProperty("DefaultDashboardId", out var defaultDashboardProp));
            Assert.Equal("x", defaultDashboardProp.GetString());
            Assert.True(doc.RootElement.TryGetProperty("RadzenUiTheme", out var radzenThemeProp));
            Assert.Equal("dark", radzenThemeProp.GetString());
        }
    }
}