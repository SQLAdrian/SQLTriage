/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The AppLogoId setting (lane alt-logo-swap): persisted per Windows user, normalised through
    /// the catalogue, and invariant I7, "every path that changes the stored AppLogoId raises
    /// OnAppLogoChanged" (today: SetAppLogoId and ResetToDefaults). Always an explicit temp path:
    /// the parameterless constructor refuses the real profile under a test host.
    /// </summary>
    public sealed class UserSettingsAppLogoTests : IDisposable
    {
        private readonly string _dir;
        private readonly string _path;

        public UserSettingsAppLogoTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "applogo-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _path = Path.Combine(_dir, "user-settings.json");
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch (IOException) { }
        }

        private string StoredValue()
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            return doc.RootElement.GetProperty("AppLogoId").GetString()!;
        }

        [Fact]
        public void Defaults_to_standard_and_persists_across_instances()
        {
            var first = new UserSettingsService(_path);
            Assert.Equal("standard", first.GetAppLogoId());

            first.SetAppLogoId("d20");
            Assert.Equal("d20", first.GetAppLogoId());
            Assert.Equal("d20", StoredValue());

            var second = new UserSettingsService(_path);
            Assert.Equal("d20", second.GetAppLogoId());
        }

        [Fact]
        public void A_bogus_id_stores_standard()
        {
            var svc = new UserSettingsService(_path);
            svc.SetAppLogoId("crest");
            svc.SetAppLogoId("no-such-mark");
            Assert.Equal("standard", svc.GetAppLogoId());
            Assert.Equal("standard", StoredValue());
        }

        [Fact]
        public void An_unknown_id_in_the_file_reads_as_standard_and_is_kept_verbatim()
        {
            var svc = new UserSettingsService(_path);
            svc.SetAppLogoId("sigil");
            File.WriteAllText(_path, File.ReadAllText(_path).Replace("\"sigil\"", "\"from-a-newer-build\""));

            var reloaded = new UserSettingsService(_path);
            Assert.Equal("standard", reloaded.GetAppLogoId());
            reloaded.SetShowVaQueries(true);   // an unrelated save must not rewrite the unknown id
            Assert.Equal("from-a-newer-build", StoredValue());
        }

        [Fact]
        public void The_event_fires_once_per_real_change_and_not_for_a_same_value_set()
        {
            var svc = new UserSettingsService(_path);
            var raised = new List<string>();
            svc.OnAppLogoChanged += raised.Add;

            svc.SetAppLogoId("standard");   // same as the default: no event
            svc.SetAppLogoId("eli5");
            svc.SetAppLogoId("eli5");       // same value: no event
            svc.SetAppLogoId("ELI5");       // normalises to the same value: no event
            svc.SetAppLogoId("crest");
            svc.SetAppLogoId("bogus");      // normalises to standard: a real change

            Assert.Equal(new[] { "eli5", "crest", "standard" }, raised);
        }

        [Fact]
        public void ResetToDefaults_from_d20_fires_the_event_once_with_standard()
        {
            var svc = new UserSettingsService(_path);
            svc.SetAppLogoId("d20");
            var raised = new List<string>();
            svc.OnAppLogoChanged += raised.Add;

            svc.ResetToDefaults();

            Assert.Equal(new[] { "standard" }, raised);
            Assert.Equal("standard", svc.GetAppLogoId());

            svc.ResetToDefaults();   // already standard: no second event
            Assert.Single(raised);
        }
    }
}
