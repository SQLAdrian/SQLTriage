/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Threading;
using SQLTriage.Data.Services;

namespace SQLTriage.Data
{
    /// <summary>What a periodic trigger (a timer tick, a refresh event, a delay loop) should do right now.</summary>
    public enum RefreshTickDecision
    {
        /// <summary>Start the load.</summary>
        Load,

        /// <summary>A load this component owns is already running; the tick does nothing.</summary>
        SkipLoadInFlight,

        /// <summary>No browser is attached to this circuit; the tick does nothing.</summary>
        SkipDisconnected,
    }

    // BM:PeriodicRefreshGate - one tick, at most one load, and none for a circuit nobody is watching
    /// <summary>
    /// THE SHARED GUARD every periodic trigger in a component passes through before it starts a data
    /// load. INVARIANT (lane <c>refresh-has-no-inflight-guard</c>, 2026-09-22): <b>no timer-driven
    /// refresh may begin a data load while a load it would duplicate is in flight, and no refresh runs
    /// for a circuit no browser is attached to.</b> Exercised in <c>PeriodicRefreshGateTests</c>; the
    /// sites that must consult it are listed in <c>PeriodicRefreshGateSiteTests</c> (a character
    /// tripwire, not a structural census - it says so in its own comment).
    ///
    /// <para><b>Why this exists, measured.</b> On 2026-09-11 a throwaway <c>--server</c> logged 8
    /// <c>LoadData START</c> and 4 <c>LoadData COMPLETE</c> in about three minutes for ONE tab, with two
    /// completions 2.26 s apart from concurrent loads: the shared <c>AutoRefreshService</c> timer fired
    /// every 15 s and nothing asked whether the previous load had finished. The installed service also
    /// kept starting full 20-panel loads after the browser closed, because Blazor retains a
    /// disconnected circuit (default three minutes) and the component stays subscribed until it is
    /// disposed.</para>
    ///
    /// <para><b>State and decision are split on purpose.</b> The component's load method marks a load
    /// in flight with <see cref="EnterLoad"/> (a <c>using</c>, so every early return, exception and
    /// cancellation clears it). The SKIP is decided by <see cref="DecideTick"/> at the TIMER's entry
    /// only. A user-initiated reload never asks <see cref="DecideTick"/>, so it is never skipped; it goes
    /// through <see cref="BeginUserLoad"/>, which cancels whatever load is running - including a timer
    /// load, because <see cref="CreateTimerLoadSource"/> links the timer's token to the same
    /// generation.</para>
    ///
    /// <para><b>Semantics: SKIP the tick.</b> A tick that arrives while a load runs does nothing: the
    /// running load delivers fresh data anyway, and queueing a follow-up would double the work on
    /// exactly the slow host that caused the overlap. The next tick after completion loads.</para>
    ///
    /// <para><b>Threading.</b> <see cref="DecideTick"/> and <see cref="EnterLoad"/> are meant to be
    /// called on the component's dispatcher (inside <c>InvokeAsync</c>), with no <c>await</c> between
    /// them, so no other tick can interleave. The counter is still maintained with
    /// <see cref="Interlocked"/> so a read from another thread is never torn.</para>
    ///
    /// <para>Not registered in DI and not shared: one instance per component instance, like
    /// <see cref="DashboardInitGate"/>.</para>
    /// </summary>
    public sealed class PeriodicRefreshGate : IDisposable
    {
        private readonly CircuitConnectionState? _connection;
        private readonly object _generationLock = new();
        private CancellationTokenSource? _generation;
        // The timer tokens handed out since the current generation began (CreateTimerLoadSource), so an abandon marks
        // them too (MarkGenerationAbandoned). Cleared when a new generation starts; guarded by _generationLock.
        private readonly System.Collections.Generic.List<CancellationToken> _timerTokens = new();
        private const int MaxTimerTokensKept = 16;
        private int _loadsInFlight;
        private bool _disposed;

        /// <param name="connection">
        /// The circuit's connection state. <c>null</c> (a host with no circuit, or a test) means
        /// CONNECTED: a host that cannot say whether a browser is attached keeps refreshing exactly as
        /// it did before this class existed.
        /// </param>
        public PeriodicRefreshGate(CircuitConnectionState? connection)
        {
            _connection = connection;
        }

        /// <summary>A gate with no connection state: always CONNECTED (the WPF desktop, and tests of the in-flight half).</summary>
        public PeriodicRefreshGate() : this(null)
        {
        }

