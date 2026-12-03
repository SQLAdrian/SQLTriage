/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using SQLTriage.Data.Services;

namespace SQLTriage.Tests;

/// <summary>
/// T1 (lane desktop-defers-to-service, INV-DS3): the decision table. Every row but one is a reason to RUN; only a
/// positively verified lease defers, and only a twin-set type. Driven through <see cref="HostRole.Evaluate"/> (pure: the
/// lease file in a temp folder, the lock probe, the SCM path, the clock and this process's identity passed in) and
/// <see cref="HostRole.Decide"/>. The lock probe runs through a seam, which is how the access-denied row is reached (F4:
/// a desktop under another account than the service). The real probe is exercised against a real held file at the end,
/// and (stage 2, S2-5) against a file whose read is REALLY denied by an ACL. Stage 2 (S2-1): liveness is per twin, so the
/// T1 rows also take one twin's own live tick away (stale, in the future, missing) and require that ONLY that twin runs.
/// </summary>
public sealed class HostRoleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ddts-hostrole-" + Guid.NewGuid().ToString("N"));
    private const string Exe = @"C:\Program Files\SQLTriage\SQLTriage.exe";
    private const int OwnPid = 4242;
    private const int Build = 4400;
    private static readonly DateTime Now = new(2026, 10, 8, 1, 0, 0, DateTimeKind.Utc);

    public HostRoleTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    private static HostEngineLease GoodLease() => new()
    {
        Pid = 777,
        HostKind = HostEngineLease.KindService,
        ExePath = Exe,
        Build = Build,
        StartedUtc = Now.AddHours(-1),
        HeartbeatUtc = Now.AddSeconds(-5),
        LicenceTier = "Full",
        HostRuns = HostRole.TwinSet.ToArray(),
        LiveTicks = HostRole.TwinSet.ToDictionary(n => n, _ => new TwinLiveTick { LastLiveTickUtc = Now.AddSeconds(-20), TickSeconds = 30 }, StringComparer.Ordinal),
    };

    private static Type TwinType(string name) => typeof(HostRole).Assembly.GetType(name) ?? throw new InvalidOperationException("no type " + name);

    private void WriteLease(HostEngineLease lease) => File.WriteAllText(Path.Combine(_dir, HostRole.LeaseFileName), JsonSerializer.Serialize(lease));

    private HostLeaseStatus Eval(LockProbe probe = LockProbe.Held, string? scm = null, string? ownExe = Exe, int ownBuild = Build, DateTime? now = null)
        => HostRole.Evaluate(new LeaseProbeInputs(_dir, ownExe, OwnPid, ownBuild, now ?? Now, _ => probe, () => scm));

    private HostLeaseStatus EvalWith(Action<HostEngineLease> change, LockProbe probe = LockProbe.Held)
    {
        var l = GoodLease();
        change(l);
        WriteLease(l);
        return Eval(probe);
    }

    private const string Twin = "SQLTriage.Data.Services.WaitStatsService";

    [Fact]
    public void VerifiedLease_defers_aTwinType_only()
    {
        WriteLease(GoodLease());
        var s = Eval();
        Assert.Equal(LeaseVerdict.Verified, s.Verdict);
        Assert.False(HostRole.Decide(typeof(WaitStatsService), false, () => s), "A verified lease must defer a twin-set engine (INV-DS2).");
        Assert.False(HostRole.Decide(typeof(AlertEvaluationService), false, () => s));
        // Lane bundle-hotspots-collector (I1): the host now runs the CodeHotspots cache, so it is deferred here too.
        Assert.False(HostRole.Decide(typeof(CodeHotspotsCacheService), false, () => s), "The CodeHotspots cache is a twin: a verified lease defers it.");
        // F2: the Sessions pre-warm is not run by the host, so it keeps running here.
        Assert.True(HostRole.Decide(typeof(SQLTriage.Data.SessionDataService), false, () => s));
    }

    [Fact]
    public void HeadlessHost_runs_regardlessOfAnyLease()
    {
        WriteLease(GoodLease());
        var s = Eval();
        Assert.Equal(LeaseVerdict.Verified, s.Verdict);
        Assert.True(HostRole.Decide(typeof(WaitStatsService), true, () => s), "The headless host never defers (INV-DS4).");
    }

    [Fact]
    public void ALeaseThatDoesNotNameTheType_runs()
    {
        var s = EvalWith(l => l.HostRuns = new[] { "SQLTriage.Data.Services.AlertEvaluationService" });
        Assert.Equal(LeaseVerdict.Verified, s.Verdict);
        Assert.True(HostRole.Decide(typeof(WaitStatsService), false, () => s));
        Assert.False(HostRole.Decide(typeof(AlertEvaluationService), false, () => s));
    }

    /// <summary>RE-KEYED in round A3-5 (row A3-5-L1, ruling A35C-1): the lock probe is Missing, the real shape of a
    /// window with no host. It was the default Held, which now means "a live host's lease is missing" and waits (the
    /// three facts below).</summary>
    [Fact]
    public void NoLease_runs()
    {
        var s = Eval(LockProbe.Missing);
        Assert.Equal(LeaseVerdict.NoLease, s.Verdict);
        Assert.True(HostRole.Decide(typeof(WaitStatsService), false, () => s));
    }

    // ── Round A3-5, row A3-5-L1: a live host's lease whose NAME is missing is waited for ──────────────────────
    // INVARIANT (L): while a live host holds its lease, another process's read of it never returns NoLease. The host
    // writes by rename, which leaves the name absent rarely and briefly, so Evaluate waits for it, and only when the
    // lock is Held.

    /// <summary>Row (a): the lock is Held and the lease is absent for the whole wait. The verdict table does not
    /// change (NoLease, so the window runs), and the wait was made: at least 1,000 ms of the 1,250. RED at 19923032 by
    /// assertion on the elapsed time: the base answered NoLease at once.</summary>
    [Fact]
    public void ALiveHostsLease_missingForTheWholeWait_isNoLease_afterTheWait()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var s = Eval(LockProbe.Held);
        clock.Stop();
        Assert.Equal(LeaseVerdict.NoLease, s.Verdict);
        Assert.True(HostRole.Decide(typeof(WaitStatsService), false, () => s));
        Assert.True(clock.ElapsedMilliseconds >= 1000,
            $"A3-5-L1: a live host holds the lock and its lease name is missing, and the read gave up after {clock.ElapsedMilliseconds} ms. "
            + "It must wait for the host's rename (25 opens, 50 ms apart) before it says NoLease.");
    }

    /// <summary>Row (b): the lock is Held, the lease is absent at the first open, and it is there by the next open
    /// (the lock probe itself writes it: no thread, no timing). The read continues as a normal read: Verified. RED at
    /// 19923032 by assertion: the base answered NoLease from File.Exists and never probed the lock.</summary>
    [Fact]
    public void ALiveHostsLease_missingAtTheFirstOpen_isReadOnceItIsThere()
    {
        var probes = 0;
        var s = HostRole.Evaluate(new LeaseProbeInputs(_dir, Exe, OwnPid, Build, Now, _ =>
        {
            if (probes++ == 0) WriteLease(GoodLease());   // the host's rename lands while this window asks whether a host is live
            return LockProbe.Held;
        }, () => null));
        Assert.True(s.Verdict == LeaseVerdict.Verified,
            $"A3-5-L1: a live host's lease was missing at the first open and present at the next, and the read said {s.Verdict} ({s.Reason}). "
            + "NoLease here runs this window's engines beside the host.");
        Assert.False(HostRole.Decide(typeof(WaitStatsService), false, () => s));
    }

    /// <summary>Row (c): no live host holds the lock (Free, Missing or Unverifiable) and the lease is absent: NoLease
    /// at once, no wait. Status() calls Evaluate inside its cache lock, so a wait here would hold every gated tick and
    /// page of a window with no service. REGRESSION GUARD at 19923032 (the base answers at once); its proof is the
    /// mutant that removes the lock gate.</summary>
    [Theory]
    [InlineData(nameof(LockProbe.Free))]
    [InlineData(nameof(LockProbe.Missing))]
    [InlineData(nameof(LockProbe.Unverifiable))]
    public void NoLiveHost_andNoLease_isNoLeaseAtOnce(string probeName)
    {
        var probe = Enum.Parse<LockProbe>(probeName);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var s = Eval(probe);
        clock.Stop();
        Assert.Equal(LeaseVerdict.NoLease, s.Verdict);
        Assert.True(clock.ElapsedMilliseconds < 200,
            $"A3-5-L1: no live host holds the lock ({probe}) and the lease is absent, and the read took {clock.ElapsedMilliseconds} ms. "
            + "It must answer NoLease at once: the wait is only for a lease whose host is live.");
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"SchemaVersion\":1,\"Pid\":7,\"HostKind\":\"serv")]   // half-written
    [InlineData("{\"SchemaVersion\":1,\"Pid\":7,\"HostKind\":\"service\"}")]   // no exe path
    [InlineData("{\"SchemaVersion\":99,\"Pid\":7,\"HostKind\":\"service\",\"ExePath\":\"C:\\\\Program Files\\\\SQLTriage\\\\SQLTriage.exe\"}")]
    public void CorruptOrHalfWrittenLease_runs(string json)
    {
        File.WriteAllText(Path.Combine(_dir, HostRole.LeaseFileName), json);
        var s = Eval();
        Assert.Equal(LeaseVerdict.Corrupt, s.Verdict);
        Assert.True(HostRole.Decide(typeof(WaitStatsService), false, () => s));
    }

    public static IEnumerable<object[]> RunRows() => new[]
    {
        new object[] { "foreign exe", nameof(LeaseVerdict.ForeignInstall) },
        new object[] { "own pid", nameof(LeaseVerdict.OwnPid) },
        new object[] { "desktop kind", nameof(LeaseVerdict.BadHostKind) },
        new object[] { "no kind", nameof(LeaseVerdict.BadHostKind) },
        new object[] { "build mismatch", nameof(LeaseVerdict.BuildMismatch) },
    };

    [Theory]
    [MemberData(nameof(RunRows))]
    public void EveryUnverifiedLeaseRow_runs(string row, string expectedName)
    {
        var expected = Enum.Parse<LeaseVerdict>(expectedName);
        var s = EvalWith(l =>
        {
            switch (row)
            {
                case "foreign exe": l.ExePath = @"D:\OtherInstall\SQLTriage.exe"; break;
                case "own pid": l.Pid = OwnPid; break;
                case "desktop kind": l.HostKind = "desktop"; break;
                case "no kind": l.HostKind = null; break;
                case "build mismatch": l.Build = Build - 1; break;
            }
        });
        Assert.Equal(expected, s.Verdict);
        Assert.False(s.Defers);
        Assert.True(HostRole.Decide(typeof(WaitStatsService), false, () => s), $"Row '{row}' must RUN (INV-DS3), got {s.Verdict}: {s.Reason}");
    }

    /// <summary>S2-1, the T1 rows: every twin in turn has its own live tick stale, in the future, or missing while the
    /// others are fresh. Only THAT twin runs; every other twin stays deferred.</summary>
    public static IEnumerable<object[]> OneTwinNotLiveRows()
        => from t in HostRole.TwinSet.OrderBy(x => x, StringComparer.Ordinal)
           from how in new[] { "stale", "future", "missing" }
           select new object[] { t, how };

    [Theory]
    [MemberData(nameof(OneTwinNotLiveRows))]
    public void T1_OneTwinNotLive_runsThatTwinOnly(string twin, string how)
    {
        var s = EvalWith(l =>
        {
            switch (how)
            {
                case "stale": l.LiveTicks![twin].LastLiveTickUtc = Now.AddSeconds(-(HostRole.StaleAfterTicks * 30 + 1)); break;
                case "future": l.LiveTicks![twin].LastLiveTickUtc = Now + HostRole.FutureTolerance + TimeSpan.FromSeconds(1); break;
                case "missing": l.LiveTicks!.Remove(twin); break;
            }
        });
        Assert.Equal(LeaseVerdict.Verified, s.Verdict);   // the lease is trusted: only the one twin's liveness failed
        var wrong = new List<string>();
        foreach (var name in HostRole.TwinSet)
        {
            var runs = HostRole.Decide(TwinType(name), false, () => s);
            if (name == twin && !runs) wrong.Add(name + " is not live in the host but this window still defers it");
            if (name != twin && runs) wrong.Add(name + " is live in the host but this window runs it too");
        }
        Assert.True(wrong.Count == 0, $"S2-1 ({how} {twin}): " + string.Join("; ", wrong));
    }

    [Fact]
    public void ATickJustInsideThreeBaseTicks_stillDefers()
    {
        var s = EvalWith(l => l.LiveTicks![Twin].LastLiveTickUtc = Now.AddSeconds(-(HostRole.StaleAfterTicks * 30 - 1)));
        Assert.Equal(LeaseVerdict.Verified, s.Verdict);
        Assert.False(HostRole.Decide(typeof(WaitStatsService), false, () => s));
    }

    /// <summary>S2-1: each twin is judged by ITS OWN base tick, never less than three heartbeats (a lease is rewritten
    /// every 15 s, so a 5 s twin must not read as stale between two writes).</summary>
    [Fact]
    public void EachTwin_isJudgedByItsOwnTick_withAFloorOfThreeHeartbeats()
    {
        var hourly = "SQLTriage.Data.Services.Capacity.ConsolidationCollector";
        var s = EvalWith(l =>
        {
            l.LiveTicks![hourly] = new TwinLiveTick { LastLiveTickUtc = Now.AddMinutes(-170), TickSeconds = 3600 };   // inside 3 h
            l.LiveTicks![Twin] = new TwinLiveTick { LastLiveTickUtc = Now - HostRole.MinStaleWindow + TimeSpan.FromSeconds(1), TickSeconds = 5 };
        });
        Assert.False(HostRole.Decide(TwinType(hourly), false, () => s), "An hourly twin stamped 170 minutes ago is live.");
        Assert.False(HostRole.Decide(typeof(WaitStatsService), false, () => s), "A 5 s twin inside three heartbeats is live.");

        var stale = EvalWith(l => l.LiveTicks![Twin] = new TwinLiveTick { LastLiveTickUtc = Now - HostRole.MinStaleWindow - TimeSpan.FromSeconds(1), TickSeconds = 5 });
        Assert.True(HostRole.Decide(typeof(WaitStatsService), false, () => stale), "A 5 s twin past three heartbeats is stale.");
    }

    /// <summary>S2-5 (gate G11): a verified lease with no hostRuns list defers nothing, even with every twin live.</summary>
    [Fact]
    public void ALeaseWithNoHostRuns_runsEveryTwin()
    {
        var s = EvalWith(l => l.HostRuns = null);
        Assert.Equal(LeaseVerdict.Verified, s.Verdict);
        foreach (var name in HostRole.TwinSet)
            Assert.True(HostRole.Decide(TwinType(name), false, () => s), name + " was deferred by a lease that names nothing.");
    }

    /// <summary>S2-5 (gate G10): the support override can only force RUN. "1" is the override; every other value falls
    /// through to the normal probe (here: no lease in the test folder, so run).</summary>
    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("true", false)]
    [InlineData("yes", false)]
    [InlineData("defer", false)]
    [InlineData("DEFER", false)]
    [InlineData("2", false)]
    [InlineData(" 1", false)]
    [InlineData("", false)]
    public void TheSupportOverride_onlyEverForcesRun(string value, bool isOverride)
    {
        var old = Environment.GetEnvironmentVariable(HostRole.OverrideVariable);
        try
        {
            Environment.SetEnvironmentVariable(HostRole.OverrideVariable, value.Length == 0 ? null : value);
            var s = HostRole.Status();
            if (isOverride) Assert.Equal(LeaseVerdict.Override, s.Verdict);
            else Assert.NotEqual(LeaseVerdict.Override, s.Verdict);
            Assert.False(s.Defers, $"override '{value}' produced a deferring status ({s.Verdict}: {s.Reason})");
            foreach (var name in HostRole.TwinSet)
                Assert.True(HostRole.ShouldRunBackgroundEngines(TwinType(name)), $"override '{value}' deferred {name}");
        }
        finally { Environment.SetEnvironmentVariable(HostRole.OverrideVariable, old); }
    }

    [Theory]
    [InlineData(nameof(LockProbe.Free), nameof(LeaseVerdict.NotHeld))]          // the holder is gone (a crashed host)
    [InlineData(nameof(LockProbe.Missing), nameof(LeaseVerdict.NotHeld))]
    [InlineData(nameof(LockProbe.Unverifiable), nameof(LeaseVerdict.Unverifiable))]   // F4: access denied across accounts
    public void ALockNobodyProvablyHolds_runs(string probeName, string expectedName)
    {
        var probe = Enum.Parse<LockProbe>(probeName);
        var expected = Enum.Parse<LeaseVerdict>(expectedName);
        WriteLease(GoodLease());
        var s = Eval(probe);
        Assert.Equal(expected, s.Verdict);
        Assert.True(HostRole.Decide(typeof(WaitStatsService), false, () => s));
    }

    [Fact]
    public void AServiceRegisteredForAnotherInstall_runs()
    {
        WriteLease(GoodLease());
        Assert.Equal(LeaseVerdict.ForeignInstall, Eval(scm: "\"D:\\Other\\SQLTriage.exe\" --service").Verdict);
        Assert.Equal(LeaseVerdict.Verified, Eval(scm: "\"" + Exe + "\" --service").Verdict);
        Assert.Equal(LeaseVerdict.Verified, Eval(scm: null).Verdict);   // no SCM entry readable: the lock and exe path decide
    }

    [Fact]
    public void UnknownOwnBuild_runs()
    {
        WriteLease(GoodLease());
        Assert.Equal(LeaseVerdict.BuildMismatch, Eval(ownBuild: 0).Verdict);
    }

    [Fact]
    public void TheExePathCompare_isFullPathAndCaseInsensitive()
    {
        WriteLease(GoodLease());
        Assert.Equal(LeaseVerdict.Verified, Eval(ownExe: Exe.ToUpperInvariant()).Verdict);
        Assert.Equal(LeaseVerdict.Verified, Eval(ownExe: @"C:\Program Files\SQLTriage\.\SQLTriage.exe").Verdict);
        Assert.Equal(LeaseVerdict.ForeignInstall, Eval(ownExe: null).Verdict);
    }

    [Fact]
    public void ExeFromImagePath_readsQuotedAndUnquoted()
    {
        Assert.Equal(@"C:\A B\SQLTriage.exe", HostRole.ExeFromImagePath("\"C:\\A B\\SQLTriage.exe\" --service"));
        Assert.Equal(@"C:\AB\SQLTriage.exe", HostRole.ExeFromImagePath(@"C:\AB\SQLTriage.exe --service"));
        Assert.Null(HostRole.ExeFromImagePath(null));
    }

    /// <summary>S2-5 (gate G12, probe P1): a lock file this account is REALLY denied reading (an ACL deny, not a seam) is
    /// Unverifiable, so the window runs. A directory where the lock should be is Unverifiable too.</summary>
    [Fact]
    public void ALockFileReallyDeniedToThisAccount_isUnverifiable_soTheWindowRuns()
    {
        WriteLease(GoodLease());
        var lockPath = Path.Combine(_dir, HostRole.LockFileName);
        File.WriteAllText(lockPath, "");
        var fi = new FileInfo(lockPath);
        var sid = WindowsIdentity.GetCurrent().User!;
        var rule = new FileSystemAccessRule(sid, FileSystemRights.ReadData, AccessControlType.Deny);
        var sec = fi.GetAccessControl();
        sec.AddAccessRule(rule);
        fi.SetAccessControl(sec);
        try
        {
            Assert.Equal(LockProbe.Unverifiable, HostRole.ProbeLockFile(lockPath));
            var s = HostRole.Evaluate(new LeaseProbeInputs(_dir, Exe, OwnPid, Build, Now, HostRole.ProbeLockFile, () => null));
            Assert.Equal(LeaseVerdict.Unverifiable, s.Verdict);
            Assert.True(HostRole.Decide(typeof(WaitStatsService), false, () => s));
        }
        finally
        {
            var back = fi.GetAccessControl();
            back.RemoveAccessRule(rule);
            fi.SetAccessControl(back);
        }
        Assert.Equal(LockProbe.Free, HostRole.ProbeLockFile(lockPath));   // HARNESS: the deny, not the file, made it Unverifiable
        Assert.Equal(LockProbe.Unverifiable, HostRole.ProbeLockFile(_dir));
    }

    /// <summary>F4, the real probe: a file held for write sharing read is Held; released it is Free; absent it is Missing.</summary>
    [Fact]
    public void TheRealLockProbe_seesAHeldFile()
    {
        var path = Path.Combine(_dir, HostRole.LockFileName);
        Assert.Equal(LockProbe.Missing, HostRole.ProbeLockFile(path));
        using (new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
            Assert.Equal(LockProbe.Held, HostRole.ProbeLockFile(path));
        Assert.Equal(LockProbe.Free, HostRole.ProbeLockFile(path));
    }

    /// <summary>The test seam is per async flow: setting it here must not change what another flow sees.</summary>
    [Fact]
    public async Task TheStatusSeam_staysInItsOwnFlow()
    {
        // A flow started BEFORE this test sets the seam (as a parallel test's flow is) captured the context without it.
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = Task.Run(async () => { await go.Task; return HostRole.StatusForTests.Value; });
        HostRole.StatusForTests.Value = new HostLeaseStatus(LeaseVerdict.Verified, GoodLease(), "test", Now);   // judged at the lease's own clock (S2-1)
        try
        {
            Assert.False(HostRole.ShouldRunBackgroundEngines(typeof(WaitStatsService)));
            go.SetResult();
            Assert.Null(await other);
        }
        finally { HostRole.StatusForTests.Value = null; }
    }
}
