/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.ChangeVerification;

namespace SQLTriage.Data.Services.GuardedCapture;

/// <summary>
/// THE SEAM (lane change-plan-4, brief I8/M4) between the read-only verification loop and the one thing in this lane that
/// writes to a client server: the guarded Extended Events session. Code in <c>SQLTriage.Data.Services.ChangeVerification</c>
/// may call ONLY the members of this interface and of <see cref="IWindowedCapture"/> in this namespace; the census
/// <c>SQLTriage.Tests.Gated.ChangeVerificationReadOnlyCensusTests</c> reads the IL and goes RED for any other callee here
/// (mutation m11: a direct call to <see cref="XeCaptureSession"/>). Change-plan scope: Compile-Removed in community with
/// the loop (buildprofile.targets, SQLTExcludeReportChangePlan).
/// </summary>
public interface IWindowedCaptureFactory
{
    /// <summary>A fresh capture for ONE window on <paramref name="server"/> of <paramref name="connection"/>. Opening sends
    /// nothing to the server; the opt-in and every other check run at <see cref="IWindowedCapture.StartAsync"/>.</summary>
    IWindowedCapture Open(ServerConnection connection, string server);
}

/// <summary>
/// One capture that lives INSIDE the change check's window (H1). The runner calls <see cref="StartAsync"/> after the first
/// PainNow sample, <see cref="IntervalAsync"/> after every counters read but the first (the load guard re-reads there),
/// <see cref="StopAndMeasureAsync"/> after the last sample, and <see cref="IAsyncDisposable.DisposeAsync"/> in a finally,
/// which removes anything still on the server whatever happened. None of these throws for a server-side refusal or
/// failure: each becomes a named state in the capture's metrics.
/// </summary>
public interface IWindowedCapture : IAsyncDisposable
{
    Task StartAsync(StoredPlan plan, CaptureKind kind, CaptureMetrics? baseline, CancellationToken ct);
    Task IntervalAsync(CancellationToken ct);
    Task StopAndMeasureAsync(CaptureMetrics into, CancellationToken ct);
}
