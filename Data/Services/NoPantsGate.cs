/* In the name of God, the Merciful, the Compassionate */

using System;

namespace SQLTriage.Data.Services;

/// <summary>
/// The ONE shared No-Pants gate for every UI control that writes to, starts a capture on, or puts load on a
/// monitored client SQL Server (lane server-capture-nopants-gate, 2026-10-09; Adrian 10-07 Q3 and 21:49 "Gate both").
///
/// <para><b>Invariant I1.</b> Every Razor event handler whose call graph reaches a client-write sink calls
/// <see cref="TryPass"/> FIRST (before any confirm dialog, before the permission check, which stays as it was:
/// No-Pants is an extra key, not a replacement). When the gate is closed the handler sends no SQL and shows the
/// returned reason. The markup also hides or disables the control with <see cref="ClosedReason"/>, but that is a
/// UI tripwire; the handler call is the guarantee.</para>
///
/// <para><b>The census that enforces it:</b> <c>SQLTriage.Tests.NoPantsGateIlCensusTests</c> reads the compiled
/// IL, deletes every method that calls <see cref="TryPass"/> from the call graph, and goes RED when any method of
/// a component (or of its closures and state machines) still reaches a sink. A new control that writes to a
/// client server and does not call this method turns that test red.</para>
///
/// <para><b>Why there is no free-text entry point.</b> The brief offered <c>TryPassFreeText</c>, passing a
/// statement that <see cref="DangerousExecGuard"/> does not flag. That guard cannot tell a write from a read: it
/// passes plain DML, index DDL and Agent-job DDL by design (its own remarks), and
/// <see cref="SqlSafetyValidator.Validate(string)"/> waives a whole batch that holds one <c>sys.*</c> read. So a
/// free-text executor goes through <see cref="TryPass"/> like every other control (brief section 0, C3 fallback).</para>
///
/// <para>The gate holds no toast (critic C17): it returns the reason and the calling component shows it.</para>
/// </summary>
public interface INoPantsGate
{
    /// <summary>True when No-Pants mode is on. For markup: show or enable a writing control only when this is true.</summary>
    bool IsOpen { get; }

    /// <summary>The one-line reason a closed control shows. The edition-specific wording lives here and only here.</summary>
    string ClosedReason { get; }

    /// <summary>
    /// The handler entry point. Returns true when No-Pants mode is on. Returns false otherwise, with
    /// <paramref name="reason"/> set to a sentence naming <paramref name="action"/>; the caller sends no SQL.
    /// </summary>
    bool TryPass(string action, out string reason);
}

/// <inheritdoc cref="INoPantsGate"/>
public sealed class NoPantsGate : INoPantsGate
{
    private readonly IUserSettingsService _settings;

    public NoPantsGate(IUserSettingsService settings) => _settings = settings ?? throw new ArgumentNullException(nameof(settings));

    public bool IsOpen => _settings.GetNoPantsMode();

    // The ONE place the edition decides the wording (Benchmark option (a), 2026-10-09): in the free edition
    // No-Pants does not exist (UserSettingsService.GetNoPantsMode is hard false there), so the reason says where
    // it is. A re-brief to option (b) or (c) is an edit to this class.
    public string ClosedReason => BuildModules.Community
        ? "This needs No-Pants mode, which is in the full edition."
        : "This needs No-Pants mode. Turn it on in Settings.";

    public bool TryPass(string action, out string reason)
    {
        if (IsOpen) { reason = string.Empty; return true; }
        var what = string.IsNullOrWhiteSpace(action) ? "This action" : action.Trim();
        reason = BuildModules.Community
            ? $"{what} needs No-Pants mode, which is in the full edition. Nothing was sent to the server."
            : $"{what} needs No-Pants mode. Turn it on in Settings. Nothing was sent to the server.";
        return false;
    }
}
