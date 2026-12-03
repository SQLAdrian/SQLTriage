/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Services;

namespace SQLTriage.Data
{
    /// <summary>
    /// ONE CIRCUIT'S toast host. <b>SCOPED</b> (lane toast-broadcast-to-every-circuit, 2026-10-27): one instance per DI
    /// scope, so one per Blazor Server circuit and one for the desktop BlazorWebView. Until that lane it was a
    /// SINGLETON, and server mode forwarded the WPF container's instance into the Kestrel container, so a toast raised
    /// by one browser's action was painted in the desktop window and in every other LAN browser, and one browser's
    /// flood mute silenced all of them.
    ///
    /// <para><b>INV-T1.</b> A toast raised by code running in a circuit is painted ONLY in that circuit's
    /// <c>ToastContainer</c>: every <c>@inject ToastService</c> reaches its own circuit's instance, with no call-site
    /// change. <b>INV-T2.</b> A toast raised outside any circuit goes through the singleton <see cref="ToastBroadcast"/>,
    /// and this instance admits it only through <see cref="AdmitsBroadcast"/>, the ONE audience method.
    /// <b>INV-T3.</b> There is no third route: a singleton that must report ONE caller's result takes a per-call sink
    /// from that caller (<c>DiagnosticScriptRunner.ExecuteScriptAsync</c>'s upload callback,
    /// <c>SqlAssessmentService</c>'s upload-failure callback), never a <c>ToastService</c> and never a singleton event.
    /// Guards, by their REAL names: <c>ToastRoutingCensusTests</c> (IL + reflection over the product and the three
    /// hosts' registrations) and <c>ToastRoutingBehaviourTests</c> / <c>ToastRoutingHostDiTests</c>.</para>
    ///
    /// <para>Never register this AddSingleton and never forward an INSTANCE of it between containers
    /// (<c>ServerModeService.RegisterSharedSingletons</c> forwards <see cref="ToastBroadcast"/> instead; the
    /// <c>KeyboardShortcutService</c> precedent). A singleton that takes this type in its constructor would capture the
    /// ROOT scope's instance, which no circuit's container subscribes to: that toast would be painted nowhere.</para>
    /// </summary>
    public class ToastService : IDisposable
    {
        private readonly ToastBroadcast _broadcast;
        private readonly Func<bool> _admitsBroadcast;
        private bool _disposed;

        public event Action<ToastNotification>? OnShow;

        // INV-LE (lane bundle-lan-error-text; reshaped at the merge with lane toast-broadcast-to-every-circuit,
        // 2026-10-27). Failure text a toast carries shows in full only when THIS circuit is the desktop window
        // (_host not browser-hosted). Since this type became scoped, an instance belongs to exactly one circuit
        // (INV-T1), so its host is the host of everyone who sees its toasts: the per-instance "was I handed to a
        // browser host" latch is gone from this class. Engine toasts are composed HERE too, per receiving circuit,
        // from the raw failure ToastBroadcast carries (ComposeForThisCircuit), so a LAN circuit gets the house
        // sentence and the desktop window the full text, from one payload logged once. Text written to a
        // PROCESS-SHARED store, which every circuit reads, never reads this flag: it goes through
        // SafeErrorText.ForSharedStore(ex, log), never full text (lane bundle-operator-error-text M5 deleted the
        // process-wide latch, which let text written before server mode started keep full text for a LAN reader).
        // Null host (a test's "new ToastService()") fails closed. Guards: ToastFailureTextTests,
        // SharedStoreBeforeMarkTests, ComponentExceptionTextCensusTests.
        private readonly HostEnvironmentInfo? _host;
        private readonly ILogger? _log;

        /// <summary>
        /// A circuit-less instance with its own private <see cref="ToastBroadcast"/> (tests, hand-built pages). It admits
        /// every broadcast of that private bus, and with no host it never shows raw failure text (fails closed). Kept so
        /// the 57 test sites that build one stay unchanged (critic C8).
        /// </summary>
        public ToastService() : this(new ToastBroadcast(), static () => true)
        {
        }

