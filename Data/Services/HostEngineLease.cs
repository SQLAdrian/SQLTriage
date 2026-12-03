/* In the name of God, the Merciful, the Compassionate */
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Serilog;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// The headless host's lease (lane desktop-defers-to-service): <c>Config\host-engine-lease.json</c> beside the exe, and
    /// ONLY there (F14: never ProgramData, %TEMP% or a Global\ object, because a squatted global name would be a new
    /// severity-lowering privilege). It carries what nothing published before: the bound ports, the build, the tier and
    /// when EACH twin engine last passed its gate in this host (<see cref="LiveTicks"/>, stage 2 S2-1). The desktop reads it
    /// in <see cref="HostRole.Evaluate"/>; it trusts none of it until the lock file proves a live holder.
    /// </summary>
    internal sealed class HostEngineLease
    {
        /// <summary>2 since stage 2: per-twin <see cref="LiveTicks"/> replaced the alert-engine-only fields. A schema-1 lease
        /// reads as Corrupt, so the desktop runs.</summary>
        internal const int CurrentSchema = 2;
        internal const string KindService = "service";
        internal const string KindServer = "server";

        public int SchemaVersion { get; set; } = CurrentSchema;
        /// <summary>Diagnostic only (F4): never used to verify liveness.</summary>
        public int Pid { get; set; }
        public string? HostKind { get; set; }
        public string? ExePath { get; set; }
        public int Build { get; set; }
        public DateTime StartedUtc { get; set; }
        public DateTime HeartbeatUtc { get; set; }
        /// <summary>F10: null until Kestrel has bound (filled at ApplicationStarted). The desktop never needs them to defer.</summary>
        public int? HttpPort { get; set; }
        public int? HttpsPort { get; set; }
        /// <summary>The host's bundle tier name ("Full"/"Free"). Lane desktop-borrows-service-licence-tier (INV-B3): refreshed at
        /// every heartbeat with <see cref="LicenceState"/>. Its readers are display only (BorrowedLicenceReaderCensusTests).</summary>
        public string? LicenceTier { get; set; }
        /// <summary>F2: the twin set this host runs. Membership alone never defers (S2-1): the twin must also be in
        /// <see cref="LiveTicks"/> with a fresh tick.</summary>
        public string[]? HostRuns { get; set; }
        /// <summary>S2-1: per twin type (full name), MEASURED: the last time that twin's own tick passed its gate in this
        /// host, and its own base tick. Written from <see cref="HostRole.LiveTicksSnapshot"/> at each heartbeat. A twin that
        /// is stopped, faulted or switched off in the host stops stamping, so its entry goes stale and the desktop runs it.</summary>
        public Dictionary<string, TwinLiveTick>? LiveTicks { get; set; }
        /// <summary>
        /// Lane desktop-borrows-service-licence-tier (C1): the host's CURRENT licence state, a
        /// <see cref="Licensing.FullTierState"/> NAME (FullTierGate.Evaluate of the host's own bundle), written at acquire
        /// and refreshed at every heartbeat (INV-B3). INV-B2: a state NAME only; no key, token, bundle path, licence id,
        /// client name or seat data crosses accounts (HostEngineLeaseTests.TheLeaseCarriesExactlyTheseProperties pins the
        /// whole property list). INV-B1: it labels, it never decides; only the display members
        /// BorrowedLicenceReaderCensusTests allows may read it (through HostRole.DecideBorrow; HostRole.Signature sees it only through DecideBorrow). Schema stays 2: an older
        /// lease has no such field (null: no borrow), and a borrow needs Verified, which needs the same build.
        /// </summary>
        public string? LicenceState { get; set; }
    }

    /// <summary>One twin's live tick in the lease (S2-1).</summary>
    internal sealed class TwinLiveTick
    {
        public DateTime LastLiveTickUtc { get; set; }
        public int TickSeconds { get; set; }
    }

    /// <summary>
    /// The host side of the lease. Two phases (F10): <see cref="TryAcquire"/> takes the lock and writes the lease with ports
    /// null BEFORE the engines start; <see cref="SetPorts"/> fills them once Kestrel has bound; <see cref="StartHeartbeat"/>
    /// rewrites it every <see cref="HeartbeatEvery"/>; <see cref="Dispose"/> removes the lease and releases the lock AFTER
    /// the engines stop. WindowsServiceHost.RunServer owns that order and DesktopDefersCensusTests reads it from the IL.
    /// Guard: HostEngineLeaseTests (T3).
    /// </summary>
    internal sealed class HostEngineLeaseWriter : IDisposable
    {
        internal static readonly TimeSpan HeartbeatEvery = TimeSpan.FromSeconds(15);

        private readonly string _dir;
        private readonly FileStream _lock;
        private readonly HostEngineLease _lease;
        private readonly object _gate = new();
        private Timer? _heartbeat;
        private Func<IReadOnlyDictionary<string, TwinLiveTick>>? _ticks;
        private Func<(string? Tier, string? State)>? _licence;
        private bool _licenceUnreadable;
        private int _disposed;

        internal string LeasePath => Path.Combine(_dir, HostRole.LeaseFileName);
        internal string LockPath => Path.Combine(_dir, HostRole.LockFileName);
        internal int Writes { get; private set; }

        private HostEngineLeaseWriter(string dir, FileStream lockStream, HostEngineLease lease)
        {
            _dir = dir;
            _lock = lockStream;
            _lease = lease;
        }

        /// <summary>
        /// Takes <c>host-engine.lock</c> (write, share read) and writes the first lease. Null when the lock cannot be taken
        /// (another host of this install holds it: that host's lease stands) or the folder cannot be written; the host then
        /// runs as before and no desktop defers to it. Never throws.
        /// </summary>
        internal static HostEngineLeaseWriter? TryAcquire(string configDir, string hostKind, string? exePath, int build, string? licenceTier,
                                                         string? licenceState = null, Func<DateTime>? clock = null)
        {
            var now = (clock ?? (() => DateTime.UtcNow))();
            try
            {
                Directory.CreateDirectory(configDir);
                var lockPath = Path.Combine(configDir, HostRole.LockFileName);
                FileStream? fs = null;
                // A desktop probe holds the file for microseconds (read, share read), which refuses our write open: retry.
                for (var attempt = 0; attempt < 30 && fs == null; attempt++)
                {
                    try { fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read); }
                    catch (IOException ex) when (HostRole.IsSharingViolation(ex)) { Thread.Sleep(100); }
                }
                if (fs == null)
                {
                    Log.Warning("[HOST-ROLE] Could not take {Lock}: another SQLTriage host of this install holds it. This host publishes no lease.", lockPath);
                    return null;
                }
                var w = new HostEngineLeaseWriter(configDir, fs, new HostEngineLease
                {
                    Pid = Environment.ProcessId,
                    HostKind = hostKind,
                    ExePath = exePath,
                    Build = build,
                    StartedUtc = now,
                    HeartbeatUtc = now,
                    LicenceTier = licenceTier,
                    LicenceState = licenceState,
                    HostRuns = HostRole.TwinSet.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                });
                w.Write(now);
                Log.Information("[HOST-ROLE] Host lease written to {Lease}: a SQLTriage window of this install stands its monitoring engines down while this host runs them", w.LeasePath);
                return w;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[HOST-ROLE] Could not write the host lease in {Dir}; this host publishes no lease and any window keeps its own engines", configDir);
                return null;
            }
        }

        /// <summary>Starts the heartbeat. <paramref name="ticks"/> reads every twin's live tick MEASURED (S2-1); the real
        /// host passes <see cref="HostRole.LiveTicksSnapshot"/>. <paramref name="licence"/> (lane
        /// desktop-borrows-service-licence-tier, INV-B3) reads the host's CURRENT tier and FullTierState names at every beat,
        /// so a new key, an expiry or a removal in the host reaches a window within one beat plus HostRole's cache;
        /// the real host passes its own bundle's FullTierGate.Evaluate. Guard: HostEngineLeaseTests (W1-W3).</summary>
        internal void StartHeartbeat(Func<IReadOnlyDictionary<string, TwinLiveTick>> ticks, TimeSpan? every = null,
                                     Func<(string? Tier, string? State)>? licence = null)
        {
            lock (_gate)
            {
                if (_disposed != 0) return;
                _ticks = ticks;
                _licence = licence;
                var period = every ?? HeartbeatEvery;
                _heartbeat = new Timer(_ => Beat(), null, TimeSpan.Zero, period);
            }
        }

        /// <summary>One heartbeat now (the timer's body; internal for T3).</summary>
        internal void Beat(DateTime? nowUtc = null)
        {
            lock (_gate)
            {
                if (_disposed != 0) return;
                try
                {
                    var t = _ticks?.Invoke();
                    if (t != null) _lease.LiveTicks = new Dictionary<string, TwinLiveTick>(t, StringComparer.Ordinal);
                }
                catch (Exception ex)
                {
                    _lease.LiveTicks = null;   // fail toward watching: unreadable ticks mean no twin is live
                    Log.Debug(ex, "[HOST-ROLE] Could not read the engines' live ticks for the heartbeat");
                }
                RefreshLicence();
                Write(nowUtc ?? DateTime.UtcNow);
            }
        }

        /// <summary>
        /// THE PRODUCER of the lease's two licence fields (lane desktop-borrows-service-licence-tier, shape rows W1-W3): the
        /// host's bundle tier name and its <see cref="Licensing.FullTierGate.Evaluate"/> state name. Both null when the host
        /// has no bundle accessor (W1), so no window can borrow from it. WindowsServiceHost.RunServer passes it at acquire and
        /// as the heartbeat's reader. Guard: HostEngineLeaseTests.TheLicenceProducer_namesTheHostsOwnState.
        /// </summary>
        internal static (string? Tier, string? State) LicenceOf(Licensing.IBundleAccessor? bundle)
            => bundle == null ? (null, null) : (bundle.Tier.ToString(), Licensing.FullTierGate.Evaluate(bundle).ToString());

        /// <summary>W1-W3 (lane desktop-borrows-service-licence-tier): refresh both licence fields from the reader, under
        /// <see cref="_gate"/>. A reader that throws sets BOTH to null (fail toward no borrow: a window shows its own labels)
        /// and logs at Debug once per transition, never per beat. No reader (a test host): the acquire values stand.</summary>
        private void RefreshLicence()
        {
            if (_licence == null) return;
            try
            {
                var (tier, state) = _licence();
                _lease.LicenceTier = tier;
                _lease.LicenceState = state;
                if (_licenceUnreadable)
                {
                    _licenceUnreadable = false;
                    Log.Debug("[HOST-ROLE] The host's licence state is readable again; the heartbeat publishes it");
                }
            }
            catch (Exception ex)
            {
                _lease.LicenceTier = null;
                _lease.LicenceState = null;
                if (!_licenceUnreadable)
                {
                    _licenceUnreadable = true;
                    Log.Debug(ex, "[HOST-ROLE] Could not read the host's licence state for the heartbeat; the lease carries none until it reads again");
                }
            }
        }

        /// <summary>Phase two (F10): the ports Kestrel actually bound, from IServerAddressesFeature.</summary>
        internal void SetPorts(IEnumerable<string>? addresses)
        {
            int? http = null, https = null;
            foreach (var a in addresses ?? Array.Empty<string>())
            {
                var normalized = a.Replace("://+", "://localhost").Replace("://*", "://localhost").Replace("://[::]", "://localhost");
                if (!Uri.TryCreate(normalized, UriKind.Absolute, out var u)) continue;
                if (u.Scheme == Uri.UriSchemeHttps) https ??= u.Port; else if (u.Scheme == Uri.UriSchemeHttp) http ??= u.Port;
            }
            lock (_gate)
            {
                if (_disposed != 0) return;
                _lease.HttpPort = http;
                _lease.HttpsPort = https;
                Write(DateTime.UtcNow);
            }
        }

        /// <summary>K12 (W6-07): the rename over the lease is retried <see cref="LeaseWriteRetries"/> times, <see cref="LeaseWriteRetryDelayMs"/> ms
        /// apart. Every caller of <see cref="Write"/> holds <see cref="_gate"/> (Beat, SetPorts, the first write), and Dispose waits
        /// on it, so the bound is short: at most 100 ms, never the shared mover's 1,575 ms.</summary>
        private const int LeaseWriteRetries = 5;
        private const int LeaseWriteRetryDelayMs = 20;

        /// <summary>Temp file, then ONE RENAME over the lease, through the shared mover's one-attempt rename
        /// (AtomicFileMover.MoveOverTargetOnce: this loop is the only retry, so the two policies never multiply). A desktop
        /// reading the old file at that instant can make the rename fail; it is retried for at most 100 ms under
        /// <see cref="_gate"/>, and after that the next heartbeat retries.
        /// <para><b>INVARIANT (L), round A3-5, row A3-5-L1:</b> while this host holds its lease, another process's read of it
        /// never returns NoLease, and never returns Unverifiable because of this write. So the lease is NEVER written by a
        /// replace (File.Replace, AtomicFileMover.ReplaceOverTarget or ReplaceOverTargetOnce): a replace is two renames and
        /// the lease name is absent between them, which a window read as "no host" and then ran its engines beside this one.
        /// A rename makes a missing name rare, not impossible; the reader's wait covers the rest (HostRole.Evaluate).
        /// Guards: ReplaceLeavesNameAbsentCensusTests.The_host_lease_writer_is_not_a_ReplaceOverTarget_caller (from the IL),
        /// A3FixLeaseRaceTests (a real writer beside a real reader), D2HostLeaseWriteBoundTests (the bound).</para>
        /// Census: TransientHandleReplaceMoveCensusTests (the sleep under the lock is a stated, bounded hold).</summary>
        private void Write(DateTime nowUtc)
        {
            _lease.HeartbeatUtc = nowUtc;
            var path = LeasePath;
            var tmp = path + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(_lease));
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        SQLTriage.Data.AtomicFileMover.MoveOverTargetOnce(tmp, path);   // Write: a rename, never a replace (invariant L)
                        break;
                    }
                    catch (Exception ex) when (attempt < LeaseWriteRetries && SQLTriage.Data.AtomicFileMover.IsTransientHandleFailure(ex, path))
                    {
                        // A reader holds the lease this instant: wait a moment and try again (bounded, see LeaseWriteRetries).
                        Thread.Sleep(LeaseWriteRetryDelayMs);
                    }
                }
                Writes++;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[HOST-ROLE] Could not write the host lease; the next heartbeat retries");
            }
        }

        /// <summary>Removes the lease, then releases and deletes the lock. Idempotent; called after the engines stop.</summary>
        public void Dispose()
        {
            lock (_gate)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                try { _heartbeat?.Dispose(); } catch (Exception) { /* best effort */ }
                _heartbeat = null;
                try { File.Delete(LeasePath); } catch (Exception ex) { Log.Debug(ex, "[HOST-ROLE] Could not remove the host lease"); }
                try { File.Delete(LeasePath + ".tmp"); } catch (Exception) { /* best effort */ }
                try { _lock.Dispose(); } catch (Exception) { /* best effort */ }
                try { File.Delete(LockPath); } catch (Exception) { /* another host may have taken it: fine */ }
                Log.Information("[HOST-ROLE] Host lease removed: a SQLTriage window of this install resumes its own monitoring at its next tick");
            }
        }
    }
}