        /// <summary>How many loads this component currently has running (a cancelled load counts until it returns).</summary>
        public int LoadsInFlight => Volatile.Read(ref _loadsInFlight);

        /// <summary>Whether a browser is attached to this circuit, as far as this host can tell.</summary>
        public bool IsConnected => _connection?.IsConnected ?? true;

        /// <summary>
        /// The one decision a periodic trigger makes before it starts a load. A detached circuit is
        /// checked first: no work for a browser that is not there, whatever else is true.
        /// </summary>
        public RefreshTickDecision DecideTick()
        {
            if (!IsConnected) return RefreshTickDecision.SkipDisconnected;
            if (LoadsInFlight > 0) return RefreshTickDecision.SkipLoadInFlight;
            return RefreshTickDecision.Load;
        }

        /// <summary>
        /// Marks a load in flight until the returned scope is disposed. Use it with <c>using</c> at
        /// the top of the load method, so every exit path clears it.
        /// </summary>
        public IDisposable EnterLoad()
        {
            Interlocked.Increment(ref _loadsInFlight);
            return new LoadScope(this);
        }

        /// <summary>
        /// A user-initiated load: cancels the running generation (user OR timer load) and returns the
        /// token of a fresh one. Never skipped.
        /// </summary>
        public CancellationToken BeginUserLoad()
        {
            lock (_generationLock)
            {
                MarkGenerationAbandoned();
                _generation?.Cancel();
                _generation?.Dispose();
                _timerTokens.Clear();
                _generation = new CancellationTokenSource();
                if (_disposed) _generation.Cancel();
                return _generation.Token;
            }
        }

        /// <summary>
        /// A token source for a TIMER load: linked to the current generation, so a user reload
        /// (<see cref="BeginUserLoad"/>) cancels it, and cancelled on its own after
        /// <paramref name="timeout"/>. The caller disposes it when the load returns.
        /// </summary>
        public CancellationTokenSource CreateTimerLoadSource(TimeSpan timeout)
        {
            lock (_generationLock)
            {
                _generation ??= new CancellationTokenSource();
                var linked = CancellationTokenSource.CreateLinkedTokenSource(_generation.Token);
                if (_disposed) linked.Cancel();
                else linked.CancelAfter(timeout);   // a DEADLINE: marks nothing, so a load past it counts (F1)
                // Kept so an abandon of this generation can mark it. At most one timer load runs at a time
                // (DecideTick), so only the newest few can still be running; the oldest are dropped.
                if (_timerTokens.Count >= MaxTimerTokensKept) _timerTokens.RemoveAt(0);
                _timerTokens.Add(linked.Token);
                return linked;
            }
        }

        /// <summary>Cancels whatever load is running, without starting another.</summary>
        public void CancelCurrentLoad()
        {
            lock (_generationLock)
            {
                MarkGenerationAbandoned();
                _generation?.Cancel();
            }
        }

        /// <summary>Cancels the running load and refuses to hand out live tokens afterwards.</summary>
        public void Dispose()
        {
            lock (_generationLock)
            {
                _disposed = true;
                MarkGenerationAbandoned();
                _generation?.Cancel();
                _generation?.Dispose();
                _generation = null;
                _timerTokens.Clear();
            }
        }

        /// <summary>
        /// INVARIANT B, the cancellation half (lane bundle-circuit-breaker-truth, fix round 1, design D6): every cancel of
        /// a generation here is the caller ABANDONING its load (a user reload, <see cref="CancelCurrentLoad"/>, the
        /// component's disposal), so the generation token and every timer token linked to it are marked through
        /// <see cref="CallerAbandonment.Mark(CancellationToken)"/> BEFORE the cancel. A timer load's own 30 s deadline
        /// marks nothing: it counts against the server. Called under <c>_generationLock</c>. Rows A13a-A13c:
        /// CancelledLoadBreakerTests.
        /// </summary>
        private void MarkGenerationAbandoned()
        {
            if (_generation == null) return;
            CallerAbandonment.Mark(_generation.Token);
            foreach (var timerToken in _timerTokens)
                CallerAbandonment.Mark(timerToken);
        }

        private sealed class LoadScope : IDisposable
        {
            private PeriodicRefreshGate? _owner;

            public LoadScope(PeriodicRefreshGate owner) => _owner = owner;

            public void Dispose()
            {
                // Idempotent: a double Dispose must not drive the counter below the real number.
                var owner = Interlocked.Exchange(ref _owner, null);
                if (owner != null) Interlocked.Decrement(ref owner._loadsInFlight);
            }
        }
    }
}