        /// <summary>
        /// THE DI constructor (the only public one with parameters: MS.DI picks it in every host, and the parameterless
        /// one above is a subset of it, so the choice is never ambiguous; critic C1). <paramref name="userState"/> is
        /// this scope's own <see cref="AppUserState"/> (scoped in all three hosts, registered by AddSharedServices); null
        /// admits. <paramref name="host"/> is this container's <see cref="HostEnvironmentInfo"/>, which decides whether
        /// failure text may show in full (INV-LE); null fails closed. Both are optional so a container that lacks one
        /// still builds THIS constructor: falling back to the parameterless one would give the circuit a private bus,
        /// and engine toasts would be painted nowhere.
        /// </summary>
        public ToastService(ToastBroadcast broadcast, AppUserState? userState = null, HostEnvironmentInfo? host = null,
            ILogger<ToastService>? logger = null)
            : this(broadcast, AudienceRuleFor(userState), host, logger)
        {
        }

        /// <summary>Test seam: the audience predicate injected directly, so a test can make it DENY.</summary>
        internal ToastService(ToastBroadcast broadcast, Func<bool> admitsBroadcast, HostEnvironmentInfo? host = null,
            ILogger? logger = null)
        {
            _broadcast = broadcast ?? throw new ArgumentNullException(nameof(broadcast));
            _admitsBroadcast = admitsBroadcast ?? throw new ArgumentNullException(nameof(admitsBroadcast));
            _host = host;
            _log = logger;
            _broadcast.OnShow += OnBroadcast;
        }

        /// <summary>
        /// The audience rule's one source (critic C7, ruled 2026-10-27): an engine toast is painted in a circuit whose
        /// caller may VIEW RESULTS. There is no per-page view permission for /alerts or /scheduled-tasks
        /// (<c>RbacService</c> makes <c>view_results</c> true for every role, and no product code asks any
        /// <c>view_*</c> question), so this is the existing check, called, not copied: today every circuit that can
        /// see results sees engine toasts, exactly as before, and a future view permission lands HERE. The desktop
        /// window always qualifies (<c>AppUserState.IsAuthorized</c> answers true off the browser host). "Every
        /// signed-in circuit" was REJECTED: it would silence the desktop and RBAC-off LAN viewers, who are not signed in.
        /// </summary>
        private static Func<bool> AudienceRuleFor(AppUserState? userState)
            => userState == null ? static () => true : () => userState.IsAuthorized("view_results");

        /// <summary>
        /// INV-T2's ONE audience method: whether a toast raised outside any circuit is painted in THIS circuit. A check
        /// that throws (a torn-down scope) answers no: an engine toast is a notice, and the Alerts and Scheduled Tasks
        /// pages still carry the same facts. Every broadcast reaches this circuit only through here
        /// (<c>ToastRoutingCensusTests</c> pins the call from <see cref="OnBroadcast"/>).
        /// </summary>
        public bool AdmitsBroadcast()
        {
            try { return _admitsBroadcast(); }
            catch (Exception) { return false; }
        }

        private void OnBroadcast(ToastNotification raw)
        {
            if (!AdmitsBroadcast()) return;
            Show(ComposeForThisCircuit(raw));
        }

        /// <summary>
        /// The receiving side's ONE composition step (critic C1). The broadcast carries the engine's RAW payload, and
        /// each circuit builds its OWN notification from it: its own Id and its own IsVisible, so one circuit
        /// dismissing a toast cannot hide another circuit's copy. A raw FAILURE (an engine's handled exception or
        /// remote failure detail, <see cref="ToastNotification.Failure"/>) is composed for THIS circuit's host
        /// (<see cref="ShowsFullFailureText"/>, INV-LE) under the reference ToastBroadcast already logged once; any
        /// other message passes through unchanged.
        /// </summary>
        private ToastNotification ComposeForThisCircuit(ToastNotification raw) => new()
        {
            Type = raw.Type,
            Title = raw.Title,
            Message = raw.Failure is { } failure ? failure.TextFor(ShowsFullFailureText) : raw.Message,
            Duration = raw.Duration,
            IsAlert = raw.IsAlert,
        };

        /// <summary>Stops this circuit hearing the broadcast. DI disposes the scoped instance when its circuit ends;
        /// without this the singleton would hold every dead circuit's handler for the life of the process.</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _broadcast.OnShow -= OnBroadcast;
        }

