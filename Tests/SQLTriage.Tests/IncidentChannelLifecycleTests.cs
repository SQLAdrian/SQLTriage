/* In the name of God, the Merciful, the Compassionate */

// -- A4, PagerDuty resolves its incident; ServiceNow updates one incident (lane bundle-alert-channels-and-sealed-secrets) --
//
// THE INVARIANT (I-A): an incident channel holds ONE incident per alert episode: opened once, updated by reminders (and by
// an escalation or a repeated opening), resolved by the resolved note. PagerDuty: every note of the episode carries the
// opening's dedup key, sqlhealth-{IncidentKey}-{instance} (R-H3: the alert's own name, never the [REMINDER]/[RESOLVED]
// label), and the resolved note sends event_action "resolve". ServiceNow, Option S (R-H4, stateless): every note of an
// episode first GETs the OPEN incident carrying the episode's correlation ID; found -> PATCH (work_notes; the resolved note
// adds state=6 and close_notes, and a 4xx there is retried ONCE as work_notes only and logged "left open for a person to
// close"); not found or the lookup failed -> an opening POSTs with that correlation ID, a reminder or resolved note sends
// nothing and logs why. A note with no episode (a task) POSTs as before with no correlation ID.
//
// WHAT IS REAL HERE. Every note is built by the engine's own factories (AlertEvaluationService.BuildEpisodeNotification,
// BuildEscalationNotification; ScheduledTaskEngine.BuildTaskCompletionNotification) and sent by the real dispatcher over
// the service's own HttpClient, repointed at a handler that models the ServiceNow table API (POST creates and returns a
// sys_id, GET by correlation_id^active=true finds the open one, PATCH state=6 closes it) and records every request.
// Behaviour against a REAL PagerDuty or ServiceNow is UNTESTED (none on this box).
// RED on the base: A4-3 (the resolved note sent no request to either channel). MUTANTS: M-A4a Opened-only ChannelTakes ->
// A4-2/A4-3 RED; M-A4b a ServiceNow reminder POSTs -> A4-2 RED; M-A4c the dedup key from the labelled AlertName -> A4-3
// RED; M-A4d a ServiceNow resolved note with no open incident POSTs -> A4-12 RED. Fix round 1: M-G1 no catch around a
// lookup that throws -> A4-13 RED; M-G4 no length check on the correlation ID -> A4-16 RED.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests
{
    public sealed class IncidentChannelLifecycleTests : IDisposable
    {
        private const string Server = @"A4-HOST\SQL1";
        private const string Snow = "https://a4-snow.example.invalid";
        private const string Table = Snow + "/api/now/table/incident";

        private readonly string _dir;
        private readonly FakeIncidentApis _apis = new();
        private readonly U3CapturingLogger<NotificationChannelService> _log = new();
        private readonly NotificationChannelService _channels;
        private readonly DateTime _t0 = new(2026, 11, 13, 6, 0, 7, DateTimeKind.Utc);

        public IncidentChannelLifecycleTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "a4-incident-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _channels = NewChannelService(_log);
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        /// <summary>A channel service over this test's store and fake APIs: a second one over the same store and APIs is
        /// the in-process model of a restart (A4-7), with nothing in memory shared.</summary>
        private NotificationChannelService NewChannelService(U3CapturingLogger<NotificationChannelService> log)
        {
            var templates = new AlertTemplateService(NullLogger<AlertTemplateService>.Instance, Path.Combine(_dir, "alert-templates.json"));
            var svc = new NotificationChannelService(log, templates);
            Repoint(svc, "_configFilePath", Path.Combine(_dir, "notification-channels.json"));
            Invoke(svc, "LoadConfig");
            Repoint(svc, "_httpClient", new HttpClient(_apis));
            Assert.Equal(StoreWriteOutcome.Saved, svc.UpdateConfig(new NotificationChannelConfig
            {
                PagerDuty = new PagerDutyChannelConfig { Enabled = true, RoutingKey = "a4-routing-key", MinimumSeverity = "info" },
                ServiceNow = new ServiceNowChannelConfig
                {
                    Enabled = true, InstanceUrl = Snow, Username = "svc_a4", Password = "not-a-real-password", Table = "incident",
                    MinimumSeverity = "info",
                },
            }));
            return svc;
        }

        // ── the producer's shapes ────────────────────────────────────────────────────────────────────────────────

        private static AlertDefinition Alert() => U3EngineHarness.Standard("a4_alert");

        private AlertState Episode(DateTime openedUtc, string severity = "Warning") => new()
        {
            AlertId = "a4_alert", AlertName = Alert().Name, ServerName = Server, Severity = severity, Message = "CPU is high.",
            FirstTriggered = openedUtc, LastTriggered = openedUtc, BasisKind = "FixedThreshold", ThresholdValue = 10, LastValue = 15,
        };

        private static AlertNotification Note(AlertState episode, AlertNotificationKind kind, DateTime nowUtc)
            => AlertEvaluationService.BuildEpisodeNotification(Alert(), episode, null, kind, nowUtc,
                kind == AlertNotificationKind.Reminder ? TimeSpan.FromMinutes(AlertCadence.ReminderMinutes) : null);

        private string K => $"sqlhealth-{Alert().Name}-{Server}";

        private async Task<IReadOnlyList<ChannelDispatchResult>> SendAsync(AlertNotification note, NotificationChannelService? via = null)
        {
            var results = await (via ?? _channels).DispatchAsync(note);
            Assert.Contains(results, r => r.Channel == ChannelNames.PagerDuty);
            Assert.Contains(results, r => r.Channel == ChannelNames.ServiceNow);
            return results;
        }

        private List<string> Logged(string fragment)
            => _log.All().Where(l => l.Contains(fragment, StringComparison.Ordinal)).ToList();

        // ── A4-1 .. A4-3: open, remind, resolve ──────────────────────────────────────────────────────────────────

        [Fact]
        public async Task A4_1_opened_triggersK_andCreatesOneIncidentWithTheEpisodesCorrelationId()
        {
            await SendAsync(Note(Episode(_t0), AlertNotificationKind.Opened, _t0));

            var pd = Assert.Single(_apis.PagerDuty);
            Assert.Equal(("trigger", K), pd);
            var create = Assert.Single(_apis.Snow, r => r.Method == "POST");
            Assert.Equal($"sqltriage-{Alert().Name}-{Server}-20261113060007", create.Json!.RootElement.GetProperty("correlation_id").GetString());
            Assert.Equal(new[] { "GET", "POST" }, _apis.Snow.Select(r => r.Method).ToArray());
        }

        [Fact]
        public async Task A4_2_aReminderAfterTheOpening_triggersK_andAddsAWorkNoteToTheSameIncident_neverASecond()
        {
            var episode = Episode(_t0);
            await SendAsync(Note(episode, AlertNotificationKind.Opened, _t0));
            _apis.Clear();

            await SendAsync(Note(episode, AlertNotificationKind.Reminder, _t0.AddHours(6)));

            Assert.Equal(new[] { ("trigger", K) }, _apis.PagerDuty.ToArray());
            Assert.DoesNotContain(_apis.Snow, r => r.Method == "POST");
            var patch = Assert.Single(_apis.Snow, r => r.Method == "PATCH");
            Assert.Equal(Table + "/SYS1", patch.Url);
            Assert.Equal(new[] { "work_notes" }, patch.Fields());
            Assert.Contains(AlertCadence.ReminderSubjectPrefix + Alert().Name, patch.Json!.RootElement.GetProperty("work_notes").GetString());
        }

        [Fact]
        public async Task A4_3_theResolvedNote_resolvesK_andResolvesTheSameIncident()
        {
            var episode = Episode(_t0);
            await SendAsync(Note(episode, AlertNotificationKind.Opened, _t0));
            _apis.Clear();

            await SendAsync(Note(episode, AlertNotificationKind.Resolved, _t0.AddHours(7)));

            Assert.Equal(new[] { ("resolve", K) }, _apis.PagerDuty.ToArray());     // never "sqlhealth-[RESOLVED] ..."
            Assert.DoesNotContain(_apis.Snow, r => r.Method == "POST");
            var patch = Assert.Single(_apis.Snow, r => r.Method == "PATCH");
            Assert.Equal(Table + "/SYS1", patch.Url);
            Assert.Equal(new[] { "close_notes", "state", "work_notes" }, patch.Fields());
            Assert.Equal("6", patch.Json!.RootElement.GetProperty("state").GetString());
            Assert.StartsWith("Cleared after 7 h. ", patch.Json.RootElement.GetProperty("close_notes").GetString());
            Assert.False(_apis.IsOpen("SYS1"));
        }

        // ── A4-4 .. A4-6, A4-12: refusals, nothing found, lookup failures ─────────────────────────────────────────

        [Fact]
        public async Task A4_4_aRefusedResolve_isRetriedOnceAsAWorkNote_andTheLogSaysItIsLeftOpen()
        {
            var episode = Episode(_t0);
            await SendAsync(Note(episode, AlertNotificationKind.Opened, _t0));
            _apis.Clear();
            _apis.RefuseClose = true;

            var results = await SendAsync(Note(episode, AlertNotificationKind.Resolved, _t0.AddHours(1)));

            var patches = _apis.Snow.Where(r => r.Method == "PATCH").ToList();
            Assert.Equal(2, patches.Count);
            Assert.Equal(new[] { "close_notes", "state", "work_notes" }, patches[0].Fields());
            Assert.Equal(new[] { "work_notes" }, patches[1].Fields());
            Assert.True(_apis.IsOpen("SYS1"));
            Assert.Contains("left open for a person to close", Assert.Single(Logged("refused to resolve")));
            Assert.True(results.Single(r => r.Channel == ChannelNames.ServiceNow).Success);
        }

        [Theory]
        [InlineData(AlertNotificationKind.Reminder)]
        [InlineData(AlertNotificationKind.Resolved)]
        public async Task A4_5_and_A4_12_noOpenIncident_aReminderOrResolvedNoteSendsNothing_andSaysSo(AlertNotificationKind kind)
        {
            await SendAsync(Note(Episode(_t0), kind, _t0.AddHours(6)));

            Assert.Equal(new[] { "GET" }, _apis.Snow.Select(r => r.Method).ToArray());
            Assert.Contains("SQLTriage never opens a new incident", Assert.Single(Logged("no open incident was found")));
            Assert.Equal(new[] { (kind == AlertNotificationKind.Resolved ? "resolve" : "trigger", K) }, _apis.PagerDuty.ToArray());
        }

        [Fact]
        public async Task A4_6_aFailedLookup_skipsAReminderWithAFailure_butAnOpeningStillCreatesItsIncident()
        {
            _apis.FailLookup = true;
            var episode = Episode(_t0);

            var reminder = await SendAsync(Note(episode, AlertNotificationKind.Reminder, _t0.AddHours(6)));
            Assert.Equal(new[] { "GET" }, _apis.Snow.Select(r => r.Method).ToArray());
            Assert.False(reminder.Single(r => r.Channel == ChannelNames.ServiceNow).Success);
            Assert.Single(Logged("no open incident was found"));

            _apis.Clear();
            var opened = await SendAsync(Note(episode, AlertNotificationKind.Opened, _t0));
            Assert.Equal(new[] { "GET", "POST" }, _apis.Snow.Select(r => r.Method).ToArray());   // an alert is never lost
            Assert.True(opened.Single(r => r.Channel == ChannelNames.ServiceNow).Success);
        }

        [Fact]
        public async Task A4_6_anUnparsableLookupAnswer_isNoIncidentFound()
        {
            _apis.GarbleLookup = true;
            await SendAsync(Note(Episode(_t0), AlertNotificationKind.Opened, _t0));
            Assert.Equal(new[] { "GET", "POST" }, _apis.Snow.Select(r => r.Method).ToArray());
        }

        // ── Fix round 1 (GATE-1), A4-13 .. A4-15: a lookup or an update that THROWS ───────────────────────────────
        // Before this round a lookup that threw (a reset connection, a name that does not resolve, the HttpClient timeout)
        // escaped into SendServiceNowAsync's outer catch, so an opening's incident was never created. MUTANT M-G1: remove
        // the catch around the lookup -> A4-13 RED.

        private const string Sentinel = "a4-13-sentinel-message";

        private static Exception Thrown(string type) => type switch
        {
            nameof(TaskCanceledException) => new TaskCanceledException(Sentinel),
            _ => new HttpRequestException(Sentinel),
        };

        [Theory]
        [InlineData(nameof(HttpRequestException))]
        [InlineData(nameof(TaskCanceledException))]
        public async Task A4_13_aLookupThatThrows_anOpeningStillCreatesItsIncidentWithTheCorrelationId(string type)
        {
            _apis.ThrowOnLookup = Thrown(type);

            var results = await SendAsync(Note(Episode(_t0), AlertNotificationKind.Opened, _t0));

            Assert.Equal(new[] { "GET", "POST" }, _apis.Snow.Select(r => r.Method).ToArray());   // an alert is never lost
            var create = _apis.Snow.Single(r => r.Method == "POST");
            Assert.Equal($"sqltriage-{Alert().Name}-{Server}-20261113060007", create.Json!.RootElement.GetProperty("correlation_id").GetString());
            var snow = results.Single(r => r.Channel == ChannelNames.ServiceNow);
            Assert.True(snow.Success, snow.Detail);
            Assert.Equal("Incident created.", snow.Detail);
            Assert.Contains(_log.At(LogLevel.Warning), l => l.Contains("lookup could not be completed (" + type + ")", StringComparison.Ordinal));
            Assert.DoesNotContain(_log.All(), l => l.Contains(Sentinel, StringComparison.Ordinal) || l.Contains("not-a-real-password", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(AlertNotificationKind.Reminder, nameof(HttpRequestException))]
        [InlineData(AlertNotificationKind.Reminder, nameof(TaskCanceledException))]
        [InlineData(AlertNotificationKind.Resolved, nameof(HttpRequestException))]
        [InlineData(AlertNotificationKind.Resolved, nameof(TaskCanceledException))]
        public async Task A4_14_aLookupThatThrows_aReminderOrResolvedNoteSendsNothingMore_andFails(AlertNotificationKind kind, string type)
        {
            _apis.ThrowOnLookup = Thrown(type);

            var results = await SendAsync(Note(Episode(_t0), kind, _t0.AddHours(6)));

            Assert.Equal(new[] { "GET" }, _apis.Snow.Select(r => r.Method).ToArray());
            var snow = results.Single(r => r.Channel == ChannelNames.ServiceNow);
            Assert.False(snow.Success);
            Assert.StartsWith($"Could not look up the open incident ({type})", snow.Detail);
            Assert.Contains(_log.At(LogLevel.Warning), l => l.Contains("no open incident was found", StringComparison.Ordinal) && l.Contains(type, StringComparison.Ordinal));
            Assert.DoesNotContain(_log.All(), l => l.Contains(Sentinel, StringComparison.Ordinal));
        }

        [Fact]
        public async Task A4_15_anUpdateThatThrows_isAFailedSend_asBefore()
        {
            var episode = Episode(_t0);
            await SendAsync(Note(episode, AlertNotificationKind.Opened, _t0));
            _apis.Clear();
            _apis.ThrowOnPatch = true;

            var results = await SendAsync(Note(episode, AlertNotificationKind.Resolved, _t0.AddHours(1)));

            Assert.Equal(new[] { "GET", "PATCH" }, _apis.Snow.Select(r => r.Method).ToArray());
            Assert.False(results.Single(r => r.Channel == ChannelNames.ServiceNow).Success);
            Assert.True(_apis.IsOpen("SYS1"));
        }

        // ── Fix round 1 (GATE-4), A4-16, A4-17: the correlation ID fits ServiceNow's field ──────────────────────────
        // MUTANT M-G4: drop the length check -> A4-16 RED.

        [Fact]
        public async Task A4_16_aLongAlertNameOnALongInstance_isSentAsAHashedIdOfAtMost100Characters_theSameOnEveryNote()
        {
            var alert = U3EngineHarness.Standard("a4_long");
            alert.Name = "A4 long alert " + new string('n', 66);
            var server = "a4-" + new string('h', 36) + ".corp.example.invalid";
            Assert.Equal(80, alert.Name.Length);
            Assert.Equal(60, server.Length);
            var episode = new AlertState
            {
                AlertId = alert.Id, AlertName = alert.Name, ServerName = server, Severity = "Warning", Message = "CPU is high.",
                FirstTriggered = _t0, LastTriggered = _t0, BasisKind = "FixedThreshold", ThresholdValue = 10, LastValue = 15,
            };
            AlertNotification LongNote(AlertNotificationKind kind, DateTime nowUtc)
                => AlertEvaluationService.BuildEpisodeNotification(alert, episode, null, kind, nowUtc,
                    kind == AlertNotificationKind.Reminder ? TimeSpan.FromMinutes(AlertCadence.ReminderMinutes) : null);

            await SendAsync(LongNote(AlertNotificationKind.Opened, _t0));
            await SendAsync(LongNote(AlertNotificationKind.Reminder, _t0.AddHours(6)));
            await SendAsync(LongNote(AlertNotificationKind.Resolved, _t0.AddHours(7)));

            var raw = $"sqltriage-{alert.Name}-{server}-20261113060007";
            Assert.True(raw.Length > NotificationChannelService.ServiceNowCorrelationIdMax);
            var expected = "sqltriage-h-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..40].ToLowerInvariant();
            Assert.Equal(52, expected.Length);
            var create = Assert.Single(_apis.Snow, r => r.Method == "POST");
            var sent = create.Json!.RootElement.GetProperty("correlation_id").GetString()!;
            Assert.True(sent.Length <= 100, $"the correlation ID sent is {sent.Length} characters: {sent}");
            Assert.Equal(expected, sent);
            var looked = _apis.Snow.Where(r => r.Method == "GET").Select(r => FakeIncidentApis.LookupCorrelation(r.Url)).ToArray();
            Assert.Equal(new[] { expected, expected, expected }, looked);
            Assert.Equal(new[] { Table + "/SYS1", Table + "/SYS1" }, _apis.Snow.Where(r => r.Method == "PATCH").Select(r => r.Url).ToArray());
            Assert.False(_apis.IsOpen("SYS1"));
        }

        [Fact]
        public void A4_17_aShortAlertNameAndInstance_keepTheRawCorrelationId()
        {
            var id = NotificationChannelService.ServiceNowCorrelationId(Note(Episode(_t0), AlertNotificationKind.Opened, _t0));
            Assert.Equal($"sqltriage-{Alert().Name}-{Server}-20261113060007", id);
        }

        // ── A4-7, A4-8: a restart, and two episodes in turn ──────────────────────────────────────────────────────

        [Fact]
        public async Task A4_7_aRestartBetweenOpeningAndResolve_stillResolvesTheSameIncident()
        {
            // The episode's opening instant is what the alert history row carries across a restart (FirstTriggered, "o").
            await SendAsync(Note(Episode(_t0), AlertNotificationKind.Opened, _t0));
            _apis.Clear();

            var restarted = NewChannelService(new U3CapturingLogger<NotificationChannelService>());
            await SendAsync(Note(Episode(_t0), AlertNotificationKind.Resolved, _t0.AddHours(2)), restarted);

            Assert.Equal(new[] { ("resolve", K) }, _apis.PagerDuty.ToArray());
            Assert.Equal(Table + "/SYS1", Assert.Single(_apis.Snow, r => r.Method == "PATCH").Url);
            Assert.False(_apis.IsOpen("SYS1"));
        }

        [Fact]
        public async Task A4_8_twoEpisodesInTurn_neverMixTheirIncidents()
        {
            var first = Episode(_t0);
            await SendAsync(Note(first, AlertNotificationKind.Opened, _t0));
            await SendAsync(Note(first, AlertNotificationKind.Resolved, _t0.AddHours(1)));
            var second = Episode(_t0.AddHours(3));
            await SendAsync(Note(second, AlertNotificationKind.Opened, second.FirstTriggered));
            await SendAsync(Note(second, AlertNotificationKind.Reminder, second.FirstTriggered.AddHours(6)));

            Assert.Equal(new[] { ("trigger", K), ("resolve", K), ("trigger", K), ("trigger", K) }, _apis.PagerDuty.ToArray());
            var writes = _apis.Snow.Where(r => r.Method != "GET").Select(r => r.Method + " " + r.Url).ToArray();
            Assert.Equal(new[] { "POST " + Table, "PATCH " + Table + "/SYS1", "POST " + Table, "PATCH " + Table + "/SYS2" }, writes);
        }

        // ── A4-9 .. A4-11: an escalation, an opening again, a task ───────────────────────────────────────────────

        [Fact]
        public async Task A4_9_anEscalationOfAnOpenEpisode_triggersK_andAddsAWorkNote()
        {
            var episode = Episode(_t0);
            await SendAsync(Note(episode, AlertNotificationKind.Opened, _t0));
            _apis.Clear();

            await SendAsync(AlertEvaluationService.BuildEscalationNotification(Alert(), episode, "ESCALATED: still high.", null));

            Assert.Equal(new[] { ("trigger", K) }, _apis.PagerDuty.ToArray());
            Assert.DoesNotContain(_apis.Snow, r => r.Method == "POST");
            Assert.Equal(new[] { "work_notes" }, Assert.Single(_apis.Snow, r => r.Method == "PATCH").Fields());
        }

        [Fact]
        public async Task A4_10_anOpeningAgainInAnOpenEpisode_severityRose_triggersK_andAddsAWorkNote()
        {
            var episode = Episode(_t0);
            await SendAsync(Note(episode, AlertNotificationKind.Opened, _t0));
            _apis.Clear();

            episode.Severity = "Critical";
            episode.LastTriggered = _t0.AddMinutes(20);
            await SendAsync(Note(episode, AlertNotificationKind.Opened, episode.LastTriggered));

            Assert.Equal(new[] { ("trigger", K) }, _apis.PagerDuty.ToArray());
            Assert.DoesNotContain(_apis.Snow, r => r.Method == "POST");
            Assert.Equal(new[] { "work_notes" }, Assert.Single(_apis.Snow, r => r.Method == "PATCH").Fields());
        }

        [Fact]
        public async Task A4_11_aTaskNote_triggersUnderItsOwnKey_andCreatesWithNoCorrelationId()
        {
            await SendAsync(ScheduledTaskEngine.BuildTaskCompletionNotification("nightly-query", "task-1", Server, 3, 0.5));

            Assert.Equal(new[] { ("trigger", $"sqlhealth-Scheduled Task: nightly-query-{Server}") }, _apis.PagerDuty.ToArray());
            var create = Assert.Single(_apis.Snow);
            Assert.Equal("POST", create.Method);
            Assert.False(create.Json!.RootElement.TryGetProperty("correlation_id", out _));
        }

        // ── R-H3: LabelForDispatch copies every property it does not reword ──────────────────────────────────────

        [Fact]
        public void LabelForDispatch_copiesEveryPropertyButTheTwoItRewords()
        {
            var note = new AlertNotification();
            var settable = typeof(AlertNotification).GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(p => p.SetMethod is { IsPublic: true }).ToList();
            Assert.Contains(settable, p => p.Name == nameof(AlertNotification.EpisodeOpenedAtUtc));   // the walk sees the model
            foreach (var p in settable) p.SetValue(note, Sample(p.PropertyType, p.Name));
            note.Kind = AlertNotificationKind.Reminder;     // an opening is returned as it is; a reminder is rebuilt

            var labelled = AlertCadence.LabelForDispatch(note);
            Assert.NotSame(note, labelled);

            var lost = settable.Where(p => p.Name is not (nameof(AlertNotification.AlertName) or nameof(AlertNotification.Message)))
                .Where(p => !Equals(p.GetValue(note), p.GetValue(labelled))).Select(p => p.Name).ToList();
            Assert.True(lost.Count == 0, "LabelForDispatch drops: " + string.Join(", ", lost)
                + ". WHAT TO CHECK: AlertCadence.LabelForDispatch rebuilds the note field by field; copy the new property there.");
        }

        /// <summary>A value of this type that is not its default, so a dropped copy shows. A type with a constructor (a
        /// record) is built from samples of its parameters.</summary>
        private static object? Sample(Type t, string name)
        {
            var u = Nullable.GetUnderlyingType(t) ?? t;
            if (u == typeof(string)) return "sample-" + name;
            if (u == typeof(bool)) return true;
            if (u == typeof(int)) return 7;
            if (u == typeof(double)) return 1.5;
            if (u == typeof(DateTime)) return new DateTime(2026, 11, 13, 1, 2, 3, DateTimeKind.Utc);
            if (u == typeof(TimeSpan)) return TimeSpan.FromMinutes(5);
            if (u.IsEnum) return Enum.GetValues(u).GetValue(Enum.GetValues(u).Length - 1);
            var ctor = u.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
            return ctor.Invoke(ctor.GetParameters().Select(p => Sample(p.ParameterType, p.Name ?? "")).ToArray());
        }

        // ── harness ──────────────────────────────────────────────────────────────────────────────────────────────

        private static void Repoint(object target, string field, object value)
        {
            var f = target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(f);
            f!.SetValue(target, value);
        }

        private static void Invoke(object target, string method)
        {
            var m = target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(m);
            m!.Invoke(target, null);
        }

        internal sealed record SnowRequest(string Method, string Url, JsonDocument? Json)
        {
            public string[] Fields() => Json!.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        }

        /// <summary>PagerDuty's events endpoint (records each event's action and dedup key) and a model of the ServiceNow
        /// table API: POST creates an open incident SYS1, SYS2, ... keyed by its correlation_id; GET with
        /// <c>correlation_id=X^active=true</c> answers the open one, or an empty result; PATCH with state 6 closes it
        /// (refused 403 when <see cref="RefuseClose"/>). Nothing reaches the network.</summary>
        private sealed class FakeIncidentApis : HttpMessageHandler
        {
            private readonly object _gate = new();
            private readonly List<(string Action, string Key)> _pd = new();
            private readonly List<SnowRequest> _snow = new();
            private readonly Dictionary<string, (string? Correlation, bool Open)> _incidents = new(StringComparer.Ordinal);

            public bool RefuseClose { get; set; }
            public bool FailLookup { get; set; }
            public bool GarbleLookup { get; set; }
            /// <summary>Thrown by every lookup GET (recorded first), as a reset connection or a timeout would.</summary>
            public Exception? ThrowOnLookup { get; set; }
            /// <summary>Every PATCH (recorded first) throws HttpRequestException.</summary>
            public bool ThrowOnPatch { get; set; }

            /// <summary>The correlation ID a lookup GET asks for.</summary>
            public static string LookupCorrelation(string url)
            {
                var query = Uri.UnescapeDataString(Regex.Match(url, @"sysparm_query=([^&]*)").Groups[1].Value);
                var m = Regex.Match(query, @"^correlation_id=(.*)\^active=true$");
                Assert.True(m.Success, "unexpected lookup query: " + query);
                return m.Groups[1].Value;
            }

            public List<(string Action, string Key)> PagerDuty { get { lock (_gate) return _pd.ToList(); } }
            public List<SnowRequest> Snow { get { lock (_gate) return _snow.ToList(); } }
            public bool IsOpen(string sysId) { lock (_gate) return _incidents[sysId].Open; }
            public void Clear() { lock (_gate) { _pd.Clear(); _snow.Clear(); } }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var url = request.RequestUri!.ToString();
                var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
                lock (_gate)
                {
                    if (url.StartsWith("https://events.pagerduty.com/", StringComparison.Ordinal))
                    {
                        using var pd = JsonDocument.Parse(body!);
                        _pd.Add((pd.RootElement.GetProperty("event_action").GetString()!, pd.RootElement.GetProperty("dedup_key").GetString()!));
                        return Answer(HttpStatusCode.Accepted, "{\"status\":\"success\"}");
                    }

                    var json = body is null ? null : JsonDocument.Parse(body);
                    _snow.Add(new SnowRequest(request.Method.Method, url, json));
                    if (request.Method == HttpMethod.Get && ThrowOnLookup is { } thrown) throw thrown;
                    if (request.Method == HttpMethod.Patch && ThrowOnPatch) throw new HttpRequestException("a4-15: the connection was reset");
                    if (request.Method == HttpMethod.Post)
                    {
                        var sysId = "SYS" + (_incidents.Count + 1);
                        var correlation = json!.RootElement.TryGetProperty("correlation_id", out var c) ? c.GetString() : null;
                        _incidents[sysId] = (correlation, true);
                        return Answer(HttpStatusCode.Created, "{\"result\":{\"sys_id\":\"" + sysId + "\",\"number\":\"INC00" + _incidents.Count + "\"}}");
                    }
                    if (request.Method == HttpMethod.Get)
                    {
                        if (FailLookup) return Answer(HttpStatusCode.InternalServerError, "{\"error\":{\"message\":\"boom\"}}");
                        if (GarbleLookup) return Answer(HttpStatusCode.OK, "<html>not the table API</html>");
                        var query = Uri.UnescapeDataString(Regex.Match(url, @"sysparm_query=([^&]*)").Groups[1].Value);
                        var m = Regex.Match(query, @"^correlation_id=(.*)\^active=true$");
                        Assert.True(m.Success, "unexpected lookup query: " + query);
                        var open = _incidents.Where(i => i.Value.Open && i.Value.Correlation == m.Groups[1].Value).Select(i => i.Key).ToList();
                        return Answer(HttpStatusCode.OK, "{\"result\":[" + string.Join(",", open.Take(1).Select(id => "{\"sys_id\":\"" + id + "\"}")) + "]}");
                    }
                    if (request.Method == HttpMethod.Patch)
                    {
                        var sysId = url[(url.LastIndexOf('/') + 1)..];
                        if (!_incidents.ContainsKey(sysId)) return Answer(HttpStatusCode.NotFound, "{}");
                        if (json!.RootElement.TryGetProperty("state", out var state))
                        {
                            if (RefuseClose) return Answer(HttpStatusCode.Forbidden, "{\"error\":{\"message\":\"close refused\"}}");
                            if (state.GetString() == "6") _incidents[sysId] = (_incidents[sysId].Correlation, false);
                        }
                        return Answer(HttpStatusCode.OK, "{\"result\":{\"sys_id\":\"" + sysId + "\"}}");
                    }
                    return Answer(HttpStatusCode.MethodNotAllowed, "{}");
                }
            }

            private static HttpResponseMessage Answer(HttpStatusCode code, string body)
                => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
