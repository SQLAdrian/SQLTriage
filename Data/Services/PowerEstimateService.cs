/* In the name of God, the Merciful, the Compassionate */
/*
 * PowerEstimateService — per-server electrical-power ESTIMATE + tuning headroom,
 * derived entirely from inside SQL (VIEW SERVER STATE; no agent, no admin).
 *
 * Companion + methodology: bpscripts/Estimate server power and tuning headroom.sql.
 * This is the maintainable C# port of that script's Model A (linear util->power,
 * Fan/Weber/Barroso ISCA 2007 linear form) + the hardware-class calibration that
 * was validated against a measured WattSeal reading.
 *
 * HONESTY (voice contract): everything here is a MODELLED low..high band, never a
 * measurement. Lead with the RELATIVE tuning delta; absolute watts are a hedged
 * secondary band that is SUPPRESSED on virtual/managed hosts (the physical host is
 * invisible there — a per-VM watt number is fiction). Tuning figures are "potential
 * avoidance IF capacity is reclaimed", never a guaranteed saving.
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    public class PowerEstimateService
    {
        private readonly ILogger<PowerEstimateService> _logger;
        private readonly ServerConnectionManager _connections;
        private readonly CheckExecutionService _checkExecutor;
        private readonly ConcurrentDictionary<string, (DateTime At, ServerPowerEstimate Est)> _cache =
            new(StringComparer.OrdinalIgnoreCase);

        // Re-probe at most this often per server (the ring buffer only refreshes ~1/min).
        private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(90);

        // Translation defaults — editable later via config; disclosed in the readout.
        // $/kWh + grid CO2 — editable per deployment via Config/power-pricing.json (these are the fallback).
        private double _costPerKwh = 0.15;   // US-ish; EU/UK ~0.30+, NZ ~0.13
        private double _co2KgPerKwh = 0.40;  // grid kgCO2e/kWh (world ~0.40)
        private bool _ratesLoaded;
        private const int HoursPerYear = 8760;
        private const double TuneCutLow = 0.10;          // illustrative SQL CPU-work reduction band
        private const double TuneCutHigh = 0.30;
        private const double PsuEffLow = 0.82, PsuEffHigh = 0.90;
        private const double RamWattPer16GbLow = 3.0, RamWattPer16GbHigh = 5.0;
        private const double DiskBaseLow = 5.0, DiskBaseHigh = 10.0;
        private const int MinUptimeDaysForAnnual = 7;

        // ── Tuning-headroom band (DD-honest — evidence-fired, never a flat percentage) ──
        // Each named contribution below is added to a server's RELATIVE tuning-headroom
        // low/high band ONLY when a specific, actually-executed corpus check verdict is a
        // real FAIL/WARN for that server. Does NOT touch the absolute watts/kWh/cost/CO2
        // model above (TuneCutLow/TuneCutHigh), which stays the cited Fan/Weber/Barroso
        // "if capacity is reclaimed" translation band.
        //
        // Verdict semantics — CORRECTED 2026-07-20 (ruling #4). The previous note here said
        // "Passed collapses PASS/SKIP/INFO -> true and ... only ceases to be true for a genuine
        // FAIL/WARN verdict", i.e. it asserted WARN sets Passed == false. That is no longer true:
        // ruling #4 moved WARN onto the not-a-failure tier, so WARN now rides Passed == true
        // alongside PASS/SKIP/INFO. Left unrevised, the comment would have licensed a future
        // reader to treat !r.Passed as "includes WARN" — it does not.
        //
        // The FILTER below is unchanged and is still correct, for a reason the old comment did
        // not state: a WARN means the check could not fully assess the target, so it establishes
        // no headroom evidence and must not fire a tuning contribution. Excluding it is the
        // honest behaviour, and it now happens via Passed == true rather than by the old
        // (mistaken) assumption. IsCorrupted (blocked, integrity mismatch) and a populated
        // ErrorMessage (execution exception) also set Passed == false but are NOT a verdict about
        // the server, so those stay explicitly excluded below.

        /// <summary>Power-plan-not-High-Performance check id (the OS-state corpus check).</summary>
        private const string PowerPlanCheckId = "SQLT-VA-POWER-PLAN-HIGH-PERFORMANCE";

        /// <summary>
        /// MAXDOP / parallelism-configuration checks. A real FAIL on ANY one of these fires
        /// the "parallelism" contribution once per server (not stacked per failing check) —
        /// they're evidence of the same underlying misconfiguration class.
        /// </summary>
        private static readonly HashSet<string> ParallelismCheckIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "SQLT-BPCHK-00220-PARALLELISM-MAXDOP",                          // MAXDOP misconfigured
            "SQLT-CUSTOM-MAXDOP",                                           // MAXDOP not aligned to cores-per-NUMA-node
            "SQLT-CORE-TUNE-COST-THRESHOLD-FOR-PARALLELISM-DEFAULT-5-IS-O", // obsolete default cost threshold for parallelism
        };

        /// <summary>
        /// High-fragmentation / GUID-clustered-key index-health checks. A real FAIL on
        /// either fires the "index health" contribution once per server.
        /// </summary>
        private static readonly HashSet<string> IndexHealthCheckIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "SQLT-CUSTOM-INDEX-FRAGMENTATION",                              // rowstore index fragmented above rebuild threshold
            "SQLT-CORE-DETECT-USE-OF-GUID-UNIQUEIDENTIFIER-IN-CLUSTERED-I", // GUID clustered key -> severe fragmentation
        };

        // Point bands per fired contribution.
        // Power-plan: Balanced's CPU frequency-scaling penalty on SQL Server workloads is
        // widely measured at ~10-15% throughput — Microsoft's own High-Performance
        // recommendation + Glenn Berry's published CPU-Z clock-throttling demonstrations —
        // this is a conservative energy-per-unit-work headroom band, not the full
        // throughput figure. Parallelism/index-health bands are heuristic and kept modest:
        // cross-socket scheduling / oversubscribed parallelism, and excess logical IO/CPU
        // per query from fragmented or GUID-keyed indexes, both burn cycles without
        // proportional work.
        private const int PowerPlanLowPts = 3, PowerPlanHighPts = 10;
        private const int ParallelismLowPts = 1, ParallelismHighPts = 4;
        private const int IndexHealthLowPts = 1, IndexHealthHighPts = 4;

        /// <summary>Ceiling for the ESTATE (cpu_count-weighted mean) tuning-headroom high band.</summary>
        public const int TuningHeadroomHighCap = 25;

        /// <summary>Stable driver key -> display label, shared with the estate driver-line builder.</summary>
        public static readonly IReadOnlyDictionary<string, string> TuningHeadroomLabels = new Dictionary<string, string>
        {
            ["power-plan"] = "Balanced power plan",
            ["parallelism"] = "parallelism findings",
            ["index-health"] = "index findings",
        };

        public PowerEstimateService(ILogger<PowerEstimateService> logger, ServerConnectionManager connections, CheckExecutionService checkExecutor)
        {
            _logger = logger;
            _connections = connections;
            _checkExecutor = checkExecutor;
        }

        /// <summary>
        /// Probe a server and return its power estimate. Cached per server for a short TTL.
        /// Returns null when the server can't be reached or the DMVs are unreadable.
        /// </summary>
        public async Task<ServerPowerEstimate?> GetEstimateAsync(string serverName, bool forceRefresh = false)
        {
            if (string.IsNullOrWhiteSpace(serverName)) return null;

            if (!forceRefresh
                && _cache.TryGetValue(serverName, out var hit)
                && (DateTime.UtcNow - hit.At) < CacheTtl)
            {
                return hit.Est;
            }

            try
            {
                var inputs = await ProbeAsync(serverName);
                if (inputs is null) return null;

                EnsureRates();
                var est = Model(inputs);
                ApplyTuningHeadroom(est, serverName);
                _cache[serverName] = (DateTime.UtcNow, est);
                return est;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Power estimate probe failed for {Server}", serverName);
                return null;
            }
        }

        // Per-fix power-saving band: the remediation type's reduction range applied to the
        // server's SQL CPU dynamic power. Relative %-band always; watts only on a physical
        // host (suppressed on VM/cloud, where an absolute number is fiction).
        public async Task<FixPowerSaving?> EstimateFixSavingAsync(string serverName, RemediationType type)
        {
            var est = await GetEstimateAsync(serverName);
            if (est is null) return null;
            return SavingFrom(est, type);
        }

        /// <summary>
        /// Peek the per-server estimate cache WITHOUT probing. Returns false when there is
        /// no cached estimate — the caller should then show the RELATIVE band only and never
        /// block the UI on a live DMV probe (the approval-gate honesty rule). The cached
        /// value is illustrative, so a slightly stale entry (past the refresh TTL) is fine.
        /// </summary>
        public bool TryGetCached(string serverName, out ServerPowerEstimate? estimate)
        {
            estimate = null;
            if (string.IsNullOrWhiteSpace(serverName)) return false;
            if (_cache.TryGetValue(serverName, out var hit)) { estimate = hit.Est; return true; }
            return false;
        }

        /// <summary>
        /// Synchronous projection of an already-fetched estimate onto a fix class.
        /// Lets the UI render the band from a cached estimate without an async probe
        /// mid-render. Relative %-band always; watts only on a physical host.
        /// </summary>
        public static FixPowerSaving SavingFrom(ServerPowerEstimate est, RemediationType type)
        {
            var (lo, hi) = ReductionBand(type);
            int? wLo = null, wHi = null;
            if (est.AbsoluteApplicable && est.SqlCpuWattsHigh.HasValue)
            {
                wLo = (int)Math.Round(est.SqlCpuWattsLow!.Value * lo / 100.0);
                wHi = (int)Math.Round(est.SqlCpuWattsHigh.Value * hi / 100.0);
            }
            return new FixPowerSaving(lo, hi, wLo, wHi);
        }

        /// <summary>Illustrative CPU-work reduction band per fix class (matches the bpscript Model B).</summary>
        public static (int Low, int High) ReductionBand(RemediationType type) => type switch
        {
            RemediationType.IndexAddRebuild => (10, 40),
            RemediationType.MaxdopParamSniff => (5, 25),
            RemediationType.IoReduction => (10, 35),
            RemediationType.PlanQuality => (10, 30),
            _ => (3, 10),
        };

        // Load $/kWh + CO2 intensity from Config/power-pricing.json once; fall back to defaults.
        private void EnsureRates()
        {
            if (_ratesLoaded) return;
            _ratesLoaded = true;
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, "Config", "power-pricing.json");
                if (!File.Exists(path)) return;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var r = doc.RootElement;
                if (r.TryGetProperty("costPerKwh", out var c) && c.TryGetDouble(out var cv) && cv > 0) _costPerKwh = cv;
                if (r.TryGetProperty("co2KgPerKwh", out var e) && e.TryGetDouble(out var ev) && ev > 0) _co2KgPerKwh = ev;
            }
            catch (Exception ex) { _logger.LogDebug(ex, "power-pricing.json load failed; using defaults"); }
        }

        // ── Raw-input probe (one round trip; no WAITFOR — storage term uses the base band) ──
        private async Task<ServerPowerInputs?> ProbeAsync(string serverName)
        {
            var conn = _connections.GetEnabledConnections()
                .FirstOrDefault(c => c.GetServerList()
                    .Any(s => string.Equals(s, serverName, StringComparison.OrdinalIgnoreCase)));
            if (conn is null) return null;

            var connStr = conn.GetConnectionString(serverName, "master") +
                          ";Connect Timeout=5;Application Name=SQLTriage-PowerProbe";
            using var sql = new SqlConnection(connStr);
            await sql.OpenAsync();

            using var cmd = sql.CreateCommand();
            cmd.CommandTimeout = 8;
            // Ring buffer records are parsed app-side with CpuRingRecord.TryParse to avoid server-side XML shredding.
            cmd.CommandText = SqlSessionSafety.DefaultPrefix + @"
SET NOCOUNT ON;
DECLARE @cpu int, @ht int, @memkb bigint, @vm sysname, @start datetime;
SELECT @cpu = cpu_count,
       @ht  = NULLIF(hyperthread_ratio, 0),
       @memkb = physical_memory_kb,
       @vm  = virtual_machine_type_desc,
       @start = sqlserver_start_time
FROM sys.dm_os_sys_info;

DECLARE @uptimeSec bigint = NULLIF(DATEDIFF(SECOND, @start, GETDATE()), 0);
DECLARE @workerPct decimal(9,2) = CONVERT(decimal(9,2),
        ISNULL((SELECT SUM(CONVERT(float, total_worker_time)) FROM sys.dm_exec_query_stats), 0)
        / (CONVERT(float, @cpu) * ISNULL(@uptimeSec, 1) * 1000000.0) * 100.0);

SELECT
    cpu_count       = @cpu,
    hyperthread     = ISNULL(@ht, 1),
    physical_mem_kb = @memkb,
    vm_type         = @vm,
    engine_edition  = CONVERT(int, SERVERPROPERTY('EngineEdition')),
    uptime_days     = DATEDIFF(DAY, @start, GETDATE()),
    sql_worker_pct  = CASE WHEN @workerPct < 0 THEN 0 WHEN @workerPct > 100 THEN 100 ELSE @workerPct END;

SELECT TOP (60) record
FROM sys.dm_os_ring_buffers
WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR'
  AND record LIKE N'%<SystemHealth>%'
ORDER BY [timestamp] DESC;";

            using var rdr = await cmd.ExecuteReaderAsync();
            if (!await rdr.ReadAsync()) return null;

            int Ord(string n) => rdr.GetOrdinal(n);
            int GetInt(string n) => rdr.IsDBNull(Ord(n)) ? 0 : Convert.ToInt32(rdr[n]);
            decimal GetDec(string n) => rdr.IsDBNull(Ord(n)) ? 0m : Convert.ToDecimal(rdr[n]);

            var cpuCount = GetInt("cpu_count");
            var hyperthread = Math.Max(1, GetInt("hyperthread"));
            var physicalMemKb = rdr.IsDBNull(Ord("physical_mem_kb")) ? 0L : Convert.ToInt64(rdr["physical_mem_kb"]);
            var vmType = rdr.IsDBNull(Ord("vm_type")) ? "NONE" : rdr.GetString(Ord("vm_type"));
            var engineEdition = GetInt("engine_edition");
            var uptimeDays = GetInt("uptime_days");
            var sqlWorkerPct = (double)GetDec("sql_worker_pct");

            var ringRecords = new List<string?>();
            if (await rdr.NextResultAsync())
            {
                while (await rdr.ReadAsync())
                    ringRecords.Add(rdr.IsDBNull(0) ? null : rdr.GetString(0));
            }

            var (hostBusyPct, sqlCpuPct, cpuHistoryOk) = ComputeCpuMetrics(ringRecords);

            return new ServerPowerInputs
            {
                ServerName = serverName,
                CpuCount = cpuCount,
                HyperthreadRatio = hyperthread,
                PhysicalMemoryKb = physicalMemKb,
                VmType = vmType,
                EngineEdition = engineEdition,
                UptimeDays = uptimeDays,
                HostBusyPct = hostBusyPct,
                SqlCpuPct = sqlCpuPct,
                SqlWorkerPct = sqlWorkerPct,
                CpuHistoryOk = cpuHistoryOk,
            };
        }

        internal static (double HostBusyPct, double SqlCpuPct, bool CpuHistoryOk) ComputeCpuMetrics(IEnumerable<string?> records)
        {
            double sqlSum = 0;
            int sqlCount = 0;
            double busySum = 0;
            int busyCount = 0;

            foreach (var rec in records)
            {
                if (!CpuRingRecord.TryParse(rec, out var sqlPct, out var idlePct))
                    continue;
                sqlSum += sqlPct;
                sqlCount++;
                if (idlePct.HasValue)
                {
                    busySum += 100 - idlePct.Value;
                    busyCount++;
                }
            }

            var sqlCpuPct = sqlCount > 0 ? Math.Round(sqlSum / sqlCount, 2, MidpointRounding.AwayFromZero) : 0.0;
            var hostBusyPct = busyCount > 0 ? Math.Round(busySum / busyCount, 2, MidpointRounding.AwayFromZero) : 0.0;
            return (hostBusyPct, sqlCpuPct, busyCount > 0);
        }

        // ── Model A (+ hardware class, VM suppression, worker-time basis) in C# ──
        private ServerPowerEstimate Model(ServerPowerInputs i)
        {
            bool isManaged = i.EngineEdition is 5 or 6 or 8 or 11;        // Azure SQL DB / Synapse / MI / Edge
            bool isVirtual = !string.IsNullOrEmpty(i.VmType) && !string.Equals(i.VmType, "NONE", StringComparison.OrdinalIgnoreCase);
            int sockets = Math.Max(1, i.HyperthreadRatio > 0 ? i.CpuCount / i.HyperthreadRatio : 1);
            double ramGb = i.PhysicalMemoryKb / 1024.0 / 1024.0;

            var cls = Classify(isManaged, isVirtual, sockets, i.CpuCount, ramGb);
            var b = Bands(cls);

            // Absolute watts are only honest on a non-managed, non-virtual (physical) host.
            bool absApplicable = !isManaged && !isVirtual;
            bool annualAllowed = absApplicable && i.UptimeDays >= MinUptimeDaysForAnnual && i.CpuHistoryOk;

            double util = Math.Clamp(i.HostBusyPct / 100.0, 0, 1);
            // Stable basis for tuning/annual so an idle-at-sample-time-but-busy server isn't zeroed.
            double basisPct = Math.Max(i.SqlCpuPct, i.SqlWorkerPct);

            // CPU / RAM / disk -> whole-server band.
            double cpuLo = sockets * b.TdpLo * (b.IdleLo + (1 - b.IdleLo) * util);
            double cpuHi = sockets * b.TdpHi * (b.IdleHi + (1 - b.IdleHi) * util);
            double ramLo = (ramGb / 16.0) * RamWattPer16GbLow;
            double ramHi = (ramGb / 16.0) * RamWattPer16GbHigh;
            double srvLo = (cpuLo + ramLo + DiskBaseLow) / PsuEffHigh + b.OvhLo;
            double srvHi = (cpuHi + ramHi + DiskBaseHigh) / PsuEffLow + b.OvhHi;

            // Saving band (CPU dynamic term only) — paired consistently so it can't invert.
            double savedLo = sockets * b.TdpLo * (1 - b.IdleLo) * (basisPct * TuneCutLow / 100.0) / PsuEffHigh;
            double savedHi = sockets * b.TdpHi * (1 - b.IdleHi) * (basisPct * TuneCutHigh / 100.0) / PsuEffLow;
            savedLo = Math.Max(0, savedLo);
            savedHi = Math.Max(0, savedHi);

            double kWhLo = savedLo * HoursPerYear / 1000.0;
            double kWhHi = savedHi * HoursPerYear / 1000.0;

            return new ServerPowerEstimate
            {
                ServerName = i.ServerName,
                HardwareClass = cls,
                IsVirtual = isVirtual,
                IsManaged = isManaged,
                AbsoluteApplicable = absApplicable,
                CpuCount = i.CpuCount,
                HostBusyPct = i.HostBusyPct,
                SqlCpuPct = i.SqlCpuPct,
                // Evidence-based, not a flat constant — filled in by ApplyTuningHeadroom
                // right after Model() returns (see GetEstimateAsync). 0/0 here is the honest
                // "no evidence looked at yet" default, never a fabricated placeholder range.
                TuneCutLowPct = 0,
                TuneCutHighPct = 0,
                ServerWattsLow = absApplicable ? (int?)Math.Round(srvLo) : null,
                ServerWattsHigh = absApplicable ? (int?)Math.Round(srvHi) : null,
                TunedWattsLow = absApplicable ? (int?)Math.Round(srvLo - savedLo) : null,
                TunedWattsHigh = absApplicable ? (int?)Math.Round(srvHi - savedHi) : null,
                SqlCpuWattsLow = absApplicable ? (int?)Math.Round(sockets * b.TdpLo * (1 - b.IdleLo) * (basisPct / 100.0) / PsuEffHigh) : null,
                SqlCpuWattsHigh = absApplicable ? (int?)Math.Round(sockets * b.TdpHi * (1 - b.IdleHi) * (basisPct / 100.0) / PsuEffLow) : null,
                AnnualKWhLow = annualAllowed ? (int?)Math.Round(kWhLo) : null,
                AnnualKWhHigh = annualAllowed ? (int?)Math.Round(kWhHi) : null,
                AnnualCostLowUsd = annualAllowed ? (int?)Math.Round(kWhLo * _costPerKwh) : null,
                AnnualCostHighUsd = annualAllowed ? (int?)Math.Round(kWhHi * _costPerKwh) : null,
                AnnualCo2KgLow = annualAllowed ? (int?)Math.Round(kWhLo * _co2KgPerKwh) : null,
                AnnualCo2KgHigh = annualAllowed ? (int?)Math.Round(kWhHi * _co2KgPerKwh) : null,
            };
        }

        // Fills the DTO's tuning-headroom band from real corpus check verdicts for this
        // server. Best-effort: a lookup failure leaves the honest 0/0 "no signal" default
        // set by Model() rather than aborting the (already-valid) DMV-derived estimate.
        private void ApplyTuningHeadroom(ServerPowerEstimate est, string serverName)
        {
            try
            {
                var results = _checkExecutor.GetResults(serverName, maxCount: int.MaxValue);
                var headroom = ComputeTuningHeadroom(serverName, results);
                est.TuneCutLowPct = headroom.LowPct;
                est.TuneCutHighPct = headroom.HighPct;
                est.TuningHeadroomDrivers = headroom.Drivers;
                est.HeadroomState = headroom.State;
            }
            catch (Exception ex)
            {
                // The band stays 0/0, and the STATE now says why it is 0 rather than leaving the
                // reader to infer a measured zero from it (2026-08-08).
                est.HeadroomState = TuningHeadroomState.LookupFailed;
                _logger.LogDebug(ex, "Tuning-headroom evidence lookup failed for {Server}; leaving band at 0", serverName);
            }
        }

        /// <summary>
        /// Per-server tuning-headroom band, computed ENTIRELY from real corpus check
        /// verdicts for that server (see the class-level comment for the verdict-semantics
        /// basis). No qualifying evidence anywhere -> LowPct/HighPct are both 0 and Drivers
        /// is empty — the honest "no signal" state, never a fabricated range. Pure/static
        /// so it's independently unit-testable against synthetic CheckResult lists.
        ///
        /// <para><see cref="ServerTuningHeadroom.State"/> splits that zero in two, because the two
        /// halves are different facts and a reader is entitled to know which one they have: no check
        /// results for this server AT ALL (nothing was looked at) versus results present with nothing
        /// qualifying (something was looked at and found no headroom driver). The 0/0 band alone
        /// cannot tell them apart, and the status-bar chip printed "tuning headroom ~0–0%" for both —
        /// which reads as a measured zero either way.</para>
        /// </summary>
        public static ServerTuningHeadroom ComputeTuningHeadroom(string serverName, IReadOnlyList<CheckResult>? results)
        {
            var headroom = new ServerTuningHeadroom { ServerName = serverName };
            if (results is null || results.Count == 0) return headroom;   // State stays NoCheckResults

            // Results exist, so something WAS examined. Downgraded to EvidenceFired below if any
            // contribution actually fires.
            headroom.State = TuningHeadroomState.NoQualifyingFindings;

            // A real FAIL/WARN verdict: not-passed, not blocked (integrity), not an
            // execution exception (ErrorMessage populated) — an actual authored verdict.
            bool RealFail(string checkId) => results.Any(r =>
                string.Equals(r.CheckId, checkId, StringComparison.OrdinalIgnoreCase)
                && !r.Passed && !r.IsCorrupted && string.IsNullOrEmpty(r.ErrorMessage));

            if (RealFail(PowerPlanCheckId))
            {
                headroom.LowPct += PowerPlanLowPts;
                headroom.HighPct += PowerPlanHighPts;
                headroom.Drivers.Add("power-plan");
            }
            if (ParallelismCheckIds.Any(RealFail))
            {
                headroom.LowPct += ParallelismLowPts;
                headroom.HighPct += ParallelismHighPts;
                headroom.Drivers.Add("parallelism");
            }
            if (IndexHealthCheckIds.Any(RealFail))
            {
                headroom.LowPct += IndexHealthLowPts;
                headroom.HighPct += IndexHealthHighPts;
                headroom.Drivers.Add("index-health");
            }

            // Keyed off the drivers, not off the percentages: the drivers ARE the evidence, and a
            // future contribution worth 0 points must not read as "evidence fired".
            if (headroom.Drivers.Count > 0) headroom.State = TuningHeadroomState.EvidenceFired;

            return headroom;
        }

        private static string Classify(bool managed, bool virt, int sockets, int cpu, double ramGb)
        {
            if (managed || virt) return "vm_unknown";
            if (sockets >= 2) return "server_2s";
            if (cpu >= 16 || ramGb >= 64) return "server_1s";
            if (cpu >= 6 || ramGb >= 24) return "desktop";
            return "laptop_mobile";
        }

        // TDP is whole-CPU for laptop/desktop, per-socket for servers. Bands deliberately wide.
        private static (double TdpLo, double TdpHi, double IdleLo, double IdleHi, double OvhLo, double OvhHi) Bands(string cls) => cls switch
        {
            "laptop_mobile" => (15, 45, 0.15, 0.30, 5, 15),
            "desktop"       => (35, 125, 0.20, 0.35, 20, 50),
            "server_1s"     => (105, 205, 0.40, 0.55, 30, 60),
            "server_2s"     => (105, 205, 0.40, 0.55, 50, 100),
            _               => (30, 205, 0.30, 0.55, 15, 80),  // vm_unknown — very wide
        };
    }

    // ── DTOs ──
    public class ServerPowerInputs
    {
        public string ServerName { get; set; } = "";
        public int CpuCount { get; set; }
        public int HyperthreadRatio { get; set; } = 1;
        public long PhysicalMemoryKb { get; set; }
        public string VmType { get; set; } = "NONE";
        public int EngineEdition { get; set; }
        public int UptimeDays { get; set; }
        public double HostBusyPct { get; set; }
        public double SqlCpuPct { get; set; }
        public double SqlWorkerPct { get; set; }
        public bool CpuHistoryOk { get; set; }
    }

    public class ServerPowerEstimate
    {
        public string ServerName { get; set; } = "";
        public string HardwareClass { get; set; } = "";
        public bool IsVirtual { get; set; }
        public bool IsManaged { get; set; }
        /// <summary>True only on a physical host — absolute watts are fiction on VM/cloud, so they're suppressed.</summary>
        public bool AbsoluteApplicable { get; set; }

        public double HostBusyPct { get; set; }
        public double SqlCpuPct { get; set; }
        /// <summary>From sys.dm_os_sys_info (ProbeAsync) — the estate rollup's weighting basis.</summary>
        public int CpuCount { get; set; }
        public int TuneCutLowPct { get; set; }
        public int TuneCutHighPct { get; set; }
        /// <summary>Which named contributions fired for this server (e.g. "power-plan", "parallelism", "index-health") — see PowerEstimateService.TuningHeadroomLabels for display text. Empty when TuneCutLowPct/HighPct are both 0.</summary>
        public List<string> TuningHeadroomDrivers { get; set; } = new();

        /// <summary>
        /// WHY the band is what it is. Defaults to <see cref="TuningHeadroomState.NoCheckResults"/>,
        /// which is the state a freshly modelled estimate is in before
        /// <c>ApplyTuningHeadroom</c> has looked at anything — so an estimate that never reached the
        /// evidence pass claims nothing. Read this before printing the band: 0–0% is not a
        /// measurement of zero headroom unless the state says findings were examined.
        /// </summary>
        public TuningHeadroomState HeadroomState { get; set; } = TuningHeadroomState.NoCheckResults;

        // Absolute band (null when suppressed on VM/managed).
        public int? ServerWattsLow { get; set; }
        public int? ServerWattsHigh { get; set; }
        public int? TunedWattsLow { get; set; }
        public int? TunedWattsHigh { get; set; }

        /// <summary>SQL-attributable CPU dynamic watts (the per-100%-cut base). Null when absolute is suppressed.</summary>
        public int? SqlCpuWattsLow { get; set; }
        public int? SqlCpuWattsHigh { get; set; }

        // Annual avoidance (null unless physical + >= 7 days uptime). "Potential, if reclaimed."
        public int? AnnualKWhLow { get; set; }
        public int? AnnualKWhHigh { get; set; }
        public int? AnnualCostLowUsd { get; set; }
        public int? AnnualCostHighUsd { get; set; }
        public int? AnnualCo2KgLow { get; set; }
        public int? AnnualCo2KgHigh { get; set; }

        /// <summary>
        /// The honest, relative-first one-liner for the status-bar chip's tooltip. Conditioned on
        /// <see cref="HeadroomState"/> rather than on the band being 0, so the two kinds of zero are
        /// not described with one sentence: "no signal detected" implies detection was attempted, and
        /// with no check results for the server nothing was.
        /// </summary>
        public string RelativeHeadline => HeadroomState switch
        {
            TuningHeadroomState.EvidenceFired =>
                $"Tuning could cut this server's compute energy ~{TuneCutLowPct}–{TuneCutHighPct}% (modelled)",
            TuningHeadroomState.NoQualifyingFindings =>
                "No tuning-headroom finding for this server in the checks that have run (modelled)",
            TuningHeadroomState.LookupFailed =>
                "Tuning headroom not established — reading this server's check results failed",
            _ =>
                "Tuning headroom not assessed — no check results for this server yet",
        };

        /// <summary>
        /// The status-bar chip's relative-branch label. Says which of the four states it is in, in
        /// four words or so. Before 2026-08-08 it was interpolated straight from the band, so a
        /// server with no check results carried "tuning headroom ~0–0% (this server)" on every page —
        /// arithmetically the model's output, and read by anyone as a measured zero.
        /// </summary>
        public string RelativeChipLabel => HeadroomState switch
        {
            TuningHeadroomState.EvidenceFired =>
                $"tuning headroom ~{TuneCutLowPct}–{TuneCutHighPct}% (this server)",
            TuningHeadroomState.NoQualifyingFindings =>
                "tuning headroom: no findings (this server)",
            TuningHeadroomState.LookupFailed =>
                "tuning headroom: unavailable (this server)",
            _ =>
                "tuning headroom: not assessed (this server)",
        };

        public string AbsoluteBand =>
            AbsoluteApplicable && ServerWattsLow.HasValue
                ? $"~{ServerWattsLow}–{ServerWattsHigh} W (estimate)"
                : IsManaged ? "n/a (managed service)" : "shared host — not shown";
    }

    /// <summary>A per-fix power-saving estimate: a relative %-of-CPU-work band, plus a watt band on a physical host.</summary>
    public readonly record struct FixPowerSaving(int LowPct, int HighPct, int? WattsLow, int? WattsHigh);

    /// <summary>
    /// Why a tuning-headroom band holds the numbers it holds. The default (0) must be the state that
    /// claims LEAST, so an object nobody filled in asserts nothing.
    /// </summary>
    public enum TuningHeadroomState
    {
        /// <summary>No check results for this server, so no evidence was examined. Not a zero result.</summary>
        NoCheckResults,
        /// <summary>Check results exist and none of them fires a headroom contribution.</summary>
        NoQualifyingFindings,
        /// <summary>Reading the server's check results faulted, so nothing was examined.</summary>
        LookupFailed,
        /// <summary>At least one named contribution fired; LowPct/HighPct are a real band.</summary>
        EvidenceFired,
    }

    /// <summary>
    /// A single server's evidence-fired tuning-headroom band (see
    /// PowerEstimateService.ComputeTuningHeadroom). LowPct/HighPct are both 0 and Drivers
    /// is empty when no qualifying corpus check FAILed/WARNed for this server — and
    /// <see cref="State"/> says whether that is because nothing qualified or because nothing was
    /// looked at.
    /// </summary>
    public class ServerTuningHeadroom
    {
        public string ServerName { get; set; } = "";
        public int LowPct { get; set; }
        public int HighPct { get; set; }
        public List<string> Drivers { get; set; } = new();
        public TuningHeadroomState State { get; set; } = TuningHeadroomState.NoCheckResults;
    }
}
