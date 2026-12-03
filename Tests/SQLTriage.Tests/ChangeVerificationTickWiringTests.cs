/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane change-plan-3-verification-loop (brief R7, I7): the scheduled task engine calls
    /// <see cref="IChangeVerificationTick.RunDueAsync"/> AFTER its gate and live-tick stamp and BEFORE its evaluation lock and
    /// the no-tasks return, so the due checks run on an install with zero scheduled tasks; a closed gate calls nothing. Binds
    /// only the always-compiled interface, so it runs in both profiles (community has no implementation and passes null).
    /// </summary>
    public sealed class ChangeVerificationTickWiringTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "cp3-tick-" + Guid.NewGuid().ToString("N"));

        public ChangeVerificationTickWiringTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private sealed class CountingTick : IChangeVerificationTick
        {
            public int Calls;
            public readonly TaskCompletionSource Called = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task RunDueAsync(CancellationToken ct)
            {
                Interlocked.Increment(ref Calls);
                Called.TrySetResult();
                return Task.CompletedTask;
            }
        }

        private ScheduledTaskEngine Engine(IChangeVerificationTick tick)
        {
            var defs = new ScheduledTaskDefinitionService(NullLogger<ScheduledTaskDefinitionService>.Instance,
                Path.Combine(_dir, "scheduled-tasks.json"));
            Assert.Empty(defs.GetEnabledTasks());
            var connections = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, null, Path.Combine(_dir, "conns.json"));
            var history = new ScheduledTaskHistoryService(NullLogger<ScheduledTaskHistoryService>.Instance);
            return new ScheduledTaskEngine(NullLogger<ScheduledTaskEngine>.Instance, defs, history, connections, new ToastBroadcast(), null!,
                changeVerification: tick);
        }

        [Fact]
        public async Task With_zero_scheduled_tasks_an_open_gate_still_starts_the_due_change_checks()
        {
            var tick = new CountingTick();
            using var engine = Engine(tick);
            engine.CommunityBuildForTests = false;
            Assert.True(engine.MayRunNow, "precondition: the engine's gate is open in this test process");
            await engine.ExecuteAllDueAsync();
            var done = await Task.WhenAny(tick.Called.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(tick.Called.Task, done);
            Assert.Equal(1, tick.Calls);
        }

        [Fact]
        public async Task A_closed_gate_starts_nothing()
        {
            var tick = new CountingTick();
            using var engine = Engine(tick);
            engine.CommunityBuildForTests = true;   // community, "Watch my servers" off: AlertEngineGate says no
            Assert.False(engine.MayRunNow, "precondition: the community switch is off for this engine");
            await engine.ExecuteAllDueAsync();
            await Task.Delay(300);
            Assert.Equal(0, tick.Calls);
        }
    }
}
