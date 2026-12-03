/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests
{
    /// <summary>
    /// THE INVARIANT (lane sched-multi-target, I-7 and OC1 together): every path by which a One or
    /// Chosen task declines to run on a due run is LOUD (a Warning history row, a warning log line,
    /// and the task stamped) and has a lane test that goes RED when that path is reverted to its base
    /// behaviour. There are TWO such refusal sites in <see cref="ScheduledTaskEngine"/>:
    /// <c>ResolveTargets</c> per member (pinned in ScheduledTaskTargetResolutionTests) and the
    /// zero-connection early return in <c>ExecuteTaskAsync</c>, which this class pins end to end
    /// through the public <see cref="ScheduledTaskEngine.RunTaskNowAsync"/>, the real SQLite history
    /// and a captured logger.
    ///
    /// <para>Fix round 1, F1 (2026-09-25): promoted from the independent review's probes PA2 and PA5, which
    /// were the only tests that went red when the early return was reverted to base
    /// (<c>if (serverConnections.Count == 0) return;</c>). Every case runs with ZERO enabled
    /// connections, so no connection string can be built and no server can be reached. Both the
    /// fan-out branch (SqlQuery) and the Report branch of <c>ExecuteTaskAsync</c> are driven.</para>
    /// </summary>
    public sealed class ScheduledTaskEngineRefusalTests : IDisposable
    {
        private const string A = "smt-refusal-a.invalid";
        private const string B = "smt-refusal-b.invalid";

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "smt-refusal-" + Guid.NewGuid().ToString("N"));
        private readonly List<ScheduledTaskEngine> _engines = new();

        public ScheduledTaskEngineRefusalTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            foreach (var e in _engines)
            {
                try { e.Dispose(); } catch { }
            }
            try { Directory.Delete(_dir, true); } catch { }
        }

        private sealed class CapLogger : ILogger<ScheduledTaskEngine>
        {
            public readonly List<(LogLevel Level, string Msg)> Lines = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
        }

        /// <summary>An engine over one saved task and ZERO enabled connections.</summary>
        private (ScheduledTaskEngine Engine, ScheduledTaskHistoryService History, CapLogger Log, string TaskId)
            Rig(TaskType type, TaskTargets targets)
        {
            var defs = new ScheduledTaskDefinitionService(NullLogger<ScheduledTaskDefinitionService>.Instance,
                Path.Combine(_dir, "scheduled-tasks-" + Guid.NewGuid().ToString("N") + ".json"));
            var task = new ScheduledTaskDefinition
            {
                Name = "refusal-" + type,
                TaskType = type,
                Query = type == TaskType.SqlQuery ? "SELECT 1" : string.Empty,
                Targets = targets,
            };
            Assert.True(defs.AddTask(task).Saved);
            Assert.Equal(targets, defs.GetTask(task.Id)!.Targets);

            var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null,
                Path.Combine(_dir, "conns-" + Guid.NewGuid().ToString("N") + ".json"));
            Assert.Empty(connections.GetEnabledConnections());

            var history = new ScheduledTaskHistoryService(NullLogger<ScheduledTaskHistoryService>.Instance);
            var log = new CapLogger();
            var engine = new ScheduledTaskEngine(log, defs, history, connections, new ToastBroadcast(), null!);
            _engines.Add(engine);
            return (engine, history, log, task.Id);
        }

        private static bool IsStamped(ScheduledTaskEngine engine, string taskId)
        {
            var field = typeof(ScheduledTaskEngine).GetField("_lastExecutionTime", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(field);
            var stamps = Assert.IsType<ConcurrentDictionary<string, DateTime>>(field!.GetValue(engine));
            return stamps.ContainsKey(taskId);
        }

        [Theory]
        [InlineData(TaskType.SqlQuery)]
        [InlineData(TaskType.Report)]
        public async System.Threading.Tasks.Task ZeroConnections_OneTask_IsRefusedLoudly_AndStamped(TaskType type)
        {
            var r = Rig(type, TaskTargets.One(A));

            await r.Engine.RunTaskNowAsync(r.TaskId);

            var row = Assert.Single(r.History.GetExecutionsByTask(r.TaskId, 50).Value);
            Assert.Equal(A, row.ServerName);
            Assert.Equal(ScheduledRunVerdict.Warning, row.Status);
            Assert.EndsWith("or change this task's server.", row.ErrorMessage, StringComparison.Ordinal);
            var warning = Assert.Single(r.Log.Lines, l => l.Level >= LogLevel.Warning);
            Assert.Contains("is pinned to server '" + A + "'", warning.Msg, StringComparison.Ordinal);
            Assert.True(IsStamped(r.Engine, r.TaskId), "a zero-connection One task must be stamped");
        }

        [Theory]
        [InlineData(TaskType.SqlQuery)]
        [InlineData(TaskType.Report)]
        public async System.Threading.Tasks.Task ZeroConnections_ChosenTask_RefusesEveryMemberLoudly_AndIsStamped(TaskType type)
        {
            var r = Rig(type, TaskTargets.Chosen(new[] { A, B }));

            await r.Engine.RunTaskNowAsync(r.TaskId);

            var rows = r.History.GetExecutionsByTask(r.TaskId, 50).Value;
            Assert.Equal(new[] { A, B }, rows.Select(e => e.ServerName).OrderBy(s => s, StringComparer.Ordinal).ToArray());
            Assert.All(rows, e =>
            {
                Assert.Equal(ScheduledRunVerdict.Warning, e.Status);
                Assert.EndsWith("or untick it in the task.", e.ErrorMessage, StringComparison.Ordinal);
            });
            var warnings = r.Log.Lines.Where(l => l.Level >= LogLevel.Warning).ToList();
            Assert.Equal(2, warnings.Count);
            Assert.All(warnings, w => Assert.Contains("one of its chosen servers", w.Msg, StringComparison.Ordinal));
            Assert.True(IsStamped(r.Engine, r.TaskId), "a zero-connection Chosen task must be stamped");
        }

        [Theory]
        [InlineData(TaskType.SqlQuery)]
        [InlineData(TaskType.Report)]
        public async System.Threading.Tasks.Task ZeroConnections_AllTask_StaysSilent(TaskType type)
        {
            // Kept by ruling (OC1): an All-Enabled task with nothing to cover is today's silent no-op.
            var r = Rig(type, TaskTargets.All());

            await r.Engine.RunTaskNowAsync(r.TaskId);

            Assert.Empty(r.History.GetExecutionsByTask(r.TaskId, 50).Value);
            Assert.DoesNotContain(r.Log.Lines, l => l.Level >= LogLevel.Warning);
        }

        [Fact]
        public async System.Threading.Tasks.Task EmptyChosenSet_IsRefusedLoudly_AndStamped()
        {
            // The downgrade leftover (the sentinel with no list) never reaches a run, is recorded as
            // one "(no servers chosen)" row, and is stamped so the Daily gate holds until tomorrow.
            var r = Rig(TaskType.SqlQuery, TaskTargets.Chosen(Array.Empty<string>()));

            await r.Engine.RunTaskNowAsync(r.TaskId);

            var row = Assert.Single(r.History.GetExecutionsByTask(r.TaskId, 50).Value);
            Assert.Equal(TaskTargets.NoServersChosen, row.ServerName);
            Assert.Equal(ScheduledRunVerdict.Warning, row.Status);
            var warning = Assert.Single(r.Log.Lines, l => l.Level >= LogLevel.Warning);
            Assert.Contains("has no chosen servers", warning.Msg, StringComparison.Ordinal);
            Assert.True(IsStamped(r.Engine, r.TaskId), "an empty chosen set must be stamped");
        }

        // Refused_assessment_raises_no_completion_event (V3-08) is deleted: it needed the free edition's seat refusal,
        // and since lane bundle-community-public-download A7 the run gate refuses no edition.

    }
}
