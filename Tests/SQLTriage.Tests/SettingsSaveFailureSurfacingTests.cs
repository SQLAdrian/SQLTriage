/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Behavioral proofs for Invariant 2 of <c>replace-move-sites-survive-a-transient-handle</c>:
    /// failed settings saves must never report success, must roll back in-memory mutations when
    /// disk persistence fails, and UserSettingsService must log via Serilog instead of Release-silent Debug.WriteLine.
    /// </summary>
    public sealed class SettingsSaveFailureSurfacingTests : IDisposable
    {
        private readonly string _dir =
            Path.Combine(Path.GetTempPath(), "sqlt-save-fail-" + Guid.NewGuid().ToString("N"));

        private readonly List<string> _readOnlyToClear = new();

        public SettingsSaveFailureSurfacingTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            foreach (var p in _readOnlyToClear)
            {
                try { if (File.Exists(p)) File.SetAttributes(p, FileAttributes.Normal); } catch { }
            }
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
        }

        private void MakeReadOnly(string path)
        {
            File.SetAttributes(path, FileAttributes.ReadOnly);
            _readOnlyToClear.Add(path);
        }

        [Fact]
        public void AlertTemplateService_Update_returns_false_and_rolls_back_when_file_is_read_only()
        {
            var path = Path.Combine(_dir, "alert-templates.json");
            var svc = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance, path);
            var originalSubject = svc.Config.Email.Subject;
            var changedEvents = 0;
            svc.OnChanged += () => changedEvents++;

            MakeReadOnly(path);

            var modified = new AlertTemplateConfig
            {
                Email = new ChannelTemplate { Subject = "UNSAVED-SUBJECT", Body = svc.Config.Email.Body, Description = svc.Config.Email.Description },
                Teams = svc.Config.Teams,
                Slack = svc.Config.Slack,
                Webhook = svc.Config.Webhook,
                PagerDuty = svc.Config.PagerDuty,
                ServiceNow = svc.Config.ServiceNow,
            };

            var saved = svc.Update(modified);

            saved.Should().BeFalse("a read-only alert-templates.json cannot accept the save");
            changedEvents.Should().Be(0, "OnChanged must not fire when the save failed");
            svc.Config.Email.Subject.Should().Be(originalSubject,
                "failed AlertTemplateService.Update must restore prior in-memory config");
        }

        [Fact]
        public void ScheduledTaskDefinitionService_mutations_return_failure_and_roll_back_when_file_is_read_only()
        {
            var path = Path.Combine(_dir, "scheduled-tasks.json");
            var svc = new ScheduledTaskDefinitionService(NullLogger<ScheduledTaskDefinitionService>.Instance, path);
            var existing = new ScheduledTaskDefinition
            {
                Id = "t-existing",
                Name = "Original Task",
                TaskType = TaskType.SqlQuery,
                Query = "SELECT 1",
                Enabled = true,
            };
            svc.AddTask(existing).Saved.Should().BeTrue();

            var changedEvents = 0;
            svc.OnDefinitionsChanged += () => changedEvents++;
            MakeReadOnly(path);

            var extra = new ScheduledTaskDefinition
            {
                Id = "t-extra",
                Name = "Should Not Stick",
                TaskType = TaskType.SqlQuery,
                Query = "SELECT 2",
            };
            var addResult = svc.AddTask(extra);
            addResult.Saved.Should().BeFalse();
            addResult.BlockedReason.Should().BeNull();
            addResult.ErrorReason.Should().NotBeNullOrWhiteSpace();
            svc.GetAllTasks().Select(t => t.Id).Should().Equal("t-existing");

            var edited = new ScheduledTaskDefinition
            {
                Id = "t-existing",
                Name = "Renamed Failure",
                TaskType = TaskType.SqlQuery,
                Query = "SELECT 1",
                Enabled = true,
            };
            var updateResult = svc.UpdateTask(edited);
            updateResult.Saved.Should().BeFalse();
            updateResult.ErrorReason.Should().NotBeNullOrWhiteSpace();
            svc.GetTask("t-existing")!.Name.Should().Be("Original Task");

            svc.SetTaskEnabled("t-existing", false).Should().BeFalse();
            svc.GetTask("t-existing")!.Enabled.Should().BeTrue();

            svc.DeleteTask("t-existing").Should().BeFalse();
            svc.GetAllTasks().Select(t => t.Id).Should().Equal("t-existing");
            changedEvents.Should().Be(0);
        }

        [Fact]
        public void BPScriptService_UpdateScript_and_UpdateScriptOrder_return_false_and_roll_back_when_read_only()
        {
            var scriptsDir = Path.Combine(_dir, "bp-scripts");
            Directory.CreateDirectory(scriptsDir);
            File.WriteAllText(Path.Combine(scriptsDir, "01-first.sql"), "SELECT 1;");
            File.WriteAllText(Path.Combine(scriptsDir, "02-second.sql"), "SELECT 2;");
            var cfgPath = Path.Combine(_dir, "bp-scripts.json");

            var svc = new BPScriptService(NullLogger<BPScriptService>.Instance, scriptsDir, cfgPath);
            svc.GetConfig().Scripts.Should().HaveCount(2);

            MakeReadOnly(cfgPath);

            var bogus = new BPScript { Id = "bogus-id", FileName = "bogus.sql", DisplayName = "Bogus", Order = 99 };
            svc.UpdateScript(bogus).Should().BeFalse();
            svc.GetConfig().Scripts.Select(s => s.Id).Should().NotContain("bogus-id");

            var reversed = svc.GetConfig().Scripts.AsEnumerable().Reverse().ToList();
            var originalOrderIds = svc.GetConfig().Scripts.Select(s => (s.Id, s.Order)).ToList();
            svc.UpdateScriptOrder(reversed).Should().BeFalse();
            svc.GetConfig().Scripts.Select(s => (s.Id, s.Order)).Should().Equal(originalOrderIds);
        }

        [Fact]
        public void UserSettingsService_SaveSettings_logs_a_Serilog_warning_when_save_fails()
        {
            var settingsPath = Path.Combine(_dir, "user-settings.json");
            var svc = new UserSettingsService(settingsPath);
            svc.SaveSettings();
            File.Exists(settingsPath).Should().BeTrue();

            MakeReadOnly(settingsPath);

            var sink = new CapturingSink();
            var previousLogger = Log.Logger;
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .WriteTo.Sink(sink)
                .CreateLogger();
            try
            {
                svc.SaveSettings();
            }
            finally
            {
                Log.Logger = previousLogger;
            }

            sink.Events.Should().Contain(e =>
                e.Level == LogEventLevel.Warning
                && e.RenderMessage(null).Contains("Failed to save user settings", StringComparison.Ordinal));
        }

        private sealed class CapturingSink : ILogEventSink
        {
            public List<LogEvent> Events { get; } = new();
            public void Emit(LogEvent logEvent)
            {
                lock (Events) Events.Add(logEvent);
            }
        }
    }
}
