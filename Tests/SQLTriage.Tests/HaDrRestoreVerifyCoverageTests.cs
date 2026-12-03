/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The HA/DR posture report's Restore Verification section finds a RestoreVerify task through
    /// <c>ScheduledTaskEngine.TaskCovers</c>, the engine's own coverage predicate and alias policy
    /// (lane sched-multi-target, I-5). Before the lane it matched the task's one server by exact,
    /// alias-blind string, so a task chosen as <c>.\OLD2017</c> was invisible to a report asked about
    /// <c>&lt;machine&gt;\OLD2017</c>, although the engine runs them as one server.
    ///
    /// <para>Fix round 1, F2 (2026-09-25): driven through the PUBLIC
    /// <see cref="HaDrPostureReportService.BuildReportAsync"/>, never by reflection on the private
    /// mutation G_HADR). Reads only a temp task file and the task-history store; no server is
    /// reached (the report never runs a probe).</para>
    /// </summary>
    public sealed class HaDrRestoreVerifyCoverageTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "smt-hadr-" + Guid.NewGuid().ToString("N"));

        public HaDrRestoreVerifyCoverageTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
            try { Directory.Delete(_dir, true); } catch { }
        }

        [Fact]
        public async System.Threading.Tasks.Task RestoreVerifyTaskChosenAsDotAlias_IsFound_ForTheMachineNameForm()
        {
            const string chosen = @".\OLD2017";
            // The machine name, not a literal host, so the alias pair holds on any box.
            var asked = Environment.MachineName + @"\OLD2017";
            Assert.True(ScheduledTaskEngine.IsSameServer(chosen, asked));
            Assert.False(string.Equals(chosen, asked, StringComparison.OrdinalIgnoreCase));

            var defs = new ScheduledTaskDefinitionService(NullLogger<ScheduledTaskDefinitionService>.Instance,
                Path.Combine(_dir, "scheduled-tasks.json"));
            var task = new ScheduledTaskDefinition
            {
                Name = "hadr-restore-verify",
                TaskType = TaskType.RestoreVerify,
                Targets = TaskTargets.One(chosen),
            };
            Assert.True(defs.AddTask(task).Saved);

            // The row the engine writes for that task names the OWNING connection's declared address
            // (ResolvedTarget_UsesTheOwningConnectionsDeclaredAddress_SoThePortSurvives), here the
            // machine-name form. Success over three databases.
            using var history = new ScheduledTaskHistoryService(
                NullLogger<ScheduledTaskHistoryService>.Instance,
                dbPath: Path.Combine(_dir, $"task-history-{Guid.NewGuid():N}.db"));
            var done = DateTime.UtcNow;
            var exec = new ScheduledTaskExecution
            {
                TaskId = task.Id,
                TaskName = task.Name,
                ServerName = asked,
                Status = "Success",
                StartedAt = done.AddMinutes(-1),
                CompletedAt = done,
                RowCount = 3,
            };
            exec.Id = history.InsertExecution(exec);
            history.UpdateExecution(exec);

            var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null,
                Path.Combine(_dir, "server-connections.json"));
            var configuration = new ConfigurationBuilder().Build();
            var checks = new CheckExecutionService(NullLogger<CheckExecutionService>.Instance,
                new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance, configuration),
                connections, configuration);
            var service = new HaDrPostureReportService(checks, defs, history,
                new ServerDocumentationService(NullLogger<ServerDocumentationService>.Instance, connections),
                new UserSettingsService(Path.Combine(_dir, "user-settings.json")),
                NullLogger<HaDrPostureReportService>.Instance);

            var report = await service.BuildReportAsync(asked);
            var section = Assert.Single(report.Sections, s => s.Id == "restore-verify");
            Assert.Equal(3, section.Total);
            Assert.Equal(3, section.Passed);
            Assert.Equal(100.0, section.Percent);
            Assert.StartsWith("Last run ", section.ContextLine, StringComparison.Ordinal);

            // Negative control: a server the task does not cover still gets the not-configured state,
            // so the positive result above is not a finder that matches everything.
            var other = await service.BuildReportAsync(@"SMT-HADR-OTHER.invalid\OLD2017");
            var otherSection = Assert.Single(other.Sections, s => s.Id == "restore-verify");
            Assert.Equal(0, otherSection.Total);
            Assert.Equal(-1, otherSection.Percent);
            Assert.StartsWith("Restore verification has not been configured", otherSection.EmptyStateText, StringComparison.Ordinal);
        }

        [Fact]
        public async System.Threading.Tasks.Task RestoreVerifyExecutionRecordedUnderDotAlias_IsFound_WhenReportAskedByMachineName()
        {
            const string recordedRowAlias = @".\OLD2017";
            var asked = Environment.MachineName + @"\OLD2017";
            Assert.True(ScheduledTaskEngine.IsSameServer(recordedRowAlias, asked));
            Assert.False(string.Equals(recordedRowAlias, asked, StringComparison.OrdinalIgnoreCase));

            var defs = new ScheduledTaskDefinitionService(NullLogger<ScheduledTaskDefinitionService>.Instance,
                Path.Combine(_dir, "scheduled-tasks-all.json"));
            var task = new ScheduledTaskDefinition
            {
                Name = "hadr-restore-verify-all",
                TaskType = TaskType.RestoreVerify,
                Targets = TaskTargets.All(),
            };
            Assert.True(defs.AddTask(task).Saved);

            using var history = new ScheduledTaskHistoryService(
                NullLogger<ScheduledTaskHistoryService>.Instance,
                dbPath: Path.Combine(_dir, $"task-history-alias-{Guid.NewGuid():N}.db"));
            var done = DateTime.UtcNow;
            var exec = new ScheduledTaskExecution
            {
                TaskId = task.Id,
                TaskName = task.Name,
                ServerName = recordedRowAlias,
                Status = "Success",
                StartedAt = done.AddMinutes(-1),
                CompletedAt = done,
                RowCount = 3,
            };
            exec.Id = history.InsertExecution(exec);
            history.UpdateExecution(exec);

            var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null,
                Path.Combine(_dir, "server-connections-all.json"));
            var configuration = new ConfigurationBuilder().Build();
            var checks = new CheckExecutionService(NullLogger<CheckExecutionService>.Instance,
                new CheckRepositoryService(NullLogger<CheckRepositoryService>.Instance, configuration),
                connections, configuration);
            var service = new HaDrPostureReportService(checks, defs, history,
                new ServerDocumentationService(NullLogger<ServerDocumentationService>.Instance, connections),
                new UserSettingsService(Path.Combine(_dir, "user-settings-all.json")),
                NullLogger<HaDrPostureReportService>.Instance);

            var report = await service.BuildReportAsync(asked);
            var section = Assert.Single(report.Sections, s => s.Id == "restore-verify");
            Assert.Equal(3, section.Total);
            Assert.Equal(3, section.Passed);
            Assert.Equal(100.0, section.Percent);
            Assert.StartsWith("Last run ", section.ContextLine, StringComparison.Ordinal);

            // Negative control: even with AllEnabled = true, an unrelated server must NOT match the .\OLD2017 row.
            var unrelated = await service.BuildReportAsync(@"SMT-HADR-UNRELATED.invalid\OLD2017");
            var unrelatedSection = Assert.Single(unrelated.Sections, s => s.Id == "restore-verify");
            Assert.Equal(0, unrelatedSection.Total);
            Assert.Equal(-1, unrelatedSection.Percent);
        }
    }
}
