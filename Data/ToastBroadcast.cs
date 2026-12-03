/* In the name of God, the Merciful, the Compassionate */

using System;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Services;

namespace SQLTriage.Data
{
    /// <summary>
    /// The ONE route for a toast raised OUTSIDE any circuit: the alert engine, the scheduled-task engine and the
    /// once-per-process install notices. A SINGLETON (one per process; server mode forwards the desktop container's
    /// INSTANCE, so the desktop window and every LAN browser hear the same engine toasts and nothing else).
    ///
    /// <para><b>INV-T2 (lane toast-broadcast-to-every-circuit, 2026-10-27).</b> A toast raised outside any circuit is
    /// painted only in circuits whose caller may see it, and that rule is decided in ONE method,
    /// <see cref="ToastService.AdmitsBroadcast"/>. This class decides nothing about audience: it carries the RAW payload
    /// (kind, title, message, duration, alert flag) exactly as the engine said it, and every scoped
    /// <see cref="ToastService"/> that is subscribed composes its OWN copy for its own host
    /// (<c>ToastService.ComposeForThisCircuit</c>). Nothing here formats text once for everybody.</para>
    ///
    /// <para><b>INV-T3.</b> No code path raises a toast except through a circuit's own scoped
    /// <see cref="ToastService"/> (INV-T1) or through this class (INV-T2). Guards, by their REAL names:
    /// <c>ToastRoutingCensusTests</c> (IL + reflection: no non-component type holds a <c>ToastService</c>; the callers
    /// of this class are exactly the engine list; only <c>ToastService</c> subscribes to <see cref="OnShow"/>; no
    /// singleton event carries one caller's toast to every circuit) and <c>ToastRoutingBehaviourTests</c> (two scopes,
    /// admit/deny, dispose).</para>
    ///
    /// <para><b>Enabled is install-wide on purpose</b> (critic C4): the nav Notifications switch is an admin's
    /// install setting (written only under <c>IsAuthorized("settings")</c>, persisted in UserSettings), so it lives
    /// here and every scoped <see cref="ToastService.Enabled"/> forwards to it. The flood mute is NOT here: it is per
    /// circuit, on <see cref="ToastService"/>.</para>
    /// </summary>
    public sealed class ToastBroadcast
    {
        private readonly ILogger<ToastBroadcast>? _logger;

        /// <summary>One constructor: DI supplies the logger; tests and hand-built engines pass nothing.</summary>
        public ToastBroadcast(ILogger<ToastBroadcast>? logger = null)
        {
            _logger = logger;
        }

        /// <summary>
        /// The RAW payload of every broadcast, raised once per Show* call. Product subscriber: <see cref="ToastService"/>
        /// ONLY (its constructor subscribes, its Dispose unsubscribes; <c>ToastRoutingCensusTests</c> pins the set).
        /// A component must never subscribe here directly: that would paint engine toasts without asking
        /// <see cref="ToastService.AdmitsBroadcast"/>. Tests subscribe to read what an engine raised.
        /// </summary>
        public event Action<ToastNotification>? OnShow;

        /// <summary>The install-wide Notifications switch (nav, persisted via UserSettings). When false every scoped
        /// <see cref="ToastService"/> suppresses Success/Info/Warning/Alert toasts and keeps Error (see its gate).</summary>
        public bool Enabled { get; set; } = true;

        public void ShowSuccess(string title, string message = "", int duration = 3000)
            => Raise(new ToastNotification { Type = ToastType.Success, Title = title, Message = message, Duration = duration });

        public void ShowError(string title, string message = "", int duration = 5000)
            => Raise(new ToastNotification { Type = ToastType.Error, Title = title, Message = message, Duration = duration, IsAlert = false });

        public void ShowWarning(string title, string message = "", int duration = 4000)
            => Raise(new ToastNotification { Type = ToastType.Warning, Title = title, Message = message, Duration = duration });

