/* In the name of God, the Merciful, the Compassionate */
#nullable enable
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Extensions.Logging;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>THE ONE PLACE deciding whether the alert engine, and every host-started service that reaches a
    /// server, may run (INV-N1). A full build always may; a community build only after the install-wide opt-in
    /// "Watch my servers and pop up alerts" (globalDefaults.communityAlertChecks). Callers pass
    /// BuildModules.Community (or their CommunityBuildForTests seam).
    /// <para>Lane desktop-defers-to-service (INV-DS4): the gate also asks <see cref="HostRole.ShouldRunBackgroundEngines"/>,
    /// so every gated tick of a twin-set engine stands down while this install's headless host runs it. The caller names
    /// ITS OWN TYPE as the generic argument (the decision is per type, F2) and passes itself as the engine, so a flip of
    /// the decision reaches its <see cref="IDeferrableEngine"/> hooks (F5). The reason is returned by <c>Gate</c> (F6).</para>
    /// Guards: AlertEngineGateTests (behaviour), NotifyPolicyCensusTests (callers, from IL),
    /// CommunityBackgroundQueryCensusTests (every host-started service is gated or a reasoned exemption) and
    /// DesktopDefersCensusTests (both Gate overloads reach HostRole.ShouldRunBackgroundEngines; every twin tick's gate call
    /// names its own type).</summary>
    internal static class AlertEngineGate
    {
        /// <summary>The community switch alone, from defaults already read. Not a gate: a tick calls <c>MayRun</c> or <c>Gate</c>.</summary>
        internal static bool CommunitySwitchAllows(bool communityBuild, AlertGlobalDefaults defaults)
            => !communityBuild || defaults.CommunityAlertChecks == true;

        /// <summary>The community switch alone. It refreshes the switch from the file first
        /// (AlertDefinitionService.RefreshGlobalDefaultsIfChanged, cheap when the file is unchanged), so every gated tick
        /// follows a switch written by the other host without a restart. A service built without the definitions service
        /// (null) in a community build stays off: fail closed.
        /// Guards: AlertEngineGateTests, GlobalDefaultsReloadTests, CommunityCollectorsOffTests.</summary>
        internal static bool CommunitySwitchAllows(bool communityBuild, AlertDefinitionService? definitions)
        {
            if (!communityBuild) return true;
            definitions?.RefreshGlobalDefaultsIfChanged();
            return definitions?.GetGlobalDefaults()?.CommunityAlertChecks == true;
        }

        /// <summary>The gate with its reason, from defaults the caller already read (the alert engine's cycle).</summary>
        internal static EngineGate Gate<TEngine>(TEngine? engine, bool communityBuild, AlertGlobalDefaults defaults) where TEngine : class
            => Decide(engine, typeof(TEngine), CommunitySwitchAllows(communityBuild, defaults));

        /// <summary>The gate with its reason; re-reads the community switch every call.</summary>
        internal static EngineGate Gate<TEngine>(TEngine? engine, bool communityBuild, AlertDefinitionService? definitions) where TEngine : class
            => Decide(engine, typeof(TEngine), CommunitySwitchAllows(communityBuild, definitions));

        internal static bool MayRun<TEngine>(TEngine? engine, bool communityBuild, AlertGlobalDefaults defaults) where TEngine : class
            => Gate(engine, communityBuild, defaults) == EngineGate.Run;

        internal static bool MayRun<TEngine>(TEngine? engine, bool communityBuild, AlertDefinitionService? definitions) where TEngine : class
            => Gate(engine, communityBuild, definitions) == EngineGate.Run;

        private static EngineGate Decide(object? engine, Type caller, bool switchAllows)
        {
            if (!switchAllows)
            {
                Observe(engine, deferred: false);
                return EngineGate.CommunitySwitchOff;
            }
            var run = HostRole.ShouldRunBackgroundEngines(caller);
            Observe(engine, deferred: !run);
            return run ? EngineGate.Run : EngineGate.DeferredToHost;
        }

        private sealed class Latch { public int State = -1; }   // -1 never observed, 0 running, 1 deferred
        private static readonly ConditionalWeakTable<object, Latch> Latches = new();

        /// <summary>F5: on a flip of THIS engine's deferral, call its hook once (the thread whose exchange saw the flip).</summary>
        private static void Observe(object? engine, bool deferred)
        {
            if (engine is not IDeferrableEngine hooks) return;
            var latch = Latches.GetValue(engine, _ => new Latch());
            var now = deferred ? 1 : 0;
            var was = Interlocked.Exchange(ref latch.State, now);
            if (was == now) return;
            try
            {
                if (deferred) hooks.OnDeferred();
                else if (was == 1) hooks.OnResumed();
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[HOST-ROLE] {Engine} could not apply its {Hook} hook", engine.GetType().Name, deferred ? "deferred" : "resumed");
            }
        }

        /// <summary>F6: the one "why this engine is idle" line, branching on the reason. Silent when it runs.</summary>
        internal static void AnnounceIfClosed(ILogger logger, string name, EngineGate gate)
        {
            if (gate == EngineGate.CommunitySwitchOff)
                logger.LogInformation("{Name} is off in this edition until '{Switch}' is switched on", name, SwitchLabel);
            else if (gate == EngineGate.DeferredToHost)
                logger.LogInformation("{Name} stands by: the SQLTriage service of this install runs it, and this window resumes it if the service stops", name);
        }

        /// <summary>The switch's label, one string for the card, the log line and the pop-up line (Q11 a).</summary>
        internal const string SwitchLabel = "Watch my servers and pop up alerts";

        /// <summary>Appended to every engine pop-up in a community build.</summary>
        internal const string CommunitySwitchOffLine =
            "To stop these pop-ups: Settings > General > " + SwitchLabel + ".";
    }
}