        /// <summary>True when a failure toast painted in THIS circuit may carry raw failure text: the desktop window's
        /// container. Per circuit, because this instance paints only its own circuit (INV-T1).</summary>
        public bool ShowsFullFailureText => _host is { IsBrowserHosted: false };

        /// <summary>
        /// An error toast for a handled exception (INV-LE). The FixHint when one is known; else the redacted message when
        /// <see cref="ShowsFullFailureText"/>; else the house sentence with a log reference. Logged once with that
        /// reference. <paramref name="context"/>, when given, leads the message ("context: text").
        /// </summary>
        public void ShowError(string title, Exception ex, string? context = null, FixContext ctx = FixContext.CheckRun,
            string? authType = null, int duration = 5000)
        {
            var text = SafeErrorText.Compose(ex, ShowsFullFailureText, _log, ctx, authType, title, out _);
            ShowError(title, string.IsNullOrEmpty(context) ? text : context + ": " + text, duration);
        }

        /// <summary>A warning toast for a handled exception: the same rule as the error overload.</summary>
        public void ShowWarning(string title, Exception ex, string? context = null, FixContext ctx = FixContext.CheckRun,
            string? authType = null, int duration = 4000)
        {
            var text = SafeErrorText.Compose(ex, ShowsFullFailureText, _log, ctx, authType, title, out _);
            ShowWarning(title, string.IsNullOrEmpty(context) ? text : context + ": " + text, duration);
        }

        /// <summary>
        /// INV-RA (lane bundle-operator-error-text M1, critic C6): an error toast for a handled exception the CALLER has
        /// already composed and logged once, under <paramref name="reference"/> (<c>SafeErrorText.For(ex, user, log, out
        /// var reference)</c> or <c>SafeErrorText.ForResult(ex, log, out var reference)</c>). The same text rule as
        /// <see cref="ShowError(string, Exception, string?, FixContext, string?, int)"/>, composed for THIS circuit's host,
        /// with NO log line: one failure, one log line, one reference on the page, the journal and the toast. The ONE
        /// shared thing every page catch that both shows and toasts a failure calls (never a second composer on the same
        /// exception). Guards: <c>DoubleComposeCatchCensusTests</c> (a second composer on a catch's exception is red),
        /// <c>ToastFailureTextTests.ShowLoggedError_composes_under_the_callers_reference_and_writes_no_log_line</c>.
        /// </summary>
        public void ShowLoggedError(string title, Exception ex, string reference, string? context = null,
            FixContext ctx = FixContext.CheckRun, string? authType = null, int duration = 5000)
        {
            var text = SafeErrorText.ComposeFor(ex, ShowsFullFailureText, ctx, authType, reference);
            ShowError(title, string.IsNullOrEmpty(context) ? text : context + ": " + text, duration);
        }

        /// <summary>A warning toast for a handled exception already logged under <paramref name="reference"/>: as <see cref="ShowLoggedError"/>.</summary>
        public void ShowLoggedWarning(string title, Exception ex, string reference, string? context = null,
            FixContext ctx = FixContext.CheckRun, string? authType = null, int duration = 4000)
        {
            var text = SafeErrorText.ComposeFor(ex, ShowsFullFailureText, ctx, authType, reference);
            ShowWarning(title, string.IsNullOrEmpty(context) ? text : context + ": " + text, duration);
        }

        /// <summary>
        /// An error toast for failure TEXT that did not come from an exception object (a channel's dispatch detail, a
        /// joined list of delivery issues). The same rule as <see cref="ShowError(string, Exception, string?, FixContext, string?, int)"/>.
        /// </summary>
        public void ShowErrorDetail(string title, string? detail, string? context = null, int duration = 5000, string? suffix = null)
        {
            var text = SafeErrorText.ComposeText(detail, ShowsFullFailureText, _log, title, out _);
            text = string.IsNullOrEmpty(context) ? text : context + ": " + text;
            ShowError(title, string.IsNullOrEmpty(suffix) ? text : text + " " + suffix, duration);
        }

