/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>Outcome of a single channel's delivery attempt for one alert dispatch. #68 LEG 1 —
    /// every Send*Async now returns one of these instead of swallowing the result.</summary>
    public sealed record ChannelDispatchResult(string Channel, bool Success, string Detail);

    /// <summary>
    /// THE CHANNEL NAMES, in ONE place, because two things depend on them agreeing and they used to
    /// be seven unrelated string literals.
    ///
    /// <para>(1) Every <c>Send*Async</c> stamps its <see cref="ChannelDispatchResult.Channel"/> from
    /// here, and (2) <see cref="NotificationChannelService.ChannelAdmittedByRouting"/> matches an
    /// operator's channel pick against them, case-insensitively. The picker list built by
    /// <c>Pages/Alerts.razor</c>'s <c>LoadEnabledChannels</c> stores the LOWERCASED form of each of these as its option
    /// value ("pagerduty", "servicenow", ...), so the case-insensitive match is not a convenience —
    /// it is the whole reason a pick resolves at all.</para>
    ///
    /// <para><b>THE INVARIANT:</b> <i>every channel id the operator picker offers must select
    /// exactly one channel here.</i> A picker key matching nothing would send the alert on the
    /// global route with a Warning instead of where the operator asked (ARW-D2=A, 2026-09-25), so
    /// the pick would be ignored every time. That is pinned FROM THE SOURCE — the census reads the keys out of
    /// <c>Pages/Alerts.razor</c> and the names out of this file, and dispatches with each key to
    /// count what it selects: <c>EscalationChannelRoutingTests.EveryChannelIdThePickerOffers_selectsExactlyOneChannel</c>
    /// in <c>Tests/SQLTriage.Tests/EscalationChannelRoutingTests.cs</c>. Add an eighth channel, or
    /// rename one, without updating both ends and that test goes red naming the orphan.</para>
    /// </summary>
    internal static class ChannelNames
    {
        public const string Smtp = "SMTP";
        public const string Teams = "Teams";
        public const string Slack = "Slack";
        public const string Webhook = "Webhook";
        public const string PagerDuty = "PagerDuty";
        public const string ServiceNow = "ServiceNow";
        public const string WhatsApp = "WhatsApp";

        /// <summary>Every channel this service can dispatch to. The census enumerates THIS, so a new
        /// channel that is not added here is a channel the picker can never route to.</summary>
        public static readonly IReadOnlyList<string> All =
            new[] { Smtp, Teams, Slack, Webhook, PagerDuty, ServiceNow, WhatsApp };
    }

    /// <summary>Last-known delivery outcome for a channel — drives the delivery-health strip on the
    /// Alerting Config page so a broken channel is VISIBLE, not just logged. #68 LEG 1.</summary>
    public sealed record ChannelDeliveryHealth(string Channel, bool LastSuccess, string LastDetail, DateTime LastAttemptUtc);

    /// <summary>Where a notification goes, as <see cref="NotificationChannelService.RouteVerdict"/> reads it from the one
    /// routing judgement (INV-E2; lane bundle-alert-channels-and-sealed-secrets A1, ruling R-H1). Guard:
    /// NowhereToGoRoutingBannerTests.</summary>
    internal enum NowhereVerdict
    {
        Reaches,
        OperatorExcluded,
        NoChannelOn,
        SmtpOnlyEmailNotWanted,
    }

    // BM:NotificationChannelService.Class — dispatches alerts via SMTP, Teams, Slack, webhook
    /// <summary>
    /// Dispatches alert notifications via configured outbound channels (SMTP email, Teams webhook).
    /// Configuration is persisted to Config/notification-channels.json with credentials encrypted
    /// via CredentialProtector.
    /// </summary>
    public class NotificationChannelService
    {
        private readonly ILogger<NotificationChannelService> _logger;
        private readonly AlertTemplateService _templates;
        private readonly string _configFilePath;
        private readonly object _lock = new();
        private NotificationChannelConfig _config = new();
        private readonly HttpClient _httpClient;
        private static readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

        /// <summary>
        /// How notification-channels.json came off disk, and the reason this store is guarded at
        /// the same grade as rbac-users.json rather than at the grade of a preferences file.
        ///
        /// <para>Every credential this install uses to reach the outside world on an alert lives in
        /// exactly one place — here: the SMTP password, the Teams / Slack / generic webhook URLs
        /// (a webhook URL IS the credential), the generic webhook auth token, the PagerDuty routing
        /// key, the ServiceNow username and password, the WhatsApp access token. They are wrapped
        /// by CredentialProtector, so nothing else on the box holds a copy and nothing can rebuild
        /// them; recovering them means going back to seven external systems and, for several,
        /// issuing NEW ones because the old value is not retrievable from them either.</para>
        ///
        /// <para>A damaged file deserialises to <see cref="NotificationChannelConfig"/> defaults —
        /// every channel Enabled=false, every secret blank — which is byte-identical to an install
        /// where nobody has configured alerting yet. The next save writes that over the file. It
        /// does not need an operator on the credentials page to happen: <see cref="UpdateAlertWindows"/>
        /// touches ONE field and persists the whole object, so "start maintenance mode for 30
        /// minutes" is enough to delete every credential on the install.</para>
        /// </summary>
        private ConfigLoadOutcome _load = ConfigLoadOutcome.Missing;

        /// <summary>The <c>.rejected-</c> copy taken at load, or null. Feeds the recovery register.</summary>
        private string? _quarantine;

        /// <summary>
        /// True when notification-channels.json exists and did not load — so <see cref="Config"/> is
        /// defaults, every channel reads as OFF whatever the operator configured, and this install
        /// is not delivering alerts it believes it is delivering.
        /// </summary>
        public bool IsStoreDamaged
        {
            get { lock (_lock) return _load is ConfigLoadOutcome.Unreadable or ConfigLoadOutcome.Empty; }
        }

        /// <summary>What to do about it. The ONE register — never a locally written sentence.</summary>
        public string DescribeStoreRecovery()
        {
            lock (_lock) return ConfigFileHelper.DescribeStoreRecovery(_load, _quarantine);
        }

        // #68 LEG 1: last delivery outcome per channel, keyed by channel name (e.g. "SMTP", "Teams").
        // Populated on every DispatchAsync call regardless of caller, and by SendTaskEmailAsync (a scheduled
        // task's ticked email) — a channel that's currently broken stays visibly broken here until its next
        // successful dispatch.
        private readonly ConcurrentDictionary<string, ChannelDeliveryHealth> _deliveryHealth = new(StringComparer.OrdinalIgnoreCase);

        public NotificationChannelConfig Config
        {
            get { lock (_lock) return _config; }
        }

        /// <summary>Snapshot of the last dispatch outcome for every channel that has attempted a
        /// delivery. Empty until the first alert fires. #68 LEG 1.</summary>
        public IReadOnlyCollection<ChannelDeliveryHealth> DeliveryHealth =>
            _deliveryHealth.Values.OrderBy(h => h.Channel, StringComparer.OrdinalIgnoreCase).ToList();

        public event Action? OnConfigChanged;

        public NotificationChannelService(ILogger<NotificationChannelService> logger, AlertTemplateService templates)
        {
            _logger = logger;
            _templates = templates;
            _configFilePath = Path.Combine(AppContext.BaseDirectory, "Config", "notification-channels.json");
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            LoadConfig();
        }

        // ──────────────── Configuration ────────────────

        /// <summary>
        /// Replaces the whole channel configuration. REFUSED when the store exists and did not
        /// load — see <see cref="_load"/> for what that write would destroy.
        ///
        /// <para>Returns rather than throws, and a caller that ignores the result still gets the
        /// safe behaviour; the return exists so the page can stop saying "Configuration saved."
        /// over a write that did not happen.</para>
        /// </summary>
        public StoreWriteOutcome UpdateConfig(NotificationChannelConfig config,
                                              StoreWriteIntent intent = StoreWriteIntent.FromLoadedStore)
        {
            lock (_lock)
            {
                // Checked before _config is replaced, so a refusal leaves this service reporting
                // the same channels it reported a moment ago.
                if (ConfigFileHelper.WouldOverwriteUnreadStore(_load, intent))
                    return RefuseWrite();

                var previous = _config;
                _config = config;
                var written = SaveConfig(intent);
                if (written != StoreWriteOutcome.Saved)
                {
                    _config = previous;
                    return written;
                }
            }
            OnConfigChanged?.Invoke();
            return StoreWriteOutcome.Saved;
        }

        /// <summary>
        /// Persists only the alert-window config without touching channel credentials — as far as
        /// the CALLER is concerned. The file is written whole, so on a damaged store this one-field
        /// update is the cheapest path to deleting every credential in it, and it is guarded
        /// identically. Maintenance mode is one click on a page an operator uses in an incident.
        /// </summary>
        public StoreWriteOutcome UpdateAlertWindows(AlertWindowConfig windows,
                                                    StoreWriteIntent intent = StoreWriteIntent.FromLoadedStore)
        {
            lock (_lock)
            {
                if (ConfigFileHelper.WouldOverwriteUnreadStore(_load, intent))
                    return RefuseWrite();

                var previous = _config.AlertWindows;
                _config.AlertWindows = windows;
                var written = SaveConfig(intent);
                if (written != StoreWriteOutcome.Saved)
                {
                    _config.AlertWindows = previous;
                    return written;
                }
            }
            OnConfigChanged?.Invoke();
            return StoreWriteOutcome.Saved;
        }

        /// <summary>Logs the refusal, naming what it protected, and hands back the outcome. Caller holds the lock.</summary>
        private StoreWriteOutcome RefuseWrite()
        {
            _logger.LogWarning(
                "[Notifications] Refused to write {Path}: it exists and did not load ({Outcome}), so the channel "
                + "configuration in memory is built-in defaults — every channel off, every credential blank — and "
                + "writing it would delete this install's SMTP, Teams, Slack, webhook, PagerDuty, ServiceNow and "
                + "WhatsApp settings. The file is unchanged. {Recovery}",
                _configFilePath, _load, ConfigFileHelper.DescribeStoreRecovery(_load, _quarantine));
            return StoreWriteOutcome.RefusedStoreUnreadable;
        }

        /// <summary>Returns the current alert window config (thread-safe snapshot).</summary>
        public AlertWindowConfig GetAlertWindows()
        {
            lock (_lock) return _config.AlertWindows;
        }

        private void LoadConfig()
        {
            try
            {
                // The REPORTING overload. "Nobody has configured alerting" and "this install's
                // alerting configuration did not parse" are the same object out of the plain one,
                // and they are opposite facts about whether the silence below is expected.
                _config = ConfigFileHelper.Load<NotificationChannelConfig>(_configFilePath, null, out _load, out _quarantine);
                _logger.LogInformation("Loaded notification channel config: SMTP={SmtpEnabled}, Teams={TeamsEnabled}, Slack={SlackEnabled}, Webhook={WebhookEnabled}, PagerDuty={PagerDutyEnabled}, ServiceNow={ServiceNowEnabled}, WhatsApp={WhatsAppEnabled} (store: {Outcome})",
                    _config.Smtp.Enabled, _config.TeamsWebhook.Enabled, _config.Slack.Enabled,
                    _config.Webhook.Enabled, _config.PagerDuty.Enabled, _config.ServiceNow.Enabled, _config.WhatsApp.Enabled, _load);

                if (_load is ConfigLoadOutcome.Unreadable or ConfigLoadOutcome.Empty)
                    _logger.LogError(
                        "[Notifications] {Path} exists and did not load ({Outcome}). EVERY alert channel is off for "
                        + "this process and no notification will be delivered, whatever the file says — this install "
                        + "is silently not alerting. Writes to the file are refused until it is repaired. {Recovery}",
                        _configFilePath, _load, ConfigFileHelper.DescribeStoreRecovery(_load, _quarantine));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load notification channel config");
                _config = new();
                _load = ConfigLoadOutcome.Unreadable;
            }

            // I-S (S2): a secret left in plain text on disk (put there by hand, or by a build that did not seal
            // that field) is sealed at the first clean load, not at the next save someone happens to make.
            // StoredSecretResealAtLoadTests.
            if (_load == ConfigLoadOutcome.Loaded)
                ResealStoredSecretsOnceAtLoad();
        }

        /// <summary>Set once this store has ATTEMPTED its load-time re-seal (the service is a singleton: once per process).</summary>
        private int _resealAttempted;

        /// <summary>
        /// The load-time re-seal through the ONE shared shape, <see cref="StoredSecretSealer.ResealAtLoad{T}"/>: a deep
        /// copy is sealed, checked, swapped in and written through <see cref="SaveConfig"/> (this store's chokepoint and
        /// its refusal rules); a refused or failed write puts the previous config back. Logs name the store and the
        /// fields, never a value. Pinned by StoredSecretResealAtLoadTests.
        /// </summary>
        private void ResealStoredSecretsOnceAtLoad()
        {
            StoredSecretSealer.ResealAtLoad(ref _resealAttempted, _config,
                loaded => JsonSerializer.Deserialize<NotificationChannelConfig>(JsonSerializer.Serialize(loaded, _jsonOptions), _jsonOptions)!,
                CommitResealedConfig, _logger, "Notifications", _configFilePath);
        }

        private bool CommitResealedConfig(NotificationChannelConfig sealedCopy)
        {
            lock (_lock)
            {
                var previous = _config;
                _config = sealedCopy;
                if (SaveConfig(StoreWriteIntent.FromLoadedStore) == StoreWriteOutcome.Saved) return true;
                _config = previous;
                return false;
            }
        }

        /// <summary>
        /// The write chokepoint. Intent is REQUIRED so a future mutator cannot reach the disk
        /// without saying which kind of write it is — it will not compile. Returns
        /// <see cref="StoreWriteOutcome.Saved"/> only when the file was written.
        ///
        /// <para><b>A credential that cannot be protected stops the write</b> (lane sweep2-sec1).
        /// <see cref="StoredSecretSealer.Seal"/> lets <see cref="CredentialProtectionException"/> through, so the
        /// file is not opened and keeps every value it had; the answer is
        /// <see cref="StoreWriteOutcome.RefusedValueNotProtectable"/>, which AlertingConfig shows. Until
        /// then Encrypt returned "" on a total failure and this method wrote "" over the secret.</para>
        /// </summary>
        private StoreWriteOutcome SaveConfig(StoreWriteIntent intent)
        {
            // Second statement of the same guard, on purpose: the mutators check it before touching
            // _config so a refusal leaves the service coherent, and this one is the guarantee that
            // holds for whatever calls SaveConfig next, written by whoever writes it.
            if (ConfigFileHelper.WouldOverwriteUnreadStore(_load, intent))
            {
                _logger.LogWarning("[Notifications] Refused to write {Path} over an unreadable store ({Outcome})",
                    _configFilePath, _load);
                return StoreWriteOutcome.WriteFailed;
            }

            try
            {
                // I-S: every [StoredSecret] field of the model is sealed here, whoever filled it (the page, a
                // test, the REST API, a load-time re-seal), so no caller can store one in plain text. The field
                // set is the model's marks, never a hand list: the nine hand-listed calls this replaced missed
                // Smtp.ClientSecret and Webhook.CustomHeaders. A value that cannot be protected throws out of
                // the sealer before the file is touched. StoredSecretCensusTests.
                StoredSecretSealer.Seal(_config, _logger, "Notifications", _configFilePath);

                _config.LastModified = DateTime.Now;
                ConfigFileHelper.Save(_configFilePath, _config, _jsonOptions);

                // The file on disk is now this object, written whole — so an operator who repaired a
                // damaged store by re-entering the credentials gets writes back without a restart.
                // NOT set when the write throws: the damage is still there and must keep refusing.
                _load = ConfigLoadOutcome.Loaded;
                _quarantine = null;
                _logger.LogInformation("Saved notification channel config");
                return StoreWriteOutcome.Saved;
            }
            catch (CredentialProtectionException)
            {
                // The sealer already logged the field. Nothing reached the file.
                _logger.LogWarning(
                    "[Notifications] Did not write {Path}: a value in it could not be encrypted on this machine, so "
                    + "nothing was written and the file keeps the values it had.", _configFilePath);
                return StoreWriteOutcome.RefusedValueNotProtectable;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save notification channel config");
                return StoreWriteOutcome.WriteFailed;
            }
        }

        // ──────────────── Dispatch ────────────────

        /// <summary>
        /// THE ROUTING RULE, and it is one line of semantics that must not be "improved":
        /// <b>a blank pick means EVERY channel, not NO channel.</b>
        ///
        /// <para>The pick this reads comes from <see cref="AlertRouting"/>, which reads
        /// <c>AlertDefinition.PrimaryChannel</c> and <c>AlertDefinition.EscalationChannel</c>, and all
        /// 80 shipped alerts carry <c>null</c> in both (verified by parsing
        /// Config/alert-definitions.json). So the null/empty/whitespace case is the path EVERY
        /// existing definition takes. Reading it as "no channel selected" would route every
        /// notification on every alert to nowhere, invisibly - a worse defect than the unwired
        /// picker it replaced. Pinned by
        /// <c>EscalationChannelRoutingTests.NullEmptyAndWhitespace_stillFanOutToEveryChannel_theFailClosedTrap</c>.</para>
        ///
        /// <para>Matching is case-insensitive on purpose: the picker stores lowercase keys
        /// ("pagerduty") and the dispatch results carry display names ("PagerDuty"). See
        /// <see cref="ChannelNames"/> for the census that keeps those two ends in agreement.</para>
        /// </summary>
        internal static bool ChannelAdmittedByRouting(string channelName, string? restrictToChannelId)
            => string.IsNullOrWhiteSpace(restrictToChannelId)
               || string.Equals(channelName, restrictToChannelId.Trim(), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// THE EMAIL RULE (ARW-D3=A, ruled 2026-09-25: "each means what it says"). Email is admitted
        /// when the alert's "Send email on trigger" tick is set, whatever the pick; and a pick of
        /// Email (SMTP) means email IS the route, so it emails even with the tick clear. A pick of any
        /// other channel never suppresses a ticked email. <paramref name="deliveringPick"/> is the
        /// pick AFTER the pick-failure fallback in <see cref="DispatchAsync"/> (null = blank route).
        /// Pinned by <c>EscalationChannelRoutingTests.TheEmailTickAndTheSmtpPick_eachMeanWhatTheirCaptionSays</c>.
        /// </summary>
        internal static bool EmailWanted(bool sendEmailTicked, string? deliveringPick)
            => sendEmailTicked
               || (!string.IsNullOrWhiteSpace(deliveringPick) && ChannelAdmittedByRouting(ChannelNames.Smtp, deliveringPick));

        /// <summary>
        /// One row per dispatch channel: its name, whether it is on, its minimum severity and its
        /// sender, in the order the fan-out has always used. BOTH halves of the routing decision read
        /// this one table - the pick check ("can the picked channel deliver?") and the fan-out ("is
        /// this channel selected?") - so the two cannot disagree about a channel. Every name here is
        /// a <see cref="ChannelNames"/> constant.
        /// </summary>
        private (string Name, bool Enabled, string MinimumSeverity, Func<AlertNotification, Task<ChannelDispatchResult>> Send)[]
            DispatchChannels(NotificationChannelConfig cfg) => new (string, bool, string, Func<AlertNotification, Task<ChannelDispatchResult>>)[]
        {
            (ChannelNames.Smtp,       cfg.Smtp.Enabled,         cfg.Smtp.MinimumSeverity,         SendEmailAsync),
            (ChannelNames.Teams,      cfg.TeamsWebhook.Enabled, cfg.TeamsWebhook.MinimumSeverity, SendTeamsAsync),
            (ChannelNames.Slack,      cfg.Slack.Enabled,        cfg.Slack.MinimumSeverity,        SendSlackAsync),
            (ChannelNames.Webhook,    cfg.Webhook.Enabled,      cfg.Webhook.MinimumSeverity,      SendWebhookAsync),
            (ChannelNames.PagerDuty,  cfg.PagerDuty.Enabled,    cfg.PagerDuty.MinimumSeverity,    SendPagerDutyAsync),
            (ChannelNames.ServiceNow, cfg.ServiceNow.Enabled,   cfg.ServiceNow.MinimumSeverity,   SendServiceNowAsync),
            (ChannelNames.WhatsApp,   cfg.WhatsApp.Enabled,     cfg.WhatsApp.MinimumSeverity,     SendWhatsAppAsync),
        };

        /// <summary>
        /// THE ONE ROUTING JUDGEMENT (INV-E2; lane bundle-alert-channels-and-sealed-secrets A1, ruling R-H2): the channel rows
        /// a notification of this severity, email wish (the notification's <c>SendEmail</c>), RAW pick (before the fallback)
        /// and kind is admitted to. <see cref="DispatchAsync"/> sends to exactly these rows and <see cref="RouteVerdict"/>
        /// classifies them, so the engine's nowhere-to-go log and the banner's count read the same decision dispatch makes.
        /// Never a second copy of this loop. It logs nothing: a pick that cannot deliver comes back in
        /// <paramref name="pickFailure"/> and only the dispatcher says it. Guards: NowhereToGoRoutingBannerTests,
        /// NowhereToGoTests and EscalationChannelRoutingTests.
        /// </summary>
        private static List<(string Name, bool Enabled, string MinimumSeverity, Func<AlertNotification, Task<ChannelDispatchResult>> Send)>
            AdmittedChannels((string Name, bool Enabled, string MinimumSeverity, Func<AlertNotification, Task<ChannelDispatchResult>> Send)[] channels,
                             string? severity, bool sendEmail, string? rawPick, AlertNotificationKind kind, out string? pickFailure)
        {
            var sev = severity ?? string.Empty;

            // The pick is judged FIRST and on the picked channel alone. A failed pick is never silent: the dispatcher logs
            // the reason, because an alert that reaches a channel the operator did not pick, such as a pager, must say why.
            pickFailure = null;
            var route = string.IsNullOrWhiteSpace(rawPick) ? null : rawPick.Trim();
            if (route != null)
            {
                var picked = channels.FirstOrDefault(c => ChannelAdmittedByRouting(c.Name, route));
                pickFailure = picked.Name == null ? "unknown"
                            : !picked.Enabled ? "disabled"
                            : !MeetsSeverity(sev, picked.MinimumSeverity) ? "below minimum severity"
                            : null;
                if (pickFailure != null) route = null;
            }

            var admitted = new List<(string Name, bool Enabled, string MinimumSeverity, Func<AlertNotification, Task<ChannelDispatchResult>> Send)>();
            foreach (var c in channels)
            {
                if (!c.Enabled || !MeetsSeverity(sev, c.MinimumSeverity)) continue;
                if (!AlertCadence.ChannelTakes(c.Name, kind)) continue;

                var ok = c.Name == ChannelNames.Smtp
                    ? EmailWanted(sendEmail, route)
                    : ChannelAdmittedByRouting(c.Name, route);
                if (ok) admitted.Add(c);
            }
            return admitted;
        }

        /// <summary>
        /// Where a notification with these inputs goes, as one verdict, read from <see cref="AdmittedChannels"/> (the SAME
        /// judgement <see cref="DispatchAsync"/> sends by) over the current channel table. <c>Reaches</c>: at least one
        /// channel is admitted. <c>NoChannelOn</c>: no channel is switched on. <c>OperatorExcluded</c>: channels are on and
        /// every one's minimum severity excludes it (the operator's choice, never said). <c>SmtpOnlyEmailNotWanted</c>: the
        /// rest, and the only shape the rest can take, because every channel takes every kind
        /// (<see cref="AlertCadence.ChannelTakes"/>) and a pick that cannot deliver falls back to the global route, so the
        /// admitted set is empty while a channel meets the severity only when Email (SMTP) is the only such channel and the
        /// notification does not go by email (ruling R-H1). Pure: no log, no send. Callers: the engine's
        /// <c>AlertEvaluationService.NoteNowhereToGo</c> and the banner's count
        /// (<see cref="AlertNotificationDefaults.CountReachingNowhere"/>). Guard: NowhereToGoRoutingBannerTests.
        /// </summary>
        internal NowhereVerdict RouteVerdict(string? severity, bool sendEmail, string? rawPick, AlertNotificationKind kind)
        {
            var channels = DispatchChannels(_config);
            if (AdmittedChannels(channels, severity, sendEmail, rawPick, kind, out _).Count > 0) return NowhereVerdict.Reaches;
            if (!channels.Any(c => c.Enabled)) return NowhereVerdict.NoChannelOn;
            if (!channels.Any(c => c.Enabled && MeetsSeverity(severity ?? string.Empty, c.MinimumSeverity))) return NowhereVerdict.OperatorExcluded;
            return NowhereVerdict.SmtpOnlyEmailNotWanted;
        }

        /// <summary>
        /// Sends an alert notification to all enabled channels that meet the severity threshold.
        /// Never throws — each channel's Send*Async catches its own exceptions and returns a
        /// <see cref="ChannelDispatchResult"/>. #68 LEG 1: unlike the old fire-and-forget version,
        /// every outcome (success AND failure) is now recorded to <see cref="DeliveryHealth"/> and a
        /// consolidated failure is logged at Error (not buried at per-channel Warning/Debug), so a
        /// channel that silently broke is visible instead of presenting green.
        ///
        /// <para><b>special-alerts-escalation-parity (2026-09-11)</b> wired the escalation pick through
        /// <paramref name="restrictToChannelId"/>; <b>alert-routing-wiring (2026-09-25)</b> wired the
        /// firing pick (<c>PrimaryChannel</c>) through the same argument, both resolved by
        /// <see cref="AlertRouting"/>. The routing decision, in order (Adrian's rulings ARW-D1..D3):</para>
        /// <para>(1) <b>Blank pick</b> (null / empty / whitespace) = every enabled channel that meets
        /// its minimum severity, and email only when Send email on trigger is ticked, exactly as
        /// before (I-2). (2) <b>A pick is judged on the PICKED
        /// channel alone</b> (I-3), never on how many channels end up selected, because a ticked
        /// email keeps SMTP in the final set whatever happens to the pick: unknown id, channel
        /// disabled, or below that channel's minimum severity. If it cannot deliver, ONE Warning names
        /// the alert, the pick and the reason, and the notification goes on the blank route instead
        /// (D2=A: fall back; it is never sent less widely than a blank pick would be). (3) A pick
        /// that can deliver = that channel only
        /// (D1=A). (4) <b>Email</b> follows <see cref="EmailWanted"/> (D3=A), added once.</para>
        /// <para>A picked channel that is enabled but FAILS to send is not a pick failure: it is
        /// logged at Error below and nothing falls back (ARW-D7=A).</para>
        /// </summary>
        public async Task<IReadOnlyList<ChannelDispatchResult>> DispatchAsync(
            AlertNotification notification, string? restrictToChannelId = null)
        {
            var channels = DispatchChannels(_config);

            // I5 / A8 (lane alert-cadence-tiers, 2026-10-15): THE ONE PLACE a reminder or resolved note gets its words,
            // before any channel sends and outside every operator-editable template. An opening is returned unchanged.
            notification = AlertCadence.LabelForDispatch(notification);

            // The one routing judgement (AdmittedChannels, shared with RouteVerdict). A failed pick is never silent: an
            // alert that reaches a channel the operator did not pick, such as a pager, must say why in the log.
            var admitted = AdmittedChannels(channels, notification.Severity, notification.SendEmail, restrictToChannelId,
                                            notification.Kind, out var pickFailure);
            if (pickFailure != null)
                _logger.LogWarning(
                    "Alert routing: channel '{RequestedChannel}' was picked for {AlertName} but cannot deliver it ({Reason}), so it goes on the global route instead, as a blank pick would: every enabled channel that meets its minimum severity, and email only when Send email on trigger is ticked. Known channels: {KnownChannels}",
                    restrictToChannelId, notification.AlertName, pickFailure, string.Join(", ", ChannelNames.All));

            var tasks = new List<Task<ChannelDispatchResult>>();
            foreach (var c in admitted) tasks.Add(c.Send(notification));

            if (tasks.Count == 0)
                return Array.Empty<ChannelDispatchResult>();

            var results = await Task.WhenAll(tasks);

            foreach (var r in results)
                _deliveryHealth[r.Channel] = new ChannelDeliveryHealth(r.Channel, r.Success, r.Detail, DateTime.UtcNow);

            var failures = results.Where(r => !r.Success).ToList();
            if (failures.Count > 0)
            {
                _logger.LogError(
                    "Alert dispatch FAILED on {FailCount}/{Total} channel(s) for {AlertName}: {Details}",
                    failures.Count, results.Length, notification.AlertName,
                    string.Join("; ", failures.Select(f => $"{f.Channel} — {f.Detail}")));
            }

            return results;
        }

        // ──────────────── SMTP Email ────────────────

        private Task<ChannelDispatchResult> SendEmailAsync(AlertNotification notification)
            => SendEmailCoreAsync(notification);

        private async Task<ChannelDispatchResult> SendEmailCoreAsync(AlertNotification notification)
        {
            const string channel = ChannelNames.Smtp;
            try
            {
                var smtp = _config.Smtp;

                // N-4, the sibling shape. This counted the RAW list while both transports below
                // filter blanks out of it, so ToAddresses = ["  ", ""] passed the guard and then
                // connected to the mail host to send a message with no recipients at all.
                var recipients = smtp.ToAddresses
                    .Where(a => !string.IsNullOrWhiteSpace(a))
                    .Select(a => a.Trim())
                    .ToList();

                if (recipients.Count == 0)
                {
                    _logger.LogWarning("No usable SMTP recipient addresses configured, skipping email notification");
                    return new ChannelDispatchResult(channel, false,
                        "No usable recipient addresses configured (every entry is blank).");
                }

                if (smtp.UseOAuth2)
                    await SendEmailViaGraphAsync(smtp, notification);
                else
                    await SendEmailViaSmtpAsync(smtp, notification);

                _logger.LogInformation("Email alert sent: {AlertName} to {Recipients}",
                    notification.AlertName, string.Join(", ", recipients));
                return new ChannelDispatchResult(channel, true, $"Sent to {string.Join(", ", recipients)}");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send email alert: {AlertName}", notification.AlertName);
                return new ChannelDispatchResult(channel, false, SafeErrorText.ForResult(ex, _logger));
            }
        }

        // ── Basic Auth SMTP (legacy) ──────────────────────────────────────────

        private async Task SendEmailViaSmtpAsync(SmtpChannelConfig smtp, AlertNotification notification)
        {
            if (string.IsNullOrEmpty(smtp.Host))
                throw new AuthoredInvalidOperationException("SMTP host is not configured.");

            var password = DecryptIfNeeded(smtp.Password);
            var fromAddress = string.IsNullOrEmpty(smtp.FromAddress) ? smtp.Username : smtp.FromAddress;

            var (subject, body) = RenderEmail(notification);

            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(smtp.FromName, fromAddress));
            foreach (var to in smtp.ToAddresses.Where(a => !string.IsNullOrWhiteSpace(a)))
                message.To.Add(MailboxAddress.Parse(to.Trim()));
            if (!string.IsNullOrWhiteSpace(smtp.ReplyToAddress))
                message.ReplyTo.Add(MailboxAddress.Parse(smtp.ReplyToAddress.Trim()));
            message.Subject = subject;
            message.Body = new TextPart(MimeKit.Text.TextFormat.Html)
            {
                Text = body
            };

            using var client = new SmtpClient();
            var secureOption = smtp.UseTls ? SecureSocketOptions.StartTls : SecureSocketOptions.Auto;
            await client.ConnectAsync(smtp.Host, smtp.Port, secureOption);
            if (!string.IsNullOrEmpty(smtp.Username) && !string.IsNullOrEmpty(password))
                await client.AuthenticateAsync(smtp.Username, password);
            await client.SendAsync(message);
            await client.DisconnectAsync(true);
        }

        /// <summary>
        /// THE ONE PLACE an email's subject and body are chosen, for both transports (SMTP above, Graph below). An ALERT note
        /// renders the operator's email template exactly as before. A TASK note (<see cref="AlertNotification.TaskRun"/> set,
        /// only by <c>ScheduledTaskEngine.BuildTaskCompletionNotification</c>) renders the fixed task body
        /// (<see cref="TaskEmail"/>), never the editable alert template (lane bundle-alert-channels-and-sealed-secrets A3,
        /// Adrian's layout W2). Guard: TaskEmailBodyTests.
        /// </summary>
        private (string Subject, string Body) RenderEmail(AlertNotification notification)
        {
            if (notification.TaskRun is { } run) return TaskEmail(run);
            var emailTemplate = _templates.Config.Email;
            return (AlertTemplateService.Render(emailTemplate.Subject, notification),
                    AlertTemplateService.Render(emailTemplate.Body, notification));
        }

        /// <summary>
        /// A scheduled task's email (W2, exact): subject <see cref="TaskRun.Subject"/>; a neutral header reading "Scheduled
        /// task completed" (no severity colour, no <c>[INFO]</c>); the six <see cref="TaskRun.Facts"/> rows in order; every
        /// value HTML-encoded. Guard: TaskEmailBodyTests.
        /// </summary>
        internal static (string Subject, string Body) TaskEmail(TaskRun run)
        {
            var rows = new StringBuilder();
            foreach (var (label, value) in run.Facts())
                rows.Append($@"
            <tr><td style=""padding: 6px 0; color: #888;"">{WebUtility.HtmlEncode(label)}</td><td style=""padding: 6px 0;"">{WebUtility.HtmlEncode(value)}</td></tr>");

            var body = $@"
<div style=""font-family: 'Segoe UI', Tahoma, sans-serif; max-width: 600px; margin: 0 auto;"">
    <div style=""background: #3a3f4b; color: white; padding: 12px 20px; border-radius: 6px 6px 0 0;"">
        <h2 style=""margin: 0; font-size: 18px;"">Scheduled task completed</h2>
    </div>
    <div style=""background: #1e1e2e; color: #e0e0e0; padding: 20px; border: 1px solid #333; border-radius: 0 0 6px 6px;"">
        <table style=""width: 100%; border-collapse: collapse;"">{rows}
        </table>
    </div>
</div>";
            return (run.Subject, body);
        }

        // ── OAuth2 via Microsoft Graph API ────────────────────────────────────
        // Requires an Azure AD app registration with Mail.Send application permission.
        // No extra NuGet — uses HttpClient already in the service.

        private async Task SendEmailViaGraphAsync(SmtpChannelConfig smtp, AlertNotification notification)
        {
            if (string.IsNullOrEmpty(smtp.TenantId) || string.IsNullOrEmpty(smtp.ClientId))
                throw new AuthoredInvalidOperationException("OAuth2 requires Tenant ID and Client ID.");

            var clientSecret = DecryptIfNeeded(smtp.ClientSecret);
            if (string.IsNullOrEmpty(clientSecret))
                throw new AuthoredInvalidOperationException("OAuth2 client secret is not configured.");

            var fromAddress = string.IsNullOrEmpty(smtp.FromAddress) ? smtp.Username : smtp.FromAddress;
            if (string.IsNullOrEmpty(fromAddress))
                throw new AuthoredInvalidOperationException("From address is required for OAuth2 send.");

            // ── Step 1: acquire bearer token via client credentials flow ──────
            var token = await AcquireGraphTokenAsync(smtp.TenantId, smtp.ClientId, clientSecret);
            var secrets = new[] { clientSecret, token };

            // ── Step 2: build Graph sendMail payload ──────────────────────────
            var (subject, body) = RenderEmail(notification);

            var toRecipients = smtp.ToAddresses
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Select(a => new { emailAddress = new { address = a.Trim() } })
                .ToArray();

            var payload = new
            {
                message = new
                {
                    subject,
                    body = new { contentType = "HTML", content = body },
                    toRecipients,
                    from = new { emailAddress = new { address = fromAddress, name = smtp.FromName } },
                    replyTo = string.IsNullOrWhiteSpace(smtp.ReplyToAddress)
                        ? null
                        : new[] { new { emailAddress = new { address = smtp.ReplyToAddress.Trim() } } }
                },
                saveToSentItems = false
            };

            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            });

            // ── Step 3: POST to /users/{from}/sendMail ────────────────────────
            var url = $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(fromAddress)}/sendMail";
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            var response = await _httpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync();
                _logger.LogWarning("Graph sendMail returned {StatusCode}: {Body}", (int)response.StatusCode, ChannelErrorText.Body(error, secrets));
                throw new ChannelHttpStatusException(tokenRequest: false, (int)response.StatusCode);
            }
        }

        private async Task<string> AcquireGraphTokenAsync(string tenantId, string clientId, string clientSecret)
        {
            var tokenUrl = $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token";
            var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("client_id",     clientId),
                new KeyValuePair<string, string>("client_secret", clientSecret),
                new KeyValuePair<string, string>("scope",         "https://graph.microsoft.com/.default"),
                new KeyValuePair<string, string>("grant_type",    "client_credentials"),
            });

            var secrets = new[] { clientSecret };
            using var response = await _httpClient.PostAsync(tokenUrl, form);
            var body = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Graph token request returned {StatusCode}: {Body}", (int)response.StatusCode, ChannelErrorText.Body(body, secrets));
                throw new ChannelHttpStatusException(tokenRequest: true, (int)response.StatusCode);
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("access_token", out var tokenEl))
            {
                _logger.LogWarning("Graph token response had no access_token: {Body}", ChannelErrorText.Body(body, secrets));
                throw new AuthoredInvalidOperationException("No access_token in the token response.");
            }

            return tokenEl.GetString()!;
        }

        // ══════════════════════════════════════════════════════════════════════
        //  MSP #5 — report email with a PDF attachment (SMTP + Graph)
        // ══════════════════════════════════════════════════════════════════════
        // The alert path is body-only; a scheduled report ships the rendered PDF as an
        // attachment. Row-authorized delivery for TaskType.Report. Two transports, two
        // shapes: MimeKit BodyBuilder for SMTP, a base64 fileAttachment for Graph.

        /// <summary>Build the SMTP report message (HTML body + PDF attachment via BodyBuilder).
        /// Pure/no-send so it is unit-testable — the attachment rides <see cref="MimeMessage.Body"/>.</summary>
        internal static MimeMessage BuildReportEmail(
            SmtpChannelConfig smtp, IReadOnlyList<string> recipients,
            string subject, string bodyHtml, string attachmentPath)
        {
            var fromAddress = string.IsNullOrEmpty(smtp.FromAddress) ? smtp.Username : smtp.FromAddress;

            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(smtp.FromName, fromAddress));
            foreach (var to in recipients.Where(a => !string.IsNullOrWhiteSpace(a)))
                message.To.Add(MailboxAddress.Parse(to.Trim()));
            if (!string.IsNullOrWhiteSpace(smtp.ReplyToAddress))
                message.ReplyTo.Add(MailboxAddress.Parse(smtp.ReplyToAddress.Trim()));
            message.Subject = subject;

            var builder = new BodyBuilder { HtmlBody = bodyHtml };
            if (!string.IsNullOrEmpty(attachmentPath) && File.Exists(attachmentPath))
                builder.Attachments.Add(attachmentPath);
            message.Body = builder.ToMessageBody();
            return message;
        }

        /// <summary>Build the Microsoft Graph sendMail JSON for a report email — the message carries an
        /// <c>attachments[]</c> array with a base64 <c>#microsoft.graph.fileAttachment</c>. Pure/no-send
        /// so it is unit-testable.</summary>
        internal static string BuildGraphReportJson(
            SmtpChannelConfig smtp, IReadOnlyList<string> recipients,
            string subject, string bodyHtml, string attachmentPath)
        {
            var fromAddress = string.IsNullOrEmpty(smtp.FromAddress) ? smtp.Username : smtp.FromAddress;

            var toRecipients = recipients
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Select(a => new { emailAddress = new { address = a.Trim() } })
                .ToArray();

            var attachments = new List<Dictionary<string, object>>();
            if (!string.IsNullOrEmpty(attachmentPath) && File.Exists(attachmentPath))
            {
                var bytes = File.ReadAllBytes(attachmentPath);
                attachments.Add(new Dictionary<string, object>
                {
                    // C# identifiers can't start with '@', so a Dictionary carries the OData type key.
                    ["@odata.type"] = "#microsoft.graph.fileAttachment",
                    ["name"]        = Path.GetFileName(attachmentPath),
                    ["contentType"] = "application/pdf",
                    ["contentBytes"] = Convert.ToBase64String(bytes),
                });
            }

            var message = new Dictionary<string, object?>
            {
                ["subject"]      = subject,
                ["body"]         = new { contentType = "HTML", content = bodyHtml },
                ["toRecipients"] = toRecipients,
                ["from"]         = new { emailAddress = new { address = fromAddress, name = smtp.FromName } },
                ["attachments"]  = attachments,
            };
            if (!string.IsNullOrWhiteSpace(smtp.ReplyToAddress))
                message["replyTo"] = new[] { new { emailAddress = new { address = smtp.ReplyToAddress.Trim() } } };

            var payload = new Dictionary<string, object>
            {
                ["message"]         = message,
                ["saveToSentItems"] = false,
            };
            return JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            });
        }

        /// <summary>
        /// Sends a COMPLETED SCHEDULED SQL QUERY TASK's note to the SMTP channel's recipients because the
        /// operator ticked the task's "Send Email" box (lane task-email-never-reaches-smtp, 2026-10-21).
        /// <para>INVARIANT I1: a ticked task emails on every run whose query completes whenever the SMTP channel
        /// is switched on, WHATEVER its MinimumSeverity: the tick is the explicit request, the same as the Report
        /// task's box (<see cref="SendReportEmailAsync"/>, which also checks only <c>Enabled</c>). So this never
        /// consults <see cref="MeetsSeverity"/>, and never <c>AlertCadence.LabelForDispatch</c> or
        /// <c>ChannelTakes</c> (the task note is an opening; the label stays the dispatcher's alone).
        /// INVARIANT I2: returns <c>null</c> when SMTP is switched off, so the engine can record the I2 text
        /// (<c>ScheduledTaskEngine.JudgeTaskEmail</c>) instead of a plain Success. A send writes the
        /// delivery-health map exactly as <see cref="DispatchAsync"/> does. Never throws past
        /// <see cref="SendEmailCoreAsync"/>, which catches every send fault into a failed result.</para>
        /// <para>Guards: <c>TaskEmailReachesSmtpTests</c> (I1 at the default and at critical, I2) and
        /// <c>NotifyPolicyCensusTests.Item8_TheTaskEmailIsSentAndJudgedOnlyByTheEngine</c> (the only caller is
        /// <c>ScheduledTaskEngine.ExecuteOnServerAsync</c>).</para>
        /// </summary>
        public async Task<ChannelDispatchResult?> SendTaskEmailAsync(AlertNotification notification)
        {
            if (!_config.Smtp.Enabled)
                return null;

            var r = await SendEmailCoreAsync(notification);
            _deliveryHealth[r.Channel] = new ChannelDeliveryHealth(r.Channel, r.Success, r.Detail, DateTime.UtcNow);
            // INV-LE R2-3: Alerting Config shows a LAN caller "the log has the details under channel {name}" for this detail.
            if (!r.Success) _logger.LogWarning("Task e-mail delivery failed on channel {Channel}: {Detail}", r.Channel, r.Detail);
            return r;
        }

        /// <summary>
        /// Sends a scheduled report as a PDF attachment via the configured email transport (SMTP or
        /// Graph OAuth2). Falls back to the SMTP channel's To-addresses when <paramref name="recipients"/>
        /// is empty. Never throws — returns a fixed, secret-free status. §4.5: only the exception TYPE is
        /// logged on failure (SMTP/Graph faults can embed credentials/hosts in the message).
        /// </summary>
        public async Task<(bool Success, string Message)> SendReportEmailAsync(
            IReadOnlyList<string> recipients, string subject, string bodyHtml, string attachmentPath)
        {
            var smtp = _config.Smtp;
            var toList = (recipients != null && recipients.Any(a => !string.IsNullOrWhiteSpace(a)))
                ? recipients
                : smtp.ToAddresses;

            if (!smtp.Enabled)
                return (false, "SMTP channel is not enabled.");
            if (toList == null || !toList.Any(a => !string.IsNullOrWhiteSpace(a)))
                return (false, "No report recipients configured.");
            if (string.IsNullOrEmpty(attachmentPath) || !File.Exists(attachmentPath))
                return (false, "Report attachment file not found.");

            var transport = smtp.UseOAuth2 ? "Graph" : "SMTP";
            var count = toList.Count(a => !string.IsNullOrWhiteSpace(a));
            try
            {
                if (smtp.UseOAuth2)
                    await SendReportViaGraphAsync(smtp, toList, subject, bodyHtml, attachmentPath);
                else
                    await SendReportViaSmtpAsync(smtp, toList, subject, bodyHtml, attachmentPath);

                _logger.LogInformation("Scheduled report email sent via {Transport} to {Count} recipient(s)",
                    transport, count);
                return (true, $"Report emailed to {count} recipient(s).");
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Scheduled report email failed via {Transport} ({ExType})",
                    transport, ex.GetType().Name);
                return (false, $"Report email failed via {transport}.");
            }
        }

        private async Task SendReportViaSmtpAsync(SmtpChannelConfig smtp, IReadOnlyList<string> recipients,
            string subject, string bodyHtml, string attachmentPath)
        {
            if (string.IsNullOrEmpty(smtp.Host))
                throw new AuthoredInvalidOperationException("SMTP host is not configured.");

            var password = DecryptIfNeeded(smtp.Password);
            var message = BuildReportEmail(smtp, recipients, subject, bodyHtml, attachmentPath);

            using var client = new SmtpClient();
            var secureOption = smtp.UseTls ? SecureSocketOptions.StartTls : SecureSocketOptions.Auto;
            await client.ConnectAsync(smtp.Host, smtp.Port, secureOption);
            if (!string.IsNullOrEmpty(smtp.Username) && !string.IsNullOrEmpty(password))
                await client.AuthenticateAsync(smtp.Username, password);
            await client.SendAsync(message);
            await client.DisconnectAsync(true);
        }

        private async Task SendReportViaGraphAsync(SmtpChannelConfig smtp, IReadOnlyList<string> recipients,
            string subject, string bodyHtml, string attachmentPath)
        {
            if (string.IsNullOrEmpty(smtp.TenantId) || string.IsNullOrEmpty(smtp.ClientId))
                throw new AuthoredInvalidOperationException("OAuth2 requires Tenant ID and Client ID.");

            var clientSecret = DecryptIfNeeded(smtp.ClientSecret);
            if (string.IsNullOrEmpty(clientSecret))
                throw new AuthoredInvalidOperationException("OAuth2 client secret is not configured.");

            var fromAddress = string.IsNullOrEmpty(smtp.FromAddress) ? smtp.Username : smtp.FromAddress;
            if (string.IsNullOrEmpty(fromAddress))
                throw new AuthoredInvalidOperationException("From address is required for OAuth2 send.");

            var token = await AcquireGraphTokenAsync(smtp.TenantId, smtp.ClientId, clientSecret);
            var secrets = new[] { clientSecret, token };
            var json = BuildGraphReportJson(smtp, recipients, subject, bodyHtml, attachmentPath);

            var url = $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(fromAddress)}/sendMail";
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            var response = await _httpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync();
                _logger.LogWarning("Graph sendMail (report) returned {StatusCode}: {Body}", (int)response.StatusCode, ChannelErrorText.Body(error, secrets));
                throw new ChannelHttpStatusException(tokenRequest: false, (int)response.StatusCode);
            }
        }

        private static string BuildEmailBody(AlertNotification notification)
        {
            var severityColor = notification.Severity switch
            {
                "critical" => "#dc3545",
                "warning" => "#ffc107",
                _ => "#17a2b8"
            };

            return $@"
<div style=""font-family: 'Segoe UI', Tahoma, sans-serif; max-width: 600px; margin: 0 auto;"">
    <div style=""background: {severityColor}; color: white; padding: 12px 20px; border-radius: 6px 6px 0 0;"">
        <h2 style=""margin: 0; font-size: 18px;"">{WebUtility.HtmlEncode(notification.AlertName)}</h2>
    </div>
    <div style=""background: #1e1e2e; color: #e0e0e0; padding: 20px; border: 1px solid #333; border-radius: 0 0 6px 6px;"">
        <table style=""width: 100%; border-collapse: collapse;"">
            <tr><td style=""padding: 6px 0; color: #888;"">Severity</td><td style=""padding: 6px 0; font-weight: bold; color: {severityColor};"">{notification.Severity.ToUpper()}</td></tr>
            <tr><td style=""padding: 6px 0; color: #888;"">Metric</td><td style=""padding: 6px 0;"">{WebUtility.HtmlEncode(notification.Metric)}</td></tr>
            <tr><td style=""padding: 6px 0; color: #888;"">Current Value</td><td style=""padding: 6px 0; font-weight: bold;"">{notification.CurrentValueText}</td></tr>
            <tr><td style=""padding: 6px 0; color: #888;"">Threshold</td><td style=""padding: 6px 0;"">{WebUtility.HtmlEncode(notification.ThresholdText)}</td></tr>
            {(string.IsNullOrEmpty(notification.InstanceName) ? "" : $@"<tr><td style=""padding: 6px 0; color: #888;"">Instance</td><td style=""padding: 6px 0;"">{WebUtility.HtmlEncode(notification.InstanceName)}</td></tr>")}
            <tr><td style=""padding: 6px 0; color: #888;"">Time (UTC)</td><td style=""padding: 6px 0;"">{notification.TriggeredAt:yyyy-MM-dd HH:mm:ss}</td></tr>
            <tr><td style=""padding: 6px 0; color: #888;"">Machine</td><td style=""padding: 6px 0;"">{Environment.MachineName}</td></tr>
        </table>
        <div style=""margin-top: 16px; padding: 10px; background: #0d1117; border-radius: 4px; font-size: 13px;"">
            {WebUtility.HtmlEncode(notification.Message)}
        </div>
        <p style=""margin-top: 16px; font-size: 11px; color: #666;"">Sent by SQLTriage — {Environment.MachineName}</p>
    </div>
</div>";
        }

        /// <summary>
        /// Sends a test email to verify SMTP configuration.
        /// </summary>
        public async Task<(bool Success, string Message)> TestSmtpAsync()
        {
            var smtp = _config.Smtp;
            if (string.IsNullOrEmpty(smtp.Host))
                return (false, "SMTP host is not configured.");
            // N-4: the raw count again. An all-blank recipients box is not a configured channel.
            if (!smtp.ToAddresses.Any(a => !string.IsNullOrWhiteSpace(a)))
                return (false, "No usable recipient email addresses configured (every entry is blank).");

            var testNotification = new AlertNotification
            {
                AlertName = "SMTP Test",
                Metric = "test",
                // N-2 (2026-08-22): CurrentValue = 0 stood here, one line above the C3 comment
                // below explaining why the threshold must stay null. A connectivity test measures
                // no metric, so both are left unset and both print a phrase, not a number.
                ThresholdValue = null,   // a connectivity test crossed no threshold; saying 0.00 would invent one
                Severity = "info",
                Message = "This is a test notification from SQLTriage. If you received this email, SMTP is configured correctly.",
                InstanceName = Environment.MachineName
            };

            var result = await SendEmailCoreAsync(testNotification);
            // Gate finding 2026-08-23: this used to re-join the RAW ToAddresses list, so a blank
            // entry was printed as if it had been sent to. SendEmailCoreAsync's detail already
            // names the filtered recipients it actually addressed; surface that, not the raw box.
            return result.Success
                ? (true, $"Test email {result.Detail}")
                : (false, $"SMTP test failed: {result.Detail}");
        }

        // ──────────────── Teams Webhook ────────────────

        private async Task<ChannelDispatchResult> SendTeamsAsync(AlertNotification notification)
        {
            const string channel = ChannelNames.Teams;
            try
            {
                var webhookUrl = DecryptIfNeeded(_config.TeamsWebhook.WebhookUrl);
                var secrets = ChannelErrorText.UrlSecrets(webhookUrl).ToList();
                if (string.IsNullOrEmpty(webhookUrl))
                {
                    _logger.LogWarning("Teams webhook URL not configured — skipping");
                    return new ChannelDispatchResult(channel, false, "Webhook URL not configured.");
                }

                var themeColor = notification.Severity switch
                {
                    "critical" => "dc3545",
                    "warning" => "ffc107",
                    _ => "17a2b8"
                };

                // A3 (lane bundle-alert-channels-and-sealed-secrets): a TASK note's card is its subject and its six task facts
                // (TaskRun.Facts), with no severity tag and no alert row; an alert card is unchanged.
                var task = notification.TaskRun;

                // Adaptive Card payload for Teams Incoming Webhook
                // Using Dictionary for content to support the "$schema" key (C# identifiers can't start with $)
                var cardContent = new Dictionary<string, object>
                {
                    ["type"] = "AdaptiveCard",
                    ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
                    ["version"] = "1.4",
                    ["body"] = task != null
                    ? new object[]
                    {
                        new { type = "TextBlock", size = "Medium", weight = "Bolder", text = task.Subject, color = "Default" },
                        new { type = "FactSet", facts = BuildTeamsFacts(notification) },
                    }
                    : new object[]
                    {
                        new
                        {
                            type = "TextBlock",
                            size = "Medium",
                            weight = "Bolder",
                            text = $"\u26a0\ufe0f [{notification.Severity.ToUpper()}] {notification.AlertName}",
                            color = notification.Severity == "critical" ? "Attention" : (notification.Severity == "warning" ? "Warning" : "Default")
                        },
                        new
                        {
                            type = "FactSet",
                            facts = BuildTeamsFacts(notification)
                        },
                        new
                        {
                            type = "TextBlock",
                            text = notification.Message,
                            wrap = true,
                            spacing = "Medium"
                        }
                    }
                };

                var payload = new
                {
                    type = "message",
                    attachments = new[]
                    {
                        new
                        {
                            contentType = "application/vnd.microsoft.card.adaptive",
                            contentUrl = (string?)null,
                            content = cardContent
                        }
                    }
                };

                var json = JsonSerializer.Serialize(payload);
                var content = new StringContent(json, Encoding.UTF8, "application/json");
                var response = await _httpClient.PostAsync(webhookUrl, content);

                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation("Teams alert sent: {AlertName}", notification.AlertName);
                    return new ChannelDispatchResult(channel, true, "Sent.");
                }
                else
                {
                    var body = await response.Content.ReadAsStringAsync();
                    _logger.LogWarning("Teams webhook returned {StatusCode}: {Body}",
                        (int)response.StatusCode, ChannelErrorText.Body(body, secrets));
                    return new ChannelDispatchResult(channel, false,
                        $"HTTP {(int)response.StatusCode}");   // INV-LE R2-2: the body goes to the log only
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send Teams alert: {AlertName}", notification.AlertName);
                return new ChannelDispatchResult(channel, false, SafeErrorText.ForResult(ex, _logger));
            }
        }

        private static object[] BuildTeamsFacts(AlertNotification notification)
        {
            // A3: a task note shows its six task facts only (TaskRun.Facts), never Metric, Current Value or Threshold.
            if (notification.TaskRun is { } task)
                return task.Facts().Select(f => (object)new { title = f.Label, value = f.Value }).ToArray();

            var facts = new List<object>
            {
                new { title = "Metric", value = notification.Metric },
                new { title = "Current Value", value = notification.CurrentValueText },
                new { title = "Threshold", value = notification.ThresholdText },
                new { title = "Severity", value = notification.Severity.ToUpper() },
                new { title = "Time (UTC)", value = notification.TriggeredAt.ToString("yyyy-MM-dd HH:mm:ss") },
                new { title = "Machine", value = Environment.MachineName }
            };

            if (!string.IsNullOrEmpty(notification.InstanceName))
                facts.Insert(0, new { title = "Instance", value = notification.InstanceName });

            return facts.ToArray();
        }

        /// <summary>
        /// Sends a test message to the configured Teams webhook.
        /// </summary>
        public async Task<(bool Success, string Message)> TestTeamsAsync()
        {
            var webhookUrl = DecryptIfNeeded(_config.TeamsWebhook.WebhookUrl);
            if (string.IsNullOrEmpty(webhookUrl))
                return (false, "Teams webhook URL is not configured.");

            var testNotification = new AlertNotification
            {
                AlertName = "Teams Webhook Test",
                Metric = "test",
                // N-2 (2026-08-22): CurrentValue = 0 stood here too. Nothing was measured.
                ThresholdValue = null,   // a connectivity test crossed no threshold; saying 0.00 would invent one
                Severity = "info",
                Message = "This is a test notification from SQLTriage. If you see this message, Teams webhook is configured correctly.",
                InstanceName = Environment.MachineName
            };

            var result = await SendTeamsAsync(testNotification);
            return result.Success
                ? (true, "Test message sent to Teams channel.")
                : (false, $"Teams webhook test failed: {result.Detail}");
        }

        // ──────────────── Slack ────────────────

        private async Task<ChannelDispatchResult> SendSlackAsync(AlertNotification notification)
        {
            const string channel = ChannelNames.Slack;
            try
            {
                var webhookUrl = DecryptIfNeeded(_config.Slack.WebhookUrl);
                var secrets = ChannelErrorText.UrlSecrets(webhookUrl).ToList();
                if (string.IsNullOrEmpty(webhookUrl))
                {
                    _logger.LogWarning("Slack webhook URL not configured — skipping");
                    return new ChannelDispatchResult(channel, false, "Webhook URL not configured.");
                }

                var severityEmoji = notification.Severity switch
                {
                    "critical" => ":rotating_light:",
                    "warning" => ":warning:",
                    _ => ":information_source:"
                };

                var color = notification.Severity switch
                {
                    "critical" => "#dc3545",
                    "warning" => "#ffc107",
                    _ => "#17a2b8"
                };

                var instanceField = string.IsNullOrEmpty(notification.InstanceName)
                    ? ""
                    : $"*Instance:* {notification.InstanceName}\n";

                // A3 (lane bundle-alert-channels-and-sealed-secrets): a TASK note's attachment is its subject and its six task
                // facts (TaskRun.Facts), with no severity tag and no alert field; an alert attachment is unchanged.
                var task = notification.TaskRun;
                var attachment = task != null
                    ? new Dictionary<string, object>
                    {
                        ["color"] = "#6c757d",
                        ["title"] = task.Subject,
                        ["fields"] = task.Facts().Select(f => new { title = f.Label, value = f.Value, @short = true }).ToArray(),
                        ["footer"] = "SQLTriage",
                        ["ts"] = new DateTimeOffset(task.CompletedAtUtc, TimeSpan.Zero).ToUnixTimeSeconds()
                    }
                    : null;

                var payload = new Dictionary<string, object>
                {
                    ["username"] = string.IsNullOrEmpty(_config.Slack.Username) ? "SQLTriage" : _config.Slack.Username,
                    ["icon_emoji"] = ":database:",
                    ["attachments"] = new[]
                    {
                        attachment ?? new Dictionary<string, object>
                        {
                            ["color"] = color,
                            ["title"] = $"{severityEmoji} [{notification.Severity.ToUpper()}] {notification.AlertName}",
                            ["text"] = notification.Message,
                            ["fields"] = new[]
                            {
                                new { title = "Metric", value = notification.Metric, @short = true },
                                new { title = "Value", value = notification.CurrentValueText, @short = true },
                                new { title = "Threshold", value = notification.ThresholdText, @short = true },
                                new { title = "Machine", value = Environment.MachineName, @short = true }
                            },
                            ["footer"] = $"SQLTriage • {notification.TriggeredAt:yyyy-MM-dd HH:mm:ss} UTC",
                            ["ts"] = new DateTimeOffset(notification.TriggeredAt, TimeSpan.Zero).ToUnixTimeSeconds()
                        }
                    }
                };

                if (!string.IsNullOrEmpty(_config.Slack.Channel))
                    payload["channel"] = _config.Slack.Channel;

                var json = JsonSerializer.Serialize(payload);
                var content = new StringContent(json, Encoding.UTF8, "application/json");
                var response = await _httpClient.PostAsync(webhookUrl, content);

                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation("Slack alert sent: {AlertName}", notification.AlertName);
                    return new ChannelDispatchResult(channel, true, "Sent.");
                }
                else
                {
                    var body = await response.Content.ReadAsStringAsync();
                    _logger.LogWarning("Slack webhook returned {StatusCode}: {Body}", (int)response.StatusCode, ChannelErrorText.Body(body, secrets));
                    return new ChannelDispatchResult(channel, false,
                        $"HTTP {(int)response.StatusCode}");   // INV-LE R2-2: the body goes to the log only
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send Slack alert: {AlertName}", notification.AlertName);
                return new ChannelDispatchResult(channel, false, SafeErrorText.ForResult(ex, _logger));
            }
        }

        public async Task<(bool Success, string Message)> TestSlackAsync()
        {
            var webhookUrl = DecryptIfNeeded(_config.Slack.WebhookUrl);
            if (string.IsNullOrEmpty(webhookUrl))
                return (false, "Slack webhook URL is not configured.");

            var test = new AlertNotification
            {
                AlertName = "Slack Webhook Test",
                Metric = "test",
                Severity = "info",
                Message = "This is a test notification from SQLTriage. If you see this message, Slack is configured correctly.",
                InstanceName = Environment.MachineName
            };
            var result = await SendSlackAsync(test);
            return result.Success
                ? (true, "Test message sent to Slack channel.")
                : (false, $"Slack test failed: {result.Detail}");
        }

        // ──────────────── Generic Webhook ────────────────

        private async Task<ChannelDispatchResult> SendWebhookAsync(AlertNotification notification)
        {
            const string channel = ChannelNames.Webhook;
            try
            {
                var url = DecryptIfNeeded(_config.Webhook.Url);
                if (string.IsNullOrEmpty(url))
                {
                    _logger.LogWarning("Webhook URL not configured — skipping");
                    return new ChannelDispatchResult(channel, false, "Webhook URL not configured.");
                }

                var payload = new
                {
                    alertName = notification.AlertName,
                    metric = notification.Metric,
                    severity = notification.Severity,
                    currentValue = notification.CurrentValue,          // null, never 0, when nothing was measured
                    thresholdValue = notification.ThresholdValue,   // null, never 0, when no threshold fired
                    thresholdBasis = notification.BasisKind,
                    thresholdText = notification.ThresholdText,
                    message = notification.Message,
                    instanceName = notification.InstanceName,
                    machineName = Environment.MachineName,
                    triggeredAtUtc = notification.TriggeredAt.ToString("o")
                };

                // A3/R-M4 (lane bundle-alert-channels-and-sealed-secrets): the keys are a machine contract and stay as they are;
                // a TASK note adds "kind":"task" so a receiver can tell it from an alert. An alert's bytes are unchanged.
                var json = notification.TaskRun == null
                    ? JsonSerializer.Serialize(payload)
                    : WithKindTask(JsonSerializer.SerializeToNode(payload)!);
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };

                var authToken = DecryptIfNeeded(_config.Webhook.AuthToken);
                if (!string.IsNullOrEmpty(authToken))
                    request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {authToken}");

                // Parse custom headers (key=value per line). Stored sealed ([StoredSecret]: a line can carry an
                // Authorization header), so both readers below use this one decrypted copy.
                var customHeaders = DecryptIfNeeded(_config.Webhook.CustomHeaders);
                if (!string.IsNullOrEmpty(customHeaders))
                {
                    foreach (var line in customHeaders.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var eqIdx = line.IndexOf('=');
                        if (eqIdx > 0)
                            request.Headers.TryAddWithoutValidation(line[..eqIdx].Trim(), line[(eqIdx + 1)..].Trim());
                    }
                }

                var secrets = ChannelErrorText.UrlSecrets(url).Append(authToken)
                    .Concat(customHeaders.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Select(l => l.IndexOf('=') is var i && i > 0 ? l[(i + 1)..].Trim() : null))
                    .ToList();
                var response = await _httpClient.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation("Webhook alert sent: {AlertName} to {Url}", notification.AlertName, url);
                    // INV-LE: the webhook URL is the credential for most receivers, and this detail is stored and shown.
                    return new ChannelDispatchResult(channel, true,
                        Uri.TryCreate(url, UriKind.Absolute, out var sentTo) ? $"Sent to {sentTo.Host}" : "Sent.");
                }
                else
                {
                    var body = await response.Content.ReadAsStringAsync();
                    _logger.LogWarning("Webhook returned {StatusCode}: {Body}", (int)response.StatusCode, ChannelErrorText.Body(body, secrets));
                    return new ChannelDispatchResult(channel, false,
                        $"HTTP {(int)response.StatusCode}");   // INV-LE R2-2: the body goes to the log only
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send webhook alert: {AlertName}", notification.AlertName);
                return new ChannelDispatchResult(channel, false, SafeErrorText.ForResult(ex, _logger));
            }
        }

        private static string WithKindTask(System.Text.Json.Nodes.JsonNode node)
        {
            node["kind"] = "task";
            return node.ToJsonString();
        }

        public async Task<(bool Success, string Message)> TestWebhookAsync()
        {
            var url = DecryptIfNeeded(_config.Webhook.Url);
            if (string.IsNullOrEmpty(url))
                return (false, "Webhook URL is not configured.");

            var test = new AlertNotification
            {
                AlertName = "Webhook Test",
                Metric = "test",
                Severity = "info",
                Message = "Test notification from SQLTriage.",
                InstanceName = Environment.MachineName
            };
            var result = await SendWebhookAsync(test);
            return result.Success
                ? (true, $"Test payload sent to {url}")
                : (false, $"Webhook test failed: {result.Detail}");
        }

        // ──────────────── PagerDuty ────────────────

        private async Task<ChannelDispatchResult> SendPagerDutyAsync(AlertNotification notification)
        {
            const string channel = ChannelNames.PagerDuty;
            try
            {
                var routingKey = DecryptIfNeeded(_config.PagerDuty.RoutingKey);
                var secrets = new[] { routingKey };
                if (string.IsNullOrEmpty(routingKey))
                {
                    _logger.LogWarning("PagerDuty routing key not configured — skipping");
                    return new ChannelDispatchResult(channel, false, "Routing key not configured.");
                }

                var pdSeverity = notification.Severity switch
                {
                    "critical" => "critical",
                    "warning" => "warning",
                    "info" => "info",
                    _ => "error"
                };

                // PagerDuty Events API v2
                var payload = new
                {
                    routing_key = routingKey,
                    // A4 (lane bundle-alert-channels-and-sealed-secrets, ruling R-H3): ONE incident per alert episode. The
                    // dedup key is the alert's own name (IncidentKey, never the labelled AlertName) and its instance,
                    // byte-identical to an opening's key before this lane, so an incident an older build opened still resolves.
                    // An opening, a reminder and an escalation trigger it (PagerDuty folds a re-trigger into the open
                    // incident); the resolved note resolves it. Guard: IncidentChannelLifecycleTests.
                    event_action = notification.Kind == AlertNotificationKind.Resolved ? "resolve" : "trigger",
                    dedup_key = $"sqlhealth-{notification.IncidentKey ?? notification.AlertName}-{notification.InstanceName}",
                    payload = new
                    {
                        // A3/R-M4: a task note's summary is its subject and task facts, never a reading or a threshold.
                        summary = notification.TaskRun is { } task
                            ? $"{task.Subject}. " + string.Join("; ", task.Facts().Where(f => f.Label != "Machine").Select(f => $"{f.Label}: {f.Value}"))
                            : $"[{notification.Severity.ToUpper()}] {notification.AlertName}: {notification.Metric} = {notification.CurrentValueText} (threshold: {notification.ThresholdText})",
                        source = Environment.MachineName,
                        severity = pdSeverity,
                        component = notification.InstanceName ?? Environment.MachineName,
                        group = "sql-health-assessment",
                        custom_details = new
                        {
                            metric = notification.Metric,
                            current_value = notification.CurrentValue,   // null, never 0, when nothing was measured
                            threshold_value = notification.ThresholdValue,   // null, never 0
                            threshold_basis = notification.BasisKind,
                            threshold_text = notification.ThresholdText,
                            message = notification.Message,
                            triggered_at_utc = notification.TriggeredAt.ToString("o")
                        }
                    }
                };

                var json = JsonSerializer.Serialize(payload);
                var content = new StringContent(json, Encoding.UTF8, "application/json");
                var response = await _httpClient.PostAsync("https://events.pagerduty.com/v2/enqueue", content);

                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation("PagerDuty alert sent: {AlertName}", notification.AlertName);
                    return new ChannelDispatchResult(channel, true, "Sent.");
                }
                else
                {
                    var body = await response.Content.ReadAsStringAsync();
                    _logger.LogWarning("PagerDuty returned {StatusCode}: {Body}", (int)response.StatusCode, ChannelErrorText.Body(body, secrets));
                    return new ChannelDispatchResult(channel, false,
                        $"HTTP {(int)response.StatusCode}");   // INV-LE R2-2: the body goes to the log only
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send PagerDuty alert: {AlertName}", notification.AlertName);
                return new ChannelDispatchResult(channel, false, SafeErrorText.ForResult(ex, _logger));
            }
        }

        public async Task<(bool Success, string Message)> TestPagerDutyAsync()
        {
            var routingKey = DecryptIfNeeded(_config.PagerDuty.RoutingKey);
            if (string.IsNullOrEmpty(routingKey))
                return (false, "PagerDuty routing key is not configured.");

            var test = new AlertNotification
            {
                AlertName = "PagerDuty Integration Test",
                Metric = "test",
                Severity = "info",
                Message = "Test notification from SQLTriage. No action required.",
                InstanceName = Environment.MachineName
            };
            var result = await SendPagerDutyAsync(test);
            return result.Success
                ? (true, "Test event sent to PagerDuty.")
                : (false, $"PagerDuty test failed: {result.Detail}");
        }

        // ──────────────── ServiceNow ────────────────

        private async Task<ChannelDispatchResult> SendServiceNowAsync(AlertNotification notification)
        {
            const string channel = ChannelNames.ServiceNow;
            try
            {
                var cfg = _config.ServiceNow;
                var instanceUrl = cfg.InstanceUrl.TrimEnd('/');
                var username = DecryptIfNeeded(cfg.Username);
                var password = DecryptIfNeeded(cfg.Password);

                if (string.IsNullOrEmpty(instanceUrl) || string.IsNullOrEmpty(username))
                {
                    _logger.LogWarning("ServiceNow not fully configured — skipping");
                    return new ChannelDispatchResult(channel, false, "Instance URL or username not configured.");
                }

                var snowSeverity = notification.Severity switch
                {
                    "critical" => "1",  // Critical
                    "warning" => "2",   // High
                    _ => "3"            // Medium
                };

                var table = string.IsNullOrEmpty(cfg.Table) ? "incident" : cfg.Table;
                var url = $"{instanceUrl}/api/now/table/{table}";

                var incidentData = new Dictionary<string, string>
                {
                    // A3/R-M4: a task note's incident is its subject and its task facts, never a reading or a threshold.
                    ["short_description"] = notification.TaskRun is { } task
                        ? task.Subject
                        : $"[{notification.Severity.ToUpper()}] {notification.AlertName}: {notification.Metric} = {notification.CurrentValueText}",
                    ["description"] = notification.TaskRun is { } run
                        ? run.FactLines()
                        : $"{notification.Message}\n\nMetric: {notification.Metric}\nCurrent Value: {notification.CurrentValueText}\nThreshold: {notification.ThresholdText}\nInstance: {notification.InstanceName}\nMachine: {Environment.MachineName}\nTime (UTC): {notification.TriggeredAt:yyyy-MM-dd HH:mm:ss}",
                    ["urgency"] = snowSeverity,
                    ["impact"] = snowSeverity,
                    ["category"] = "Database",
                    ["subcategory"] = "SQL Server"
                };

                if (!string.IsNullOrEmpty(cfg.AssignmentGroup))
                    incidentData["assignment_group"] = cfg.AssignmentGroup;
                if (!string.IsNullOrEmpty(cfg.CallerId))
                    incidentData["caller_id"] = cfg.CallerId;

                var authBytes = Encoding.ASCII.GetBytes($"{username}:{password}");
                var basicAuth = Convert.ToBase64String(authBytes);
                var secrets = new[] { password, $"{username}:{password}", basicAuth };

                // A4 (lane bundle-alert-channels-and-sealed-secrets, ruling R-H4, Option S: stateless): ONE incident per alert
                // episode. A note that belongs to an episode first looks for that episode's OPEN incident by its correlation
                // ID. Found: a reminder, an escalation or a repeated opening adds a work note to it, and the resolved note
                // resolves it. Not found, or the lookup failed: an opening creates the incident with that correlation ID (an
                // alert is never lost), and a reminder or a resolved note is NOT sent (it never opens a new incident) and the
                // log says so. A note with no episode (a scheduled task, an engine notice, a test) creates one as before.
                // UNTESTED against a real ServiceNow instance (none here). Guard: IncidentChannelLifecycleTests.
                var correlationId = ServiceNowCorrelationId(notification);
                if (correlationId != null)
                {
                    var (sysId, lookupFailure) = await FindOpenServiceNowIncidentAsync(url, correlationId, basicAuth, secrets);
                    if (sysId != null)
                        return await UpdateServiceNowIncidentAsync(notification, $"{url}/{Uri.EscapeDataString(sysId)}",
                            $"{incidentData["short_description"]}\n\n{incidentData["description"]}", basicAuth, secrets);
                    if (notification.Kind != AlertNotificationKind.Opened)
                    {
                        var kindText = notification.Kind.ToString().ToLowerInvariant();
                        _logger.LogWarning("ServiceNow: no open incident was found for {AlertName} (correlation ID {CorrelationId}{Lookup}), so this {Kind} note was not sent. SQLTriage never opens a new incident for a reminder or a resolved note.",
                            notification.AlertName, correlationId, lookupFailure is string why ? $"; the lookup failed ({why})" : "", kindText);
                        return lookupFailure is string failed
                            ? new ChannelDispatchResult(channel, false, $"Could not look up the open incident ({failed}), so the {kindText} note was not sent.")
                            : new ChannelDispatchResult(channel, true, $"No open incident was found for this alert, so the {kindText} note was not sent.");
                    }
                    incidentData["correlation_id"] = correlationId;
                }

                var json = JsonSerializer.Serialize(incidentData);
                using var request = ServiceNowRequest(HttpMethod.Post, url, basicAuth, json);

                var response = await _httpClient.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    var responseBody = await response.Content.ReadAsStringAsync();
                    _logger.LogInformation("ServiceNow incident created: {AlertName}. Response: {Response}",
                        notification.AlertName, ChannelErrorText.Body(responseBody, secrets));
                    return new ChannelDispatchResult(channel, true, "Incident created.");
                }
                else
                {
                    var body = await response.Content.ReadAsStringAsync();
                    _logger.LogWarning("ServiceNow returned {StatusCode}: {Body}", (int)response.StatusCode, ChannelErrorText.Body(body, secrets));
                    return new ChannelDispatchResult(channel, false,
                        $"HTTP {(int)response.StatusCode}");   // INV-LE R2-2: the body goes to the log only
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to create ServiceNow incident: {AlertName}", notification.AlertName);
                return new ChannelDispatchResult(channel, false, SafeErrorText.ForResult(ex, _logger));
            }
        }

        /// <summary>A4 (R-H4): the correlation ID of the episode a note belongs to,
        /// <c>sqltriage-{IncidentKey ?? AlertName}-{InstanceName}-{episode opened, yyyyMMddHHmmss UTC}</c>, the same for the
        /// opening, its reminders, an escalation and the resolved note; null for a note with no episode.
        /// <para>Fix round 1 (GATE-4, rows A4-16/A4-17): an ID longer than <see cref="ServiceNowCorrelationIdMax"/> is sent as
        /// <c>sqltriage-h-{first 40 hex of SHA-256 over the raw ID, UTF-8}</c> (52 characters), so a long alert name on a long
        /// instance name still fits the field and the lookup still finds it. This ONE function computes the ID for the create
        /// POST and every lookup GET. Pinned by IncidentChannelLifecycleTests.</para></summary>
        internal static string? ServiceNowCorrelationId(AlertNotification n)
        {
            if (n.EpisodeOpenedAtUtc is not DateTime opened) return null;
            var raw = $"sqltriage-{n.IncidentKey ?? n.AlertName}-{n.InstanceName}-{opened.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)}";
            if (raw.Length <= ServiceNowCorrelationIdMax) return raw;
            var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            return "sqltriage-h-" + Convert.ToHexString(hash)[..40].ToLowerInvariant();
        }

        /// <summary>The longest correlation ID sent. ServiceNow's <c>task.correlation_id</c> is BELIEVED to be a string of at
        /// most 100 characters (read, not run: no ServiceNow instance here); a longer value, if truncated on insert, would never
        /// match the exact-match lookup.</summary>
        internal const int ServiceNowCorrelationIdMax = 100;

        private static HttpRequestMessage ServiceNowRequest(HttpMethod method, string url, string basicAuth, string? json)
        {
            var request = new HttpRequestMessage(method, url);
            if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", basicAuth);
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        /// <summary>A4 (R-H4): the sys_id of the OPEN incident carrying this correlation ID, or null; when the lookup itself
        /// failed, why (<c>HTTP 503</c>, or the type of the exception it threw). The body is parsed only with
        /// <c>JsonDocument.Parse</c>, and a failure body goes only through <c>ChannelErrorText.Body</c> to the log
        /// (ChannelBodyCensusTests).</summary>
        private async Task<(string? SysId, string? Failure)> FindOpenServiceNowIncidentAsync(
            string tableUrl, string correlationId, string basicAuth, string[] secrets)
        {
            var query = Uri.EscapeDataString($"correlation_id={correlationId}^active=true");
            using var request = ServiceNowRequest(HttpMethod.Get, $"{tableUrl}?sysparm_query={query}&sysparm_fields=sys_id&sysparm_limit=1", basicAuth, null);
            HttpResponseMessage? response = null;
            string body;
            try
            {
                response = await _httpClient.SendAsync(request);
                body = await response.Content.ReadAsStringAsync();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Fix round 1 (GATE-1, rows A4-13/A4-14): a lookup that THROWS (a reset connection, a name that does not
                // resolve, the HttpClient timeout) is a failed lookup like a refused one, so an opening still creates its
                // incident and a reminder or a resolved note is not sent. Only the exception's TYPE is logged: nothing here
                // may carry a body or a credential. Pinned by IncidentChannelLifecycleTests.
                response?.Dispose();
                var type = ex.GetType().Name;
                _logger.LogWarning("ServiceNow incident lookup could not be completed ({ExceptionType}).", type);
                return (null, type);
            }
            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("ServiceNow incident lookup returned {StatusCode}: {Body}", (int)response.StatusCode, ChannelErrorText.Body(body, secrets));
                    return (null, $"HTTP {(int)response.StatusCode}");
                }
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object
                        && doc.RootElement.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Array
                        && result.GetArrayLength() > 0 && result[0].ValueKind == JsonValueKind.Object
                        && result[0].TryGetProperty("sys_id", out var id) && id.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(id.GetString()))
                        return (id.GetString(), null);
                }
                catch (JsonException)
                {
                    // Not the table API's answer: treated as no open incident found.
                }
                return (null, null);
            }
        }

        /// <summary>A4 (R-H4): adds a work note to the episode's open incident, or for the resolved note resolves it
        /// (<c>state=6</c>, <c>close_notes</c>, no <c>close_code</c>: close codes differ per instance). A resolve refused
        /// with a 4xx is retried ONCE as a work note only, and the log says the incident is left open for a person to
        /// close.</summary>
        private async Task<ChannelDispatchResult> UpdateServiceNowIncidentAsync(AlertNotification notification, string incidentUrl,
            string workNotes, string basicAuth, string[] secrets)
        {
            const string channel = ChannelNames.ServiceNow;
            var resolved = notification.Kind == AlertNotificationKind.Resolved;
            var fields = new Dictionary<string, string> { ["work_notes"] = workNotes };
            if (resolved)
            {
                fields["state"] = "6";
                fields["close_notes"] = notification.Message;
            }

            var status = await PatchServiceNowAsync(incidentUrl, fields, basicAuth, secrets);
            if (status == null)
            {
                _logger.LogInformation("ServiceNow incident {Action}: {AlertName}", resolved ? "resolved" : "updated", notification.AlertName);
                return new ChannelDispatchResult(channel, true, resolved ? "Incident resolved." : "Incident updated.");
            }
            if (!resolved || status < 400 || status >= 500)
                return new ChannelDispatchResult(channel, false, $"HTTP {status}");

            var retry = await PatchServiceNowAsync(incidentUrl, new Dictionary<string, string> { ["work_notes"] = workNotes }, basicAuth, secrets);
            _logger.LogWarning("ServiceNow refused to resolve the incident for {AlertName} (HTTP {StatusCode}). The resolved note {Outcome}, and the incident is left open for a person to close.",
                notification.AlertName, status, retry == null ? "was added as a work note" : $"could not be added either (HTTP {retry})");
            return retry == null
                ? new ChannelDispatchResult(channel, true, $"ServiceNow refused to resolve the incident (HTTP {status}); the note was added and the incident is left open for a person to close.")
                : new ChannelDispatchResult(channel, false, $"HTTP {retry}");
        }

        /// <summary>One PATCH of an incident; null on success, else the HTTP status (the body goes to the log only).</summary>
        private async Task<int?> PatchServiceNowAsync(string incidentUrl, Dictionary<string, string> fields, string basicAuth, string[] secrets)
        {
            using var request = ServiceNowRequest(HttpMethod.Patch, incidentUrl, basicAuth, JsonSerializer.Serialize(fields));
            using var response = await _httpClient.SendAsync(request);
            if (response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadAsStringAsync();
            _logger.LogWarning("ServiceNow incident update returned {StatusCode}: {Body}", (int)response.StatusCode, ChannelErrorText.Body(body, secrets));
            return (int)response.StatusCode;
        }

        public async Task<(bool Success, string Message)> TestServiceNowAsync()
        {
            var cfg = _config.ServiceNow;
            if (string.IsNullOrEmpty(cfg.InstanceUrl))
                return (false, "ServiceNow instance URL is not configured.");
            if (string.IsNullOrEmpty(DecryptIfNeeded(cfg.Username)))
                return (false, "ServiceNow username is not configured.");

            try
            {
                // Test connectivity by querying the table API (GET, no incident created)
                var instanceUrl = cfg.InstanceUrl.TrimEnd('/');
                var username = DecryptIfNeeded(cfg.Username);
                var password = DecryptIfNeeded(cfg.Password);
                var table = string.IsNullOrEmpty(cfg.Table) ? "incident" : cfg.Table;
                var url = $"{instanceUrl}/api/now/table/{table}?sysparm_limit=1";

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                var authBytes = Encoding.ASCII.GetBytes($"{username}:{password}");
                var secrets = new[] { password, $"{username}:{password}", Convert.ToBase64String(authBytes) };
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));
                request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

                var response = await _httpClient.SendAsync(request);
                if (response.IsSuccessStatusCode)
                    // N-3 (2026-08-22). This said "Table 'x' is accessible", which a person reads
                    // as "the Test button proved my alerts will land". It proved no such thing:
                    // the probe above is an HTTP GET of one row, and SendServiceNowAsync POSTs an
                    // incident to the same table. A read-only ACL passes this test and fails every
                    // alert. The sentence now claims exactly the verb that was exercised. A true
                    // create probe would have to create and close a canary incident in the
                    // client's ServiceNow instance, which is a side effect nobody asked for and
                    // is Adrian's ruling to make, not this method's.
                    return (true,
                        $"Read table '{table}' on {instanceUrl} with an HTTP GET, using these credentials. "
                        + "That proves READ access to the table. It does not prove this account can CREATE "
                        + "incidents: alerts POST to the same table, and a read-only ACL will fail there. "
                        + "Reminders and the resolved note need this READ access too: they find the alert's open "
                        + "incident by its correlation ID, then update it.");
                else
                {
                    var body = await response.Content.ReadAsStringAsync();
                    _logger.LogWarning("ServiceNow test returned {StatusCode}: {Body}", (int)response.StatusCode, ChannelErrorText.Body(body, secrets));
                    return (false, $"ServiceNow returned {(int)response.StatusCode}");   // INV-LE R2-2: the body goes to the log only
                }
            }
            catch (Exception ex)
            {
                return (false, "ServiceNow test failed: " + SafeErrorText.ForSharedStore(ex, _logger));
            }
        }

        // ──────────────── WhatsApp ────────────────

        private async Task<ChannelDispatchResult> SendWhatsAppAsync(AlertNotification notification)
        {
            const string channel = ChannelNames.WhatsApp;
            try
            {
                var cfg = _config.WhatsApp;
                var accessToken = DecryptIfNeeded(cfg.AccessToken);

                if (string.IsNullOrEmpty(cfg.PhoneNumberId) || string.IsNullOrEmpty(accessToken))
                {
                    _logger.LogWarning("WhatsApp not fully configured — skipping");
                    return new ChannelDispatchResult(channel, false, "Phone Number ID or Access Token not configured.");
                }

                // N-4 (2026-08-22). This guard used to count the RAW list while the loop below
                // filtered blanks out of it, so RecipientNumbers = ["  ", ""] passed the guard,
                // sent nothing, collected no failures, and returned SUCCESS with the detail
                // "Sent to 0 recipient(s)." The one line an operator reads after a typo in the
                // recipients box said the alert had been delivered. Filter first, then guard on
                // what is actually sendable.
                var recipients = cfg.RecipientNumbers
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(n => n.Trim())
                    .ToList();

                if (recipients.Count == 0)
                {
                    _logger.LogWarning("No usable WhatsApp recipient numbers configured, skipping");
                    return new ChannelDispatchResult(channel, false,
                        "No usable recipient numbers configured (every entry is blank).");
                }

                var url = $"https://graph.facebook.com/v21.0/{cfg.PhoneNumberId}/messages";
                var failures = new List<string>();
                var sentCount = 0;

                foreach (var recipient in recipients)
                {
                    try
                    {
                        var payload = BuildWhatsAppPayload(cfg, notification, recipient);
                        var json = JsonSerializer.Serialize(payload);

                        using var request = new HttpRequestMessage(HttpMethod.Post, url)
                        {
                            Content = new StringContent(json, Encoding.UTF8, "application/json")
                        };
                        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

                        var response = await _httpClient.SendAsync(request);
                        if (response.IsSuccessStatusCode)
                        {
                            sentCount++;
                            _logger.LogInformation("WhatsApp alert sent: {AlertName} to {Recipient}",
                                notification.AlertName, recipient);
                        }
                        else
                        {
                            var body = await response.Content.ReadAsStringAsync();
                            _logger.LogWarning("WhatsApp API returned {StatusCode} for {Recipient}: {Body}",
                                (int)response.StatusCode, recipient, ChannelErrorText.Body(body, new[] { accessToken }));
                            failures.Add($"{recipient}: HTTP {(int)response.StatusCode}");
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to send WhatsApp alert to {Recipient}", recipient);
                        failures.Add($"{recipient}: {SafeErrorText.ForResult(ex, _logger)}");
                    }
                }

                // "no failures" is not "delivered". Success is a POSITIVE delivery count and
                // nothing else (verify-cardinality-not-just-presence).
                if (failures.Count == 0 && sentCount > 0)
                    return new ChannelDispatchResult(channel, true, $"Sent to {sentCount} recipient(s).");

                if (failures.Count == 0)
                    return new ChannelDispatchResult(channel, false,
                        "No message was sent and no error was reported. Nothing was delivered.");

                return new ChannelDispatchResult(channel, false,
                    $"{sentCount} sent, {failures.Count} failed — {string.Join("; ", failures)}");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send WhatsApp alert: {AlertName}", notification.AlertName);
                return new ChannelDispatchResult(channel, false, SafeErrorText.ForResult(ex, _logger));
            }
        }

        private static object BuildWhatsAppPayload(WhatsAppChannelConfig cfg, AlertNotification notification, string recipient)
        {
            if (!string.IsNullOrEmpty(cfg.TemplateName))
            {
                // Template message — required for business-initiated conversations
                return new
                {
                    messaging_product = "whatsapp",
                    to = recipient,
                    type = "template",
                    template = new
                    {
                        name = cfg.TemplateName,
                        language = new { code = string.IsNullOrEmpty(cfg.TemplateLanguage) ? "en_US" : cfg.TemplateLanguage },
                        components = new[]
                        {
                            new
                            {
                                type = "body",
                                parameters = new object[]
                                {
                                    new { type = "text", text = notification.Severity.ToUpper() },
                                    new { type = "text", text = notification.AlertName },
                                    new { type = "text", text = notification.Metric },
                                    new { type = "text", text = notification.CurrentValueText },
                                    new { type = "text", text = notification.ThresholdText },
                                    new { type = "text", text = notification.InstanceName ?? Environment.MachineName },
                                    new { type = "text", text = notification.TriggeredAt.ToString("yyyy-MM-dd HH:mm:ss") }
                                }
                            }
                        }
                    }
                };
            }
            else
            {
                // Plain text message — only works within 24-hour customer-service window
                // A3/R-M4: a task note's text is its subject and its task facts, never a reading or a threshold.
                var text = notification.TaskRun is { } task
                    ? $"*{task.Subject}*\n\n{task.FactLines()}"
                    : $"*[{notification.Severity.ToUpper()}] {notification.AlertName}*\n\n" +
                           $"Metric: {notification.Metric}\n" +
                           $"Value: {notification.CurrentValueText} (threshold: {notification.ThresholdText})\n" +
                           $"Instance: {notification.InstanceName ?? "N/A"}\n" +
                           $"Time: {notification.TriggeredAt:yyyy-MM-dd HH:mm:ss} UTC\n\n" +
                           notification.Message;

                return new
                {
                    messaging_product = "whatsapp",
                    to = recipient,
                    type = "text",
                    text = new { body = text }
                };
            }
        }

        public async Task<(bool Success, string Message)> TestWhatsAppAsync()
        {
            var cfg = _config.WhatsApp;
            var accessToken = DecryptIfNeeded(cfg.AccessToken);

            if (string.IsNullOrEmpty(cfg.PhoneNumberId))
                return (false, "WhatsApp Phone Number ID is not configured.");
            if (string.IsNullOrEmpty(accessToken))
                return (false, "WhatsApp Access Token is not configured.");
            // N-4: counting the raw list here let an all-blank recipients box reach a send that
            // delivered nothing and reported success.
            if (!cfg.RecipientNumbers.Any(n => !string.IsNullOrWhiteSpace(n)))
                return (false, "No usable recipient phone numbers configured (every entry is blank).");

            var test = new AlertNotification
            {
                AlertName = "WhatsApp Test",
                Metric = "test",
                Severity = "info",
                Message = "This is a test notification from SQLTriage. If you received this message, WhatsApp is configured correctly.",
                InstanceName = Environment.MachineName
            };
            var result = await SendWhatsAppAsync(test);
            return result.Success
                ? (true, result.Detail)
                : (false, $"WhatsApp test failed: {result.Detail}");
        }

        // ──────────────── Helpers ────────────────

        private static bool MeetsSeverity(string actual, string minimum)
        {
            var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["info"] = 0,
                ["warning"] = 1,
                ["critical"] = 2
            };

            if (!order.TryGetValue(actual, out var actualLevel)) actualLevel = 0;
            if (!order.TryGetValue(minimum, out var minLevel)) minLevel = 0;

            return actualLevel >= minLevel;
        }

        private static string DecryptIfNeeded(string? value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            if (CredentialProtector.IsEncrypted(value))
                return CredentialProtector.Decrypt(value);
            return value;
        }
    }
}
