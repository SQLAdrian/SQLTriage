/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// How a scheduled task's target scope is stored in scheduled-tasks.json (lane
    /// sched-multi-target, 2026-09-25, SCHED-D1 = A). The invariants live at
    /// <c>ScheduledTaskDefinition.Targets</c>:
    /// <list type="bullet">
    /// <item>I-1: the two stored fields are private; <c>Targets</c> is the one reader.</item>
    /// <item>I-3: an OLDER SQLTriage reading this file never turns a chosen set into "All Enabled
    /// Servers". One-server and all-servers tasks keep today's shape ("serverNames" ABSENT); a task
    /// with 0 or 2+ chosen servers writes the sentinel into "serverName"; a blank "serverName" is
    /// written only by <c>TaskTargets.All()</c>.</item>
    /// </list>
    /// Every test goes through the store's OWN JSON options (<c>ScheduledTaskDefinitionService.JsonOptions</c>)
    /// and, where a file is involved, the service's own file seam, never a copy of the contract.
    /// </summary>
    public class ScheduledTaskTargetStorageTests
    {
        private const string ServerA = @"SRVA\INST";
        private const string ServerB = @"SRVB\INST";

        private static ScheduledTaskDefinitionService Store(string path) =>
            new(NullLogger<ScheduledTaskDefinitionService>.Instance, path);

        private static JsonObject RawTask(string path, int index = 0) =>
            JsonNode.Parse(File.ReadAllText(path))!["tasks"]![index]!.AsObject();

        /// <summary>The live install's one task, shape measured 2026-09-24 (brief M13): Assessment,
        /// enabled, 15 keys, "serverName" ".", no "serverNames", file version "1.0". The query text
        /// was not copied; an Assessment task ignores it.</summary>
        private const string LiveShapedFile = """
            {
              "version": "1.0",
              "tasks": [
                {
                  "id": "live-1",
                  "name": "Nightly assessment",
                  "description": "",
                  "taskType": "Assessment",
                  "enabled": true,
                  "serverName": ".",
                  "database": "master",
                  "query": "",
                  "commandTimeoutSeconds": 120,
                  "schedule": { "type": "Daily", "timeOfDay": "02:00", "dayOfWeek": null, "dayOfMonth": null, "intervalMinutes": null },
                  "output": { "exportCsv": false, "uploadToAzureBlob": true, "sendEmail": false },
                  "report": { "kind": "ExecutiveBriefing", "recipients": [], "companyName": "" },
                  "restoreVerify": { "includeSystemDatabases": false, "maxDatabasesPerRun": 0 },
                  "createdAt": "2026-08-01T00:00:00Z",
                  "lastModifiedAt": "2026-08-01T00:00:00Z"
                }
              ]
            }
            """;

        // ── (1) the live shape still reads as pinned to "." after the upgrade ──

        [Fact]
        public void LiveShapedTask_PinnedToDot_LoadsAsOneDot()
        {
            using var tmp = new TempDir();
            var path = Path.Combine(tmp.Dir, "scheduled-tasks.json");
            File.WriteAllText(path, LiveShapedFile);
            Assert.Equal(15, RawTask(path).Count);   // the measured key count, so the specimen is the live shape

            var task = Assert.Single(Store(path).GetAllTasks());

            Assert.Equal(TaskTargets.One("."), task.Targets);
            Assert.False(task.Targets.AllEnabled);
        }

        // ── (2) a blank serverName is All Enabled Servers ──

        [Fact]
        public void BlankServerName_LoadsAsAll()
        {
            using var tmp = new TempDir();
            var path = Path.Combine(tmp.Dir, "scheduled-tasks.json");
            File.WriteAllText(path, LiveShapedFile.Replace("\"serverName\": \".\"", "\"serverName\": \"\""));

            var task = Assert.Single(Store(path).GetAllTasks());

            Assert.Equal(TaskTargets.All(), task.Targets);
        }

        // ── (3) round trip, with the raw keys asserted ──

        [Fact]
        public void RoundTrip_All_One_Chosen_WritesTheExpectedKeys_AndReadsBackEqual()
        {
            using var tmp = new TempDir();
            var path = Path.Combine(tmp.Dir, "scheduled-tasks.json");
            var svc = Store(path);
            var cases = new[]
            {
                TaskTargets.All(),
                TaskTargets.One(ServerA),
                TaskTargets.Chosen(new[] { ServerA, ServerB }),
            };
            foreach (var t in cases)
                Assert.True(svc.AddTask(new ScheduledTaskDefinition { Name = t.ToString(), TaskType = TaskType.Assessment, Targets = t }).Saved);

            var all = RawTask(path, 0);
            Assert.Equal("", (string?)all["serverName"]);
            Assert.False(all.ContainsKey("serverNames"), "an All task must not write serverNames");

            var one = RawTask(path, 1);
            Assert.Equal(ServerA, (string?)one["serverName"]);
            Assert.False(one.ContainsKey("serverNames"), "a one-server task must not write serverNames");

            var two = RawTask(path, 2);
            Assert.Equal(ScheduledTaskDefinition.MultiTargetSentinel, (string?)two["serverName"]);
            Assert.Equal(new[] { ServerA, ServerB }, two["serverNames"]!.AsArray().Select(n => (string?)n).ToArray());

            // The typed property itself is never written.
            Assert.All(new[] { all, one, two }, o => Assert.False(o.ContainsKey("targets")));

            var reloaded = Store(path).GetAllTasks();
            Assert.Equal(cases, reloaded.Select(t => t.Targets).ToArray());
        }

        // ── (4) the downgrade proof ──

        /// <summary>Shaped like the BASE <c>ScheduledTaskDefinition</c> (7a6b71a): a public
        /// "serverName" and no "serverNames". What an older SQLTriage reads this file as.</summary>
        private sealed class LegacyTask
        {
            [JsonPropertyName("id")] public string Id { get; set; } = "";
            [JsonPropertyName("name")] public string Name { get; set; } = "";
            [JsonPropertyName("taskType")] public string TaskType { get; set; } = "";
            [JsonPropertyName("serverName")] public string ServerName { get; set; } = string.Empty;
        }

        private sealed class LegacyFile
        {
            [JsonPropertyName("version")] public string Version { get; set; } = "1.0";
            [JsonPropertyName("tasks")] public List<LegacyTask> Tasks { get; set; } = new();
        }

        [Fact]
        public void Downgrade_AnOlderBuildReadsTheSentinel_NeverBlank_AndDropsTheListOnItsNextSave()
        {
            using var tmp = new TempDir();
            var path = Path.Combine(tmp.Dir, "scheduled-tasks.json");
            Store(path).AddTask(new ScheduledTaskDefinition
            {
                Name = "two servers", TaskType = TaskType.Assessment,
                Targets = TaskTargets.Chosen(new[] { ServerA, ServerB }),
            });

            // An older build reads it. An unknown "serverNames" key is ignored (no
            // UnmappedMemberHandling, no JsonExtensionData: brief M12).
            var legacy = JsonSerializer.Deserialize<LegacyFile>(File.ReadAllText(path), ScheduledTaskDefinitionService.JsonOptions)!;
            var task = Assert.Single(legacy.Tasks);
            Assert.NotEqual("", task.ServerName);   // "" is "All Enabled Servers" to an older build: the widening
            Assert.Equal(ScheduledTaskDefinition.MultiTargetSentinel, task.ServerName);

            // ...and its next save (any save rewrites every task, brief M21) drops the list.
            var resaved = JsonNode.Parse(JsonSerializer.Serialize(legacy, ScheduledTaskDefinitionService.JsonOptions))!;
            Assert.False(resaved["tasks"]![0]!.AsObject().ContainsKey("serverNames"),
                "an older build keeps serverNames on save; the brief's M12 premise (it drops it) is refuted");
            Assert.Equal(ScheduledTaskDefinition.MultiTargetSentinel, (string?)resaved["tasks"]![0]!["serverName"]);
        }

        // ── (5) the sentinel is no server ──

        [Fact]
        public void Sentinel_IsNeverTheSameServerAsAnyLocalAliasOrAPlainHost()
        {
            var sentinel = ScheduledTaskDefinition.MultiTargetSentinel;
            var aliases = new[] { ".", "(local)", "localhost", "127.0.0.1", "::1", Environment.MachineName, "SRVA", ServerA };
            foreach (var a in aliases)
            {
                Assert.False(ScheduledTaskEngine.IsSameServer(a, sentinel), $"sentinel matched '{a}'");
                Assert.False(ScheduledTaskEngine.IsSameServer(sentinel, a), $"sentinel matched '{a}' (reversed)");
            }

            // No address separators, so an older SqlClient or HostOnly reads it as one opaque host.
            foreach (var c in new[] { ':', ',', '\\', ';', '=' })
                Assert.DoesNotContain(c, sentinel);
            var host = ServerAddress.HostOnly(sentinel);
            Assert.Equal(sentinel, host);
            Assert.DoesNotContain(aliases.Take(6), a => string.Equals(a, host, StringComparison.OrdinalIgnoreCase));
        }

        // ── (6) a damaged multi task (sentinel, no list) refuses, loudly, once ──

        [Fact]
        public async System.Threading.Tasks.Task SentinelWithNoList_LoadsAsAnEmptyChosenSet_AndIsRefusedWithExactlyOneRow()
        {
            using var tmp = new TempDir();
            var path = Path.Combine(tmp.Dir, "scheduled-tasks.json");
            File.WriteAllText(path, LiveShapedFile.Replace("\"serverName\": \".\"",
                "\"serverName\": \"" + ScheduledTaskDefinition.MultiTargetSentinel + "\""));

            var task = Assert.Single(Store(path).GetAllTasks());
            Assert.Equal(TaskTargets.Chosen(Array.Empty<string>()), task.Targets);
            Assert.NotEqual(TaskTargets.All(), task.Targets);

            var connections = new List<ServerConnection>
            {
                new() { Id = "c1", ServerNames = ".", IsEnabled = true },
                new() { Id = "c2", ServerNames = ServerA, IsEnabled = true },
            };
            var resolution = ScheduledTaskEngine.ResolveTargets(task, connections);
            Assert.Empty(resolution.Targets);

            var ran = false;
            var rows = new List<ScheduledTaskExecution>();
            await ScheduledTaskEngine.RunThenRecordRefusalsAsync(
                task, resolution, () => { ran = true; return System.Threading.Tasks.Task.CompletedTask; },
                rows.Add, () => DateTime.UtcNow);

            Assert.False(ran);
            var row = Assert.Single(rows);
            Assert.Equal("(no servers chosen)", row.ServerName);
            Assert.Equal(ScheduledRunVerdict.Warning, row.Status);
        }

        // ── (7) an emptied chosen set stays empty through every save ──

        [Fact]
        public void EmptyChosenSet_RoundTripsAsSentinelWithNoList_AndNeverReloadsAsAll_EvenAfterAnotherTasksSave()
        {
            using var tmp = new TempDir();
            var path = Path.Combine(tmp.Dir, "scheduled-tasks.json");
            var svc = Store(path);
            var empty = new ScheduledTaskDefinition
            {
                Name = "emptied", TaskType = TaskType.Assessment, Targets = TaskTargets.Chosen(Array.Empty<string>()),
            };
            var other = new ScheduledTaskDefinition { Name = "other", TaskType = TaskType.Assessment, Targets = TaskTargets.One(ServerA) };
            svc.AddTask(empty);
            svc.AddTask(other);

            void AssertStillEmpty(string when)
            {
                var raw = RawTask(path, 0);
                Assert.True(ScheduledTaskDefinition.MultiTargetSentinel == (string?)raw["serverName"], when + ": serverName");
                Assert.False(raw.ContainsKey("serverNames"), when + ": serverNames must be absent when empty");
                var reloaded = Store(path).GetAllTasks().Single(t => t.Name == "emptied").Targets;
                Assert.Equal(TaskTargets.Chosen(Array.Empty<string>()), reloaded);
                Assert.False(reloaded.AllEnabled, when + ": an emptied set reloaded as All Enabled Servers");
            }

            AssertStillEmpty("after AddTask");

            // Every save rewrites every task (brief M21): a save of a DIFFERENT task must not widen it.
            svc.SetTaskEnabled(other.Id, false);
            AssertStillEmpty("after SetTaskEnabled on another task");
        }

        // ── value equality, which the assertions above rely on ──

        [Fact]
        public void TaskTargets_HasValueEquality_OverTheOrderedList()
        {
            Assert.Equal(TaskTargets.One("."), TaskTargets.One("."));
            Assert.Equal(TaskTargets.One("."), TaskTargets.Chosen(new[] { " . " }));
            Assert.Equal(TaskTargets.All(), TaskTargets.All());
            Assert.NotEqual(TaskTargets.Chosen(new[] { ServerA, ServerB }), TaskTargets.Chosen(new[] { ServerB, ServerA }));
            Assert.NotEqual(TaskTargets.All(), TaskTargets.Chosen(Array.Empty<string>()));
            Assert.Equal(TaskTargets.Chosen(new[] { ServerA, ServerB }).GetHashCode(),
                         TaskTargets.Chosen(new[] { ServerA, ServerB }).GetHashCode());
        }

        [Fact]
        public void TaskTargets_Chosen_TrimsDropsBlanksKeepsOrder_AndDedupesWithTheEnginesAliasPolicy()
        {
            var t = TaskTargets.Chosen(new[] { " " + ServerB + " ", "", "  ", @".\OLD2017", ServerA,
                                               $@"{Environment.MachineName}\OLD2017", "srvb\\inst" });
            Assert.Equal(new[] { ServerB, @".\OLD2017", ServerA }, t.Servers);
            Assert.Equal(TaskTargets.Chosen(Array.Empty<string>()), TaskTargets.One("   "));   // blank is empty, never All
        }

        private sealed class TempDir : IDisposable
        {
            public string Dir { get; } = Path.Combine(Path.GetTempPath(), "smt-storage-" + Guid.NewGuid().ToString("N"));
            public TempDir() => Directory.CreateDirectory(Dir);
            public void Dispose() { try { Directory.Delete(Dir, recursive: true); } catch { /* best effort */ } }
        }
    }
}