        // Mute: when engaged, suppress ALL alert toasts until MutedUntil - criticals included,
        // because ShowAlert(critical: true) sets Type=Error with IsAlert=true and the test below
        // is on IsAlert. See pages-r1-07 and SuppressedAlertCount. PER CIRCUIT since lane
        // toast-broadcast-to-every-circuit: one browser's flood no longer mutes another's toasts.
        private DateTime _mutedUntil = DateTime.MinValue;
        public bool IsMuted => DateTime.UtcNow < _mutedUntil;
        public DateTime MutedUntil => _mutedUntil;

        /// <summary>
        /// How many alert toasts the mute has dropped since it was last engaged.
        ///
        /// <para>pages-r1-07 (honesty hunt, 2026-08-28): the flood mute suppressed every alert
        /// toast for five minutes and NOTHING anywhere in the tree rendered that state - a
        /// repo-wide grep for IsMuted/MutedUntil returned only the definition here, the single
        /// consumer in ToastContainer, and a test-registry entry recording that the badge had been
        /// removed. The nav bell renders an unrelated flag. So the count exists to be shown: a
        /// suppression an operator cannot see is indistinguishable from silence.</para>
        /// </summary>
        public int SuppressedAlertCount { get; private set; }

        /// <summary>
        /// Raised whenever the mute is engaged or released, and on every alert the mute drops.
        ///
        /// <para>pages-r1-07 / lane9-09 (2026-08-28): without this the badge stated the OPPOSITE of
        /// what it had measured for as long as the flood lasted. A suppressed alert returns from
        /// <see cref="Show"/> before <see cref="OnShow"/> is raised, so the container never
        /// re-rendered while alerts were being dropped: <c>MuteFor</c> zeroes the count, the badge
        /// paints "No alerts have been withheld yet.", and it stays on that sentence - criticals
        /// included - for the whole five-minute window. A disclosure that freezes at zero while the
        /// thing it discloses is happening is the same defect as no disclosure at all.</para>
        ///
        /// <para>Separate from <see cref="OnShow"/> on purpose: OnShow carries a toast to paint, and
        /// a suppressed alert is precisely the case where there is no toast to carry.</para>
        /// </summary>
        public event Action? MuteStateChanged;

        /// <summary>Master notifications switch (nav, persisted via UserSettings).
        /// When false, suppress Success/Info/Warning/Alert toasts.
        ///
        /// <para>CORRECTION (pages-r1-07, 2026-08-28): this comment used to stop there, and both
        /// verdict passes flagged the divergence. The gate below tests
        /// <c>toast.Type != ToastType.Error</c>, and ShowAlert(critical: true) produces
        /// Type=Error - so a CRITICAL ALERT survives this switch too, not just a plain error.
        /// That is the intended behaviour; the doc simply did not say it.</para>
        ///
        /// <para>INSTALL-WIDE (critic C4, 2026-10-27): the value lives on the singleton
        /// <see cref="ToastBroadcast"/>, and this property forwards to it, so an admin's switch reaches every open
        /// circuit, as its sibling install switches do, while the flood mute stays per circuit.</para></summary>
        public bool Enabled
        {
            get => _broadcast.Enabled;
            set => _broadcast.Enabled = value;
        }

        public void MuteFor(int minutes)
        {
            _mutedUntil = DateTime.UtcNow.AddMinutes(minutes);
            SuppressedAlertCount = 0;
            MuteStateChanged?.Invoke();
        }

        public void Unmute()
        {
            _mutedUntil = DateTime.MinValue;
            SuppressedAlertCount = 0;
            MuteStateChanged?.Invoke();
        }

        /// <summary>
        /// Announces that alert toasts are being withheld. Deliberately bypasses BOTH gates
        /// below: a notice that toasts are being suppressed cannot be delivered through the
        /// mechanism doing the suppressing, or it is unreachable in exactly the state it
        /// describes. It is not IsAlert, so it cannot re-trigger flood detection.
        /// </summary>
        public void ShowSuppressionNotice(string title, string message)
            => OnShow?.Invoke(new ToastNotification
            {
                Type = ToastType.Warning,
                Title = title,
                Message = message,
                Duration = 8000,
                IsAlert = false
            });

        public void ShowSuccess(string title, string message = "", int duration = 3000)
            => Show(new ToastNotification { Type = ToastType.Success, Title = title, Message = message, Duration = duration });

        public void ShowError(string title, string message = "", int duration = 5000)
            => Show(new ToastNotification { Type = ToastType.Error, Title = title, Message = message, Duration = duration, IsAlert = false });

