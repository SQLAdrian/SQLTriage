/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// Lane antigravity-waves-1-7-land, fix round A3-5, row A3-5-L1: the host lease, written by a REAL
/// <see cref="HostEngineLeaseWriter"/> and read by the REAL <see cref="HostRole.Evaluate"/> at the same time.
///
/// <para><b>INVARIANT (L).</b> While a live host holds its lease, another process's read of it never returns
/// NoLease, and never returns Unverifiable because of the host's own write. Both verdicts make the window run its
/// engines beside the host (only Verified defers: HostRole.DecideTwin), so servers are queried twice and an alert
/// can be sent twice.</para>
///
/// <para><b>What was wrong at 19923032.</b> The lease was written through AtomicFileMover.ReplaceOverTargetOnce. A
/// replace is two renames, and between them the lease name does not exist: measured beside a Replace writer, a
/// plain reader met FileNotFound 11,333 to 16,376 times and a sharing violation 26,505 to 37,060 times in 8 s
/// (a3fix/a34/lease/race.out, race2.out). The one red of lane-check lc-5 was this race:
/// HostEngineLeaseTests.WriterAndReader_agree_andDisposeEndsTheDeferral read Unverifiable where it expected OwnPid.
/// Now the host writes by ONE rename (AtomicFileMover.MoveOverTargetOnce), the reader opens the lease sharing read,
/// write and delete, and it waits for a lease whose name is missing while the host lock is Held.</para>
///
/// <para>The fact is a race, so it measures for 4 s and prints every count. It is RED at 19923032 by assertion
/// (NoLease and Unverifiable are both common there). It was not run by the builder (no dotnet): read, not run.
/// The deterministic rows of the same invariant are HostRoleTests (the wait and its lock gate) and
/// ReplaceLeavesNameAbsentCensusTests (the lease writer is not a Replace caller, from the IL).</para>
/// </summary>
public sealed class A3FixLeaseRaceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "a35-lease-race-" + Guid.NewGuid().ToString("N"));
    private const string Exe = @"C:\Program Files\SQLTriage\SQLTriage.exe";
    private const int Build = 4400;

    public A3FixLeaseRaceTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort: the temp folder is the test's own */ } }

    private static IReadOnlyDictionary<string, TwinLiveTick> AllLive(DateTime at)
        => HostRole.TwinSet.ToDictionary(n => n, _ => new TwinLiveTick { LastLiveTickUtc = at, TickSeconds = 30 }, StringComparer.Ordinal);

    /// <summary>
    /// A real writer beats in a tight loop on one thread for 4 s while another thread reads the lease as ANOTHER
    /// process of the same install (another pid, the real lock probe: the EvaluateAsAnotherProcess shape of
    /// HostEngineLeaseTests). Every verdict is counted. Required: NoLease 0, Unverifiable 0, Verified above 0.
    /// Mutant a35__lease-reader-shares-read-only (the reader back to the sharing File.ReadAllText uses) turns this
    /// red through Unverifiable: measured 40 to 66 sharing violations per 2 s beside a rename writer.
    /// </summary>
    [Fact]
    public void A_live_hosts_lease_is_never_read_as_no_lease_or_unverifiable_while_the_host_rewrites_it()
    {
        var now = DateTime.UtcNow;
        var writer = HostEngineLeaseWriter.TryAcquire(_dir, HostEngineLease.KindService, Exe, Build, "Full");
        Assert.True(writer != null, "fixture: the lease writer could not take the lock in its own temp folder");
        try
        {
            // The heartbeat timer is parked (one hour); every write of the 4 s comes from the loop below.
            var host = writer!;
            host.StartHeartbeat(() => AllLive(now), every: TimeSpan.FromHours(1));
            host.Beat(now);

            var stop = 0;
            var verdicts = new Dictionary<LeaseVerdict, int>();
            var reads = 0;
            Exception? writerFailed = null, readerFailed = null;

            var write = new Thread(() =>
            {
                try { while (Volatile.Read(ref stop) == 0) host.Beat(now); }
                catch (Exception ex) { writerFailed = ex; }
            }) { IsBackground = true, Name = "a35-lease-writer" };

            var read = new Thread(() =>
            {
                try
                {
                    while (Volatile.Read(ref stop) == 0)
                    {
                        var verdict = HostRole.Evaluate(new LeaseProbeInputs(
                            _dir, Exe, Environment.ProcessId + 1, Build, now, HostRole.ProbeLockFile, () => null)).Verdict;
                        verdicts[verdict] = verdicts.TryGetValue(verdict, out var n) ? n + 1 : 1;
                        reads++;
                    }
                }
                catch (Exception ex) { readerFailed = ex; }
            }) { IsBackground = true, Name = "a35-lease-reader" };

            write.Start();
            read.Start();
            Thread.Sleep(4000);
            Volatile.Write(ref stop, 1);
            Assert.True(write.Join(TimeSpan.FromSeconds(30)), "fixture: the writer thread did not stop");
            Assert.True(read.Join(TimeSpan.FromSeconds(30)), "fixture: the reader thread did not stop");
            Assert.True(writerFailed == null && readerFailed == null,
                $"fixture: a thread threw. Writer: {writerFailed}. Reader: {readerFailed}");

            int Count(LeaseVerdict v) => verdicts.TryGetValue(v, out var n) ? n : 0;
            var all = string.Join(", ", verdicts.OrderBy(kv => kv.Key.ToString(), StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value));
            var measured = $"Reads {reads} in 4 s: {all}. The writer landed {host.Writes} writes.";

            Assert.True(Count(LeaseVerdict.NoLease) == 0 && Count(LeaseVerdict.Unverifiable) == 0 && Count(LeaseVerdict.Verified) > 0,
                "A3-5-L1, invariant (L): while a live host holds its lease, another process must never read NoLease from it, nor "
                + "Unverifiable because of the host's own write. Either verdict runs this window's engines beside the host. "
                + measured + " CHECK HostEngineLeaseWriter.Write (a rename, never a replace) and HostRole.Evaluate "
                + "(the open shares read, write and delete; a missing name is waited for while the host lock is Held).");
        }
        finally { writer?.Dispose(); }
    }
}