        public void ShowInfo(string title, string message = "", int duration = 3000)
            => Raise(new ToastNotification { Type = ToastType.Info, Title = title, Message = message, Duration = duration });

        /// Alert-sourced toast: smaller, subject to each circuit's own flood mute.
        public void ShowAlert(string title, string message = "", bool critical = false, int duration = 6000)
            => Raise(new ToastNotification { Type = critical ? ToastType.Error : ToastType.Warning, Title = title, Message = message, Duration = duration, IsAlert = true });

        // ── INV-LE failure overloads (lane bundle-lan-error-text, mirrored here at the merge, 2026-10-27) ──────────────
        // Exactly the two the engines call: ScheduledTaskEngine's ShowError(title, ex, context:, duration:) and
        // ShowErrorDetail(title, detail, context:, duration:), AlertEvaluationService.ShowEngineToast's
        // ShowErrorDetail(title, detail, duration:, suffix:). Each LOGS the full text ONCE, here, under one reference,
        // and raises the RAW failure (ToastNotification.Failure) with a SAFE Message (the house sentence or FixHint, so a
        // direct subscriber fails closed). Every receiving ToastService recomposes it for its OWN host
        // (ToastService.ComposeForThisCircuit): the desktop window shows the redacted message, a LAN circuit the house
        // sentence naming the same reference. Guard: ToastFailureTextTests.

        /// <summary>An engine's error toast for a handled exception (INV-LE): logged once, composed per circuit.</summary>
        public void ShowError(string title, Exception ex, string? context = null, FixContext ctx = FixContext.CheckRun,
            string? authType = null, int duration = 5000)
        {
            SafeErrorText.Compose(ex, false, _logger, ctx, authType, title, out var reference);
            RaiseFailure(title, duration, new ToastFailure
            {
                Exception = ex, Context = context, Fix = ctx, AuthType = authType, Reference = reference,
            });
        }

        /// <summary>An engine's error toast for failure TEXT (a channel's detail, joined delivery issues): logged once,
        /// composed per circuit; <paramref name="suffix"/> is shown to every circuit.</summary>
        public void ShowErrorDetail(string title, string? detail, string? context = null, int duration = 5000, string? suffix = null)
        {
            SafeErrorText.ComposeText(detail, false, _logger, title, out var reference);
            RaiseFailure(title, duration, new ToastFailure
            {
                Detail = detail, Context = context, Suffix = suffix, Reference = reference,
            });
        }

        private void RaiseFailure(string title, int duration, ToastFailure failure)
            => Raise(new ToastNotification
            {
                Type = ToastType.Error, Title = title, Message = failure.TextFor(fullText: false), Duration = duration,
                IsAlert = false, Failure = failure,
            });

        // INV-LE's process-wide mark (MarkReachesBrowserCircuits / ReachesBrowserCircuits) was DELETED by lane
        // bundle-operator-error-text M5: text a desktop circuit wrote into a process-shared store BEFORE server mode set
        // the mark kept full text, and a LAN circuit read it after. Shared-store text now never carries full text
        // (SafeErrorText.ForSharedStore(ex, log)); toasts never needed the mark (each circuit composes its own).
        // Guard: SharedStoreBeforeMarkTests.

        /// <summary>
        /// Hands the raw payload to every subscribed circuit, each in isolation: one circuit whose handler throws (a
        /// torn-down renderer, a broken consumer) must not stop the toast reaching the others, and must not throw
        /// into the engine that raised it. Logged once here, never per circuit.
        /// </summary>
        private void Raise(ToastNotification raw)
        {
            var handlers = OnShow;
            if (handlers == null) return;
            foreach (var d in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<ToastNotification>)d)(raw);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning("A toast subscriber failed while receiving the broadcast \"{Title}\" ({ExceptionType}); the other circuits still received it.",
                        raw.Title, ex.GetType().Name);
                }
            }
        }
    }
}