        public void ShowWarning(string title, string message = "", int duration = 4000)
            => Show(new ToastNotification { Type = ToastType.Warning, Title = title, Message = message, Duration = duration });

        public void ShowInfo(string title, string message = "", int duration = 3000)
            => Show(new ToastNotification { Type = ToastType.Info, Title = title, Message = message, Duration = duration });

        /// Alert-sourced toast — smaller, subject to flood muting
        public void ShowAlert(string title, string message = "", bool critical = false, int duration = 6000)
            => Show(new ToastNotification { Type = critical ? ToastType.Error : ToastType.Warning, Title = title, Message = message, Duration = duration, IsAlert = true });

        private void Show(ToastNotification toast)
        {
            // Notifications switched off — suppress everything EXCEPT genuine
            // errors. Silent failure is worse than an unwanted toast.
            if (!Enabled && toast.Type != ToastType.Error) return;
            // Muted - suppress alert toasts (never suppress Error from non-alert sources).
            // pages-r1-07: this drops CRITICAL alerts too, since ShowAlert(critical: true) sets
            // Type=Error but also IsAlert=true, and the test is on IsAlert. Counting what is
            // dropped is what lets the container say so instead of the screen just going quiet.
            if (IsMuted && toast.IsAlert)
            {
                SuppressedAlertCount++;
                // Announced, not merely counted. Nothing else here reaches the container on this
                // path - OnShow below is never raised for a dropped alert - so this is the only
                // signal that lets the badge say the number it has just measured.
                MuteStateChanged?.Invoke();
                return;
            }
            OnShow?.Invoke(toast);
        }
    }

    public class ToastNotification
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public ToastType Type { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public int Duration { get; set; } = 3000;
        public bool IsVisible { get; set; }
        /// True when this toast was fired by the alert evaluation engine
        public bool IsAlert { get; set; }

        /// <summary>
        /// The RAW failure behind a broadcast toast (set only by <see cref="ToastBroadcast"/>'s failure overloads; null on
        /// every toast a circuit paints). <see cref="Message"/> on the raw payload is already the SAFE text (fails closed
        /// for any direct subscriber); each receiving <see cref="ToastService"/> recomposes from this for its own host.
        /// </summary>
        public ToastFailure? Failure { get; set; }
    }

    /// <summary>
    /// A handled failure carried raw on a broadcast (merge of lanes toast-broadcast-to-every-circuit and
    /// bundle-lan-error-text, 2026-10-27; INV-LE + INV-T2). The full text was logged ONCE by <see cref="ToastBroadcast"/>
    /// under <see cref="Reference"/>; <see cref="TextFor"/> composes, WITHOUT logging again, what one circuit may show.
    /// </summary>
    public sealed class ToastFailure
    {
        /// <summary>The handled exception, or null when the failure is <see cref="Detail"/> text.</summary>
        public Exception? Exception { get; init; }
        /// <summary>Failure text that did not come from an exception object (a channel's dispatch detail).</summary>
        public string? Detail { get; init; }
        /// <summary>Leads the composed text ("context: text").</summary>
        public string? Context { get; init; }
        /// <summary>Follows the composed text ("text suffix"), shown to every circuit.</summary>
        public string? Suffix { get; init; }
        /// <summary>Which FixHint family applies to <see cref="Exception"/>.</summary>
        public FixContext Fix { get; init; } = FixContext.CheckRun;
        public string? AuthType { get; init; }
        /// <summary>The log reference the broadcast's one log line carries.</summary>
        public string Reference { get; init; } = string.Empty;

        /// <summary>The text one circuit may show: the SafeErrorText rule with this failure's own reference.</summary>
        public string TextFor(bool fullText)
        {
            var text = Exception is not null
                ? SafeErrorText.ComposeFor(Exception, fullText, Fix, AuthType, Reference)
                : SafeErrorText.ComposeTextFor(Detail, fullText, Reference);
            text = string.IsNullOrEmpty(Context) ? text : Context + ": " + text;
            return string.IsNullOrEmpty(Suffix) ? text : text + " " + Suffix;
        }
    }

    public enum ToastType
    {
        Success,
        Error,
        Warning,
        Info
    }
}
