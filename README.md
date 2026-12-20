# SQLTriage

[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](LICENSE.txt)
[![Windows](https://img.shields.io/badge/Windows-x64-0078D6?logo=windows)](https://www.sqldba.org/get-sqltriage/)

**The audit your CIO can actually defend.** Free, open-source, agentless-by-default SQL Server audit and compliance assessment. 500+ checks, every one of them free. Most map to the controls they satisfy in NIST SP 800-53, CIS, DISA STIG, ISO 27001, SOC 2, PCI-DSS and HIPAA. The compliance map covers 30 frameworks across 10 regions.

The open alternative to Microsoft SQL Vulnerability Assessment, with deeper coverage. Most checks name where their rule comes from.

**[Get SQLTriage for Windows →](https://www.sqldba.org/get-sqltriage/)** · **[Live docs →](https://sqladrian.github.io/SQLTriage/)** · **[Security whitepaper →](https://sqladrian.github.io/SQLTriage/security)**

---

## What you get in 60 seconds

![SQLTriage v1.0 product tour in Daylight theme: CIO Dashboard, Audit Assessment, NIST 800-53 Ring Map, Code Hotspots, Disk I/O, Query Execution Plan, Live Wait Stats, and Navigation Map](docs/sql-server-dba-monitoring-demo.gif)

![Audit Assessment across 3 lab instances: 1,752 checks total (584 per server), 935 passed, 149 findings, 0 errors](docs/screenshots/v100/audit-assessment.webp)

Add a server and press Run. On our 3 lab instances (SQL Server 2022, 2017, and 2025) the assessment ran 584 checks per server (1,752 total): 935 passed, 149 findings, 0 errors. Each finding names the check that raised it, its category and how bad it is.

![CIO Dashboard in Daylight theme: Estate Executive Health 73 (Healthy), 32 critical findings, FAACT 0.54, Governance Maturity 70 Gold across 1,087 of 1,752 scored checks](docs/screenshots/v100/cio-dashboard.webp)

A board-ready governance score (Emerging -> Bronze -> Silver -> Gold -> Platinum), a multi-category breakdown, and licensing-cost visibility - generated from real DMV reads on real servers - the health checks install no agent and nothing on the target.

---

## Audit-first by design

| Compliance Ring Map (NIST 800-53) | Full Diagnostics |
|---|---|
| ![NIST 800-53 Ring Map linking hub checks to controls and lab instances with traced evidence](docs/screenshots/v100/compliance-ring-map.webp) | ![Full Diagnostics showing diagnostic script cards including sp_ineachdb, sp_Blitz, and sp_PerfCheck](docs/screenshots/v100/full-audit.webp) |
| Interactive ring map showing how shared root-cause checks roll up to framework controls and instances, with traced evidence paths. | Diagnostic script runner with sp_ineachdb, sp_Blitz, and sp_PerfCheck cards and CSV export. No licence key; the download asks only for an email address. |

**Everything in the download is free.** The complete check corpus — 500+ checks, most of them framework-mapped — the maturity roadmap, governance scoring, and first-class sp_BLITZ CSV import. No licence key, no paywalled checks, use it indefinitely. The download asks only for an email address.

**Beyond the tool:** estate consolidation modelling, peer-benchmarked CIO reports, and diagnostic roadmap engagements are services offered by the author — the tool's report ends with an export you can send if you want that depth. **Want the graded report done for you? [Book a free SQL check →](https://sqldba.org)**

---

## What the server is doing right now

The audit is the headline. The free download also shows what the server is doing now.

### Live Timeline (new, in the free download)

![Live Timeline: working sessions stacked by what they wait on (on CPU, blocked), with SQL Server CPU against the whole machine below](docs/screenshots/v0996/live-timeline.webp)

Working sessions as lanes, coloured by what they wait on: on CPU, waiting for CPU, disk, log write, blocked. SQL Server's CPU sits under them against the whole machine. Click the lanes to pin a moment; the arrow keys step one sample.

![Working sessions table: session 53 holds a lock, 107 waits on 53, 108 waits on 107](docs/screenshots/v0996/live-timeline-blocking.webp)

Who blocks whom, with the wait and how long it has lasted. Here session 53 sits in an open transaction, 107 waits on 53, and 108 waits on 107. The page also shows what watching costs: the CPU its own reads take on the server.

### Slow-query recording (paid editions, build 5747 and later)

![Slow-query recording: calls over 500 ms grouped by statement, with the parameter values each run used](docs/screenshots/v0996/slow-query-recording.webp)

Press Record and SQLTriage catches every call slower than your threshold until the countdown ends or you press Stop. Calls are grouped by statement, with the parameter values each run used and a runnable copy of each call. Recording creates an Extended Events session on the server and drops it when it stops. It needs No-Pants mode and the ALTER ANY EVENT SESSION permission. No-Pants mode is a paid-edition setting, so the free Community edition does not record. The calls stay in that window's memory only.

### Code Hotspots & Query Plan Viewer

| Code Hotspots (Cumulative) | Query Execution Plan |
|---|---|
| ![Code Hotspots cumulative treemap: 173 executions, 1.8 s CPU, 130,435 logical reads across 18 databases](docs/screenshots/v100/code-hotspots-cumulative.webp) | ![Graphical Query Execution Plan viewer showing multi-statement tabs, implicit convert warnings, Hash Match and Nested Loops operator costs](docs/screenshots/v100/query-plan-viewer.webp) |
| Drill-down treemap (DB -> object -> statement) of `sys.dm_exec_query_stats`, leaving out monitoring and system-catalogue queries. Toggle between Cumulative and Delta views when snapshots are stored. | Interactive graphical ShowPlan viewer with statement tabs, implicit convert warnings, `ARITHABORT` alert, and per-operator cost breakdown. |

### Disk IO - drive-lane view, real deltas, not month-old totals

![Disk IO: C:\ drive lane showing 1.5 TB used of 1.8 TB across 49 files sized by file size, hue-grouped by database, tempdb files dashed-outlined](docs/screenshots/v100/disk-io.webp)

Samples `sys.dm_io_virtual_file_stats` twice and shows the delta - current IO pressure, not since-startup cumulatives. Drive lanes group files per physical drive; HSL hue groups files by database; log files get diagonal striping; tempdb gets dashed outlines; live IOPS get a pulse animation on the heat dot.

---

## The whole feature surface

![Navigation Map: 584 audit checks across 30 frameworks organised into the 5-group left menu](docs/screenshots/v100/guide-navigation.webp)

Audit Assessment · Compliance Roadmap · CIO Dashboard · Compliance Map · Live Timeline · Query drill-down · Code Hotspots · Disk IO · Query Plan viewer · Server Health · Server Comparison · Index Analysis · Blocking Forensics · Memory Profile · Audit Log · Report Bundles · Remediation Playbooks · and more. Live Sessions, Wait Stats, Scheduled Tasks, Alerting and slow-query recording are in the paid editions.

---

## How it compares

| Capability | SQLTriage | sp_BLITZ | MS Vulnerability Assessment | SolarWinds DPA / Redgate |
|---|---|---|---|---|
| Cost | Free (GPL v3) | Free | Free (SSMS only) | $$$ per server |
| Agentless (assessment) | ✅ | ✅ | ✅ | ❌ |
| Audit-grade checks | **500+ (all free)** | 331 (measured 2026-09) | 87 (measured 2026-09) | - |
| Framework mapping (NIST / CIS / STIG / ISO / SOC 2 / PCI / HIPAA) | ✅ | ❌ | partial | ❌ |
| Maturity scoring (Emerging → Platinum) | ✅ | ❌ | ❌ | ❌ |
| Named source on most checks | ✅ | partial | ❌ | ❌ |
| Code hotspot delta (last-5-min view) | ✅ | ❌ | ❌ | ✅ |
| Drive-lane disk IO view | ✅ | ❌ | ❌ | ✅ |
| Findings PDF (failed checks) and Microsoft Assessment PDF (every row) | ✅ | ❌ | ❌ | ✅ |
| Single self-contained EXE | ✅ | n/a | n/a | ❌ |

**Positioning:** SQLTriage = audit-first compliance evidence with live monitoring built in. sp_BLITZ = one-time health check. MS VA = basic vulnerability scan. Enterprise tools = full observability at $$$.

---

## Quick start (60 seconds)

1. **[Get SQLTriage from sqldba.org](https://www.sqldba.org/get-sqltriage/)**. Enter your email address and you get a one-time download link.
2. Launch. The Community edition needs no key.
3. **Servers → Add Server** — pick a SQL instance, Windows auth or SQL login
4. **Audit Assessment → Run Audit** — 60-second run on a typical instance
5. Review the grid, drill into findings, export to PDF

The download also carries sp_triage, our free diagnostic procedure, as `scripts/SQLDBA.ORG.sp_triage.sql`.

---

## Built for the 15-year horizon

- **Agentless by default.** The health checks are read-only SELECTs and install nothing. The optional Full Diagnostics run is different. It installs helper procedures and result tables in master, lists them before it runs, and can remove the procedures and result tables it created when it finishes. Any that were already there stay.
- **Read-only by default** — the write paths are separate, opt-in pages an operator has to open and act on; nothing writes during a health-check audit or on connect. In the free download they are Full Diagnostics (helper procedures and result tables in master, listed and confirmed before it runs) and DBA Tools (dbatools and PowerShell commands you type), and both wait until you turn Read-only off. The paid editions add more write paths, each with its own gate, such as slow-query recording (an Extended Events session for the length of the recording) and the query plan viewer's index-create button. No-Pants mode gates the dangerous ones and Experimental Mode gates previews — both are safety interlocks, not authentication.
- **Audit-grade.** Most checks name where their rule comes from: Microsoft Learn, Brent Ozar, the CIS Benchmark and others. The report your auditor reads is the same report your DBA reads.
- **Single self-contained EXE** — .NET 10 bundled. The desktop window uses Microsoft's WebView2 runtime, which most Windows machines already have; where it is missing, SQLTriage asks before it downloads it.
- **Local-only by default** — no telemetry and no cloud dependency. From build 5783, no connection leaves the box without your yes. The full list is the egress inventory in [SECURITY.md](SECURITY.md).
- **Windows Service mode** — headless 24/7 for continuous monitoring, dashboards via Kestrel HTTPS.
- **DPAPI-wrapped credentials** — SQL passwords encrypted at rest with `CredentialProtector` (AES-256-GCM + DPAPI). [Security whitepaper →](https://sqladrian.github.io/SQLTriage/security)
- **Signed download** — `SQLTriage.exe` and the scripts in the Community download carry a code-signing signature. Windows may still warn on first run while the certificate builds reputation; here's [why, and how to check the signature yourself](https://sqladrian.github.io/SQLTriage/security-and-antivirus) (open source, signed, no telemetry).

---

## Where it shines

- **Regulated buyers** who need audit-grade evidence (SOC 2, HIPAA, FedRAMP, NIS2 prep)
- **MSPs / consulting firms** who need to walk into an engagement and produce a defensible scorecard in an hour
- **DBA teams** drowning in sp_BLITZ output that nobody acts on — SQLTriage translates the same findings into the framework language the CIO will fund
- **Vulnerability scan teams** who outgrew Microsoft SQL VA and don't want to pay enterprise pricing

## Where it isn't the answer

- Cross-platform monitoring (Oracle / PostgreSQL / MySQL — SQL Server only)
- Long-horizon performance data warehousing (use SQLWATCH or commercial tools for that — SQLTriage focuses on the current state + recent history)
- Hosted SaaS dashboards (single-tenant Windows desktop / service today)

---

## DevBridge (the self-driving demo)

If you saw SQLTriage driving itself in a demo video, that's **DevBridge** — a local automation bridge used to script the UI for development, testing, and demo recording.

- **Debug builds only.** Release builds, including the download from sqldba.org, do not contain it.
- **Off by default** even in debug builds — it only starts with the explicit `--devbridge` flag.
- **Loopback only.** It binds to `127.0.0.1` and is never reachable from another machine.

---

## Built with

.NET 10 · Blazor Hybrid (WPF + WebView2) · SQLite · Serilog · ApexCharts · QuestPDF · Azure SDK · BIP39

Standing on the shoulders of: **sp_BLITZ** (Brent Ozar) · **SQLWATCH** (Marcin Gminski) · **sp_triage** (sqldba.org) · **PerformanceMonitor** (Erik Darling) · **MadeiraToolbox** (Eitan Blumin) · **TigerToolbox** (Pedro Lopes) · **Ola Hallengren Maintenance Solution**.

---

## License

GPL-3.0 — see [`LICENSE.txt`](LICENSE.txt). Free for commercial use; modifications must remain open.

## Support

- Bugs / feature requests: [GitHub Issues](https://github.com/SQLAdrian/SQLTriage/issues)
- Discussion: [GitHub Discussions](https://github.com/SQLAdrian/SQLTriage/discussions)
- Check corrections: open an issue — accepted corrections are folded into the corpus with credit. (Framework PRs welcome; check content is curated, so check PRs are politely declined.)
- Web: [sqldba.org](https://sqldba.org)
