---
layout: default
title: SQLTriage — Open SQL Server Audit & Compliance Assessment
description: 500+ audit checks for SQL Server, most mapped to NIST, CIS, STIG, ISO 27001, SOC 2, PCI-DSS and HIPAA controls. The auditable open alternative to Microsoft SQL Vulnerability Assessment.
---
<!-- In the name of God, the Merciful, the Compassionate -->
<!-- Bismillah ar-Rahman ar-Raheem -->

<section class="hero">
  <div class="container hero-inner">
    <span class="hero-eyebrow">Audit · Compliance · Performance</span>
    <h1>The audit your CIO can actually defend.</h1>
    <p class="lede">
      <strong>500+ checks</strong>, most mapped to NIST 800-53, CIS Benchmarks, DISA STIG,
      ISO 27001, SOC 2, PCI-DSS, HIPAA. The open alternative to Microsoft SQL Vulnerability
      Assessment, with deeper coverage. Most checks name where their rule comes from.
    </p>
    <div class="cta-row">
      <a class="btn btn-primary" href="https://www.sqldba.org/get-sqltriage/">Get SQLTriage for Windows</a>
      <a class="btn btn-ghost" href="https://github.com/SQLAdrian/SQLTriage">View on GitHub</a>
    </div>
    <div class="hero-meta">
      <div class="hero-meta-item">
        <span class="num">500+</span>
        <span class="label">Audit checks</span>
      </div>
      <div class="hero-meta-item">
        <span class="num">30</span>
        <span class="label">Compliance frameworks</span>
      </div>
      <div class="hero-meta-item">
        <span class="num">0</span>
        <span class="label">Agent installations</span>
      </div>
      <div class="hero-meta-item">
        <span class="num">$0</span>
        <span class="label">Per-server licensing</span>
      </div>
    </div>
  </div>
</section>

<section class="section" id="what-it-is">
  <div class="container">
    <div class="section-eyebrow">// what it is</div>
    <h2 class="section-title">A SQL Server audit tool that produces evidence, not opinions.</h2>
    <p class="section-lede">
      SQLTriage audits your SQL Server estate with read-only checks. It maps most findings to the
      specific clauses your auditor cares about. It emits a board-ready PDF. Most checks name
      where their rule comes from. While the audit is running, it doubles as a
      monitoring dashboard. The audit is the headline.
    </p>
    <div class="feature-grid">
      <div class="card">
        <h3>Framework-mapped findings</h3>
        <p>Most findings cite the specific NIST 800-53, CIS, ISO 27001, SOC 2, PCI-DSS, HIPAA or FedRAMP control they satisfy. No generic "configuration management" labels.</p>
      </div>
      <div class="card">
        <h3>Evidence-grade citations</h3>
        <p>Most checks name where their rule comes from: Microsoft Learn, Brent Ozar, the CIS Benchmark and others. Auditors verify; we cite.</p>
      </div>
      <div class="card">
        <h3>Maturity roadmap</h3>
        <p>5-level DBA maturity model. See exactly where each instance sits and the next step to advance.</p>
      </div>
      <div class="card">
        <h3>Boardroom PDF</h3>
        <p>Cover page, executive summary, framework coverage table, integrity hash, signature page. Ready for the audit committee, not a wall of YAML.</p>
      </div>
      <div class="card">
        <h3>Read-only by default</h3>
        <p>Every check is a SELECT against DMVs. The checks write nothing and change no schema, and no agent runs on the SQL Server. Connect, scan, leave.</p>
      </div>
      <div class="card">
        <h3>Live monitoring companion</h3>
        <p>While the audit is queued, watch blocking chains, query plans and dashboards, and in the paid editions wait stats and live sessions. The "while you wait" surface, not the headline.</p>
      </div>
    </div>
  </div>
</section>

<section class="section" id="frameworks">
  <div class="container">
    <div class="section-eyebrow">// frameworks</div>
    <h2 class="section-title">Framework-mapped compliance. Per-control evidence.</h2>
    <p class="section-lede">
      Most checks name the framework controls they relate to. Each mapping says how close it is:
      a direct match, or related.
    </p>
    <div class="framework-grid">
      <span class="fw-chip"><strong>NIST</strong>800-53 Rev 5</span>
      <span class="fw-chip"><strong>CIS</strong>SQL Server Benchmark</span>
      <span class="fw-chip"><strong>DISA</strong>STIG</span>
      <span class="fw-chip"><strong>ISO</strong>27001:2022</span>
      <span class="fw-chip"><strong>SOC 2</strong>Trust Services Criteria</span>
      <span class="fw-chip"><strong>PCI-DSS</strong>v4.0</span>
      <span class="fw-chip"><strong>HIPAA</strong>Security Rule</span>
      <span class="fw-chip"><strong>NIST CSF</strong>2.0</span>
    </div>
    <div class="panel accent">
      <p><strong>The CIO question:</strong> "When my auditor pulls finding 47 at random and looks up the cited NIST control, will the control text actually say what we claim it says?"</p>
      <p>That question shaped the entire check corpus. Mappings are reviewed against the framework's published control language — not topical adjacency, not template reuse.</p>
    </div>
  </div>
</section>

<section class="section" id="checks">
  <div class="container">
    <div class="section-eyebrow">// checks</div>
    <h2 class="section-title">500+ checks across security, performance, configuration, and recovery.</h2>
    <p class="section-lede">Drawn from authoritative sources, validated end-to-end on SQL Server 2017 and 2022.</p>
    <div class="stat-grid">
      <div class="stat-tile">
        <div class="num">70+</div>
        <div class="label">Security &amp; vulnerability</div>
        <div class="detail">Authentication, authorisation, encryption, surface area, weak passwords, auditing, data protection</div>
      </div>
      <div class="stat-tile">
        <div class="num">100+</div>
        <div class="label">Performance</div>
        <div class="detail">Query optimiser, plan cache, memory pressure, TempDB, statistics, index health, wait stats</div>
      </div>
      <div class="stat-tile">
        <div class="num">200+</div>
        <div class="label">Configuration</div>
        <div class="detail">Instance config, trace flags, database settings, NUMA, SQL Agent, service accounts</div>
      </div>
      <div class="stat-tile">
        <div class="num">60+</div>
        <div class="label">HA / Backup / Recovery</div>
        <div class="detail">Availability Groups, backup strategy, recovery model, backup verification, immutable backups</div>
      </div>
    </div>
    <h3 style="margin-top:2rem;">Check sources</h3>
    <ul class="source-list">
      <li><strong><a href="https://github.com/BrentOzarULTD/SQL-Server-First-Responder-Kit">Brent Ozar / sp_Blitz</a></strong> <span class="count">- 151 checks</span> - community-validated checks from the SQL Server First Responder Kit</li>
      <li><strong>Microsoft SQL Assessment API</strong> <span class="count">- 147 checks</span> - the official Microsoft recommended ruleset for SQL Server</li>
      <li><strong><a href="https://github.com/microsoft/tigertoolbox/tree/master/BPCheck">Microsoft Tiger Toolbox / BPCheck</a></strong> <span class="count">- 58 checks</span> - best-practice checks from the BPCheck script</li>
      <li><strong>CIS Benchmark for SQL Server</strong> <span class="count">- 5 checks</span> - Center for Internet Security hardening rules</li>
      <li><strong>SQLWATCH</strong> <span class="count">- 1 check</span> - from the open-source SQLWATCH project</li>
      <li><strong>SQLTriage's own rules</strong> <span class="count">- 161 checks</span> - written or adapted in this project; each check names its origin</li>
    </ul>
    <p class="muted" style="margin-top:1rem;">Checks are evaluated read-only against live DMVs — nothing is written to your SQL Server.</p>
  </div>
</section>

<section class="section" id="how-it-compares">
  <div class="container">
    <div class="section-eyebrow">// how it compares</div>
    <h2 class="section-title">SQLTriage vs the audit-first alternatives.</h2>
    <p class="section-lede">
      Most "SQL Server audit" tools fall into one of three buckets: Microsoft's own VA (narrow security
      scope), open community scripts (no framework mapping, no UI), or commercial monitoring suites
      (audit isn't the focus). SQLTriage is the productised open option in the audit-first lane.
    </p>
    <div class="compare-wrap">
      <table class="compare-table">
        <thead>
          <tr>
            <th></th>
            <th class="col-self">SQLTriage</th>
            <th>Microsoft SQL VA</th>
            <th>sp_Blitz</th>
            <th>SQLWATCH</th>
            <th>Redgate / SentryOne</th>
          </tr>
        </thead>
        <tbody>
          <tr>
            <td>Cost</td>
            <td class="col-self yes">Free</td>
            <td class="yes">Free (with SSMS)</td>
            <td class="yes">Free</td>
            <td class="yes">Free</td>
            <td class="no">$$$/server</td>
          </tr>
          <tr>
            <td>Audit checks</td>
            <td class="col-self yes">500+</td>
            <td class="partial">87 (measured 2026-09)</td>
            <td class="partial">331 (measured 2026-09)</td>
            <td class="no">Monitoring-only</td>
            <td class="partial">Varies</td>
          </tr>
          <tr>
            <td>Framework mapping</td>
            <td class="col-self yes">30 frameworks</td>
            <td class="no">None</td>
            <td class="no">None</td>
            <td class="no">None</td>
            <td class="no">Limited</td>
          </tr>
          <tr>
            <td>Named source on most checks</td>
            <td class="col-self yes">Yes</td>
            <td class="no">No</td>
            <td class="partial">Inline only</td>
            <td class="no">No</td>
            <td class="no">No</td>
          </tr>
          <tr>
            <td>Boardroom PDF output</td>
            <td class="col-self yes">Yes</td>
            <td class="partial">SSMS export</td>
            <td class="no">Result grid only</td>
            <td class="no">Dashboards</td>
            <td class="partial">Yes</td>
          </tr>
          <tr>
            <td>Maturity roadmap</td>
            <td class="col-self yes">5-level model</td>
            <td class="no">None</td>
            <td class="no">None</td>
            <td class="no">None</td>
            <td class="no">None</td>
          </tr>
          <tr>
            <td>Live monitoring (companion)</td>
            <td class="col-self yes">Yes</td>
            <td class="no">No</td>
            <td class="no">No</td>
            <td class="yes">Primary use</td>
            <td class="yes">Primary use</td>
          </tr>
          <tr>
            <td>Agent on SQL Server</td>
            <td class="col-self yes">No agent</td>
            <td class="yes">No agent</td>
            <td class="yes">Stored proc</td>
            <td class="partial">SQL Agent jobs</td>
            <td class="no">Agent required</td>
          </tr>
          <tr>
            <td>UI</td>
            <td class="col-self yes">Blazor desktop + service</td>
            <td class="partial">SSMS only</td>
            <td class="no">SSMS results grid</td>
            <td class="yes">Power BI</td>
            <td class="yes">Web</td>
          </tr>
        </tbody>
      </table>
    </div>
  </div>
</section>

<section class="section" id="screenshots">
  <div class="container">
    <div class="section-eyebrow">// in the app</div>
    <h2 class="section-title">Audit results, Live Timeline, slow queries, Compliance Map.</h2>
    <p class="section-lede">The audit surface comes first. Monitoring views live one click deeper. Views marked (Full) are in the paid edition only. Captured in the v1.0 default Daylight light theme (Live Timeline and slow-query recording below show an earlier dark-theme capture).</p>
    <div class="screenshot" style="margin: 1.5rem 0;">
      <img src="sql-server-dba-monitoring-demo.gif" alt="Animated SQLTriage v1.0 product tour in Daylight theme: CIO Dashboard, Audit Assessment, NIST 800-53 Ring Map, Code Hotspots, Disk I/O, Query Execution Plan, Live Wait Stats, and Navigation Map">
      <div class="caption"><strong>Product tour (Daylight theme)</strong>Walkthrough across CIO Dashboard, Audit Assessment, NIST 800-53 Ring Map, Code Hotspots, Disk I/O, Query Execution Plan, Live Wait Stats, and the Navigation Map</div>
    </div>
    <div class="screenshot-grid">
      <div class="screenshot">
        <img src="screenshots/v100/audit-assessment.webp" alt="Audit Assessment across 3 lab instances: 1,752 checks total (584 checks per server), 935 passed, 149 findings, 0 errors, 97 skipped, 134 warning, 437 info">
        <div class="caption"><strong>Audit Assessment</strong>584 checks per server (1,752 total across 3 lab instances: 935 passed, 149 findings, 0 errors), each with its check ID, category and severity</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/cio-dashboard.webp" alt="CIO Dashboard in Daylight theme: Estate Executive Health 73 (Healthy), 32 critical findings, FAACT 0.54, Governance Maturity 70 Gold across 1,087 of 1,752 checks scored">
        <div class="caption"><strong>CIO Dashboard</strong>Estate Executive Health 73 (Healthy), 32 critical findings, and Governance Maturity 70 Gold across 1,087 of 1,752 scored checks</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/compliance-ring-map.webp" alt="Compliance Ring Map for NIST 800-53 showing hub checks linked to controls and lab instances with traced evidence">
        <div class="caption"><strong>Compliance Ring Map</strong>NIST 800-53 ring view linking hub checks to controls and instances, with traced evidence paths</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/disk-io.webp" alt="Disk IO drive-lane view on C:\ showing 1.5 TB used of 1.8 TB across 49 files sized by file size, coloured by database, striped logs and dashed tempdb files">
        <div class="caption"><strong>Disk I/O</strong>C:\ drive lane (1.5 TB used of 1.8 TB, 49 files) grouped by database, striped log files, and dashed tempdb outlines</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/query-plan-viewer.webp" alt="Graphical Query Execution Plan viewer showing multi-statement tabs, implicit convert warnings, ARITHABORT OFF alert, Hash Match and Nested Loops operator costs">
        <div class="caption"><strong>Query Plan Viewer</strong>Graphical execution plan with statement tabs, implicit convert warnings, and per-operator cost breakdown</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/code-hotspots-cumulative.webp" alt="Code Hotspots cumulative treemap showing 173 executions, 1.8 s CPU, and 130,435 logical reads across 18 databases">
        <div class="caption"><strong>Code Hotspots</strong>Cumulative CPU treemap across 18 databases (173 executions, 1.8 s CPU, 130,435 reads, monitoring queries left out)</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/query-drilldown.webp" alt="Query drill-down listing the top 25 statements by CPU with executions, duration, logical reads, missing indexes and plan warnings">
        <div class="caption"><strong>Query drill-down</strong>Top 25 statements by CPU, joined with missing indexes, plan warnings, and blocking/deadlock participation</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/agent-job-timeline.webp" alt="Agent Job Timeline (Last 24 Hours) listing SQL Agent job runs and overlap metrics across 3 instances">
        <div class="caption"><strong>Agent Job Timeline</strong>SQL Agent job runs over the last 24 hours across 3 instances, showing overlap windows beside server load</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/full-audit.webp" alt="Full Diagnostics showing diagnostic script cards including sp_ineachdb, sp_Blitz, and sp_PerfCheck">
        <div class="caption"><strong>Full Diagnostics</strong>Diagnostic script runner with sp_ineachdb, sp_Blitz, and sp_PerfCheck cards and CSV export</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/servers.webp" alt="Server Management showing 3 connected lab instances (SQL 2022, SQL 2017, SQL 2025) with update currency as of 2026-12-13">
        <div class="caption"><strong>Multi-Server</strong>3 connected instances (SQL 2022, SQL 2017, SQL 2025) with cumulative update currency. The free edition has no instance limit.</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/live-sessions.webp" alt="Live Sessions bubble chart displaying 23 active sessions scaled by CPU time">
        <div class="caption"><strong>Live Sessions <span style="color:var(--text-muted);font-weight:400;">(Full)</span></strong>23 sessions displayed by CPU time, with quick filters for sleeping, blocked, and low I/O sessions</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/wait-stats.webp" alt="Live Wait Stats with What the waits mean verdict table, cited thresholds from Brent Ozar and Erik Darling, and top wait types bar chart">
        <div class="caption"><strong>Live Wait Stats <span style="color:var(--text-muted);font-weight:400;">(Full)</span></strong>Verdict table ("What the waits mean") with cited thresholds and top wait types by total wait time</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/alerting.webp" alt="Alerts view showing 42 active alerts across 3 lab instances with severity badges, values, hits, and acknowledge actions">
        <div class="caption"><strong>Alerting <span style="color:var(--text-muted);font-weight:400;">(Full)</span></strong>42 active alerts across 3 instances with severity badges, first/last seen timestamps, and acknowledge actions</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v100/guide-navigation.webp" alt="SQLTriage Guide and Navigation Map showing 584 audit checks across 30 frameworks and quick-launch surface cards">
        <div class="caption"><strong>Navigation Map</strong>584 audit checks across 30 frameworks, organised into the 5-group left menu</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v0996/live-timeline.webp" alt="Live Timeline: working sessions stacked by what they wait on, with SQL Server CPU against the whole machine">
        <div class="caption"><strong>Live Timeline <span style="color:var(--text-muted);font-weight:400;">(dark theme, Dec 4)</span></strong>Working sessions by what they wait on, and SQL Server CPU against the whole machine</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v0996/live-timeline-blocking.webp" alt="Working sessions: session 53 holds a lock, 107 waits on 53, 108 waits on 107">
        <div class="caption"><strong>Blocking chain <span style="color:var(--text-muted);font-weight:400;">(dark theme, Dec 4)</span></strong>Who blocks whom, the wait, and how long it has lasted</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/v0996/slow-query-recording.webp" alt="Slow-query recording: calls over 500 ms grouped by statement, with the parameter values each run used">
        <div class="caption"><strong>Slow-query recording <span style="color:var(--text-muted);font-weight:400;">(Full, dark theme, Dec 4)</span></strong>Every call over your threshold, grouped by statement, with its parameter values. Needs No-Pants mode, a paid-edition setting.</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/13-maturity-roadmap.jpg" alt="Maturity Roadmap - 5-level DBA maturity framework across all servers">
        <div class="caption"><strong>Maturity Roadmap</strong>5-level DBA maturity framework, per-server progress tracking (earlier capture)</div>
      </div>
      <div class="screenshot">
        <img src="screenshots/10-microsoft-sql-vulnerability-assessment.jpg" alt="Vulnerability Assessment - 500+ checks, most with framework mapping">
        <div class="caption"><strong>Vulnerability Assessment</strong>500+ checks with severity ratings and remediation guidance (earlier capture)</div>
      </div>
    </div>
  </div>
</section>

<section class="section" id="quickstart">
  <div class="container">
    <div class="section-eyebrow">// quickstart</div>
    <h2 class="section-title">From download to first audit in under 90 seconds.</h2>
    <ol class="qs">
      <li>Get SQLTriage from <a href="https://www.sqldba.org/get-sqltriage/">sqldba.org</a>: enter your email address and you get a one-time download link. Single self-contained executable — .NET runtime and WebView2 are bundled.</li>
      <li>Run <code>SQLTriage.exe</code>. Onboarding wizard prompts you to add your first server.</li>
      <li>Add an SQL Server instance — Windows Auth, SQL Auth, or Azure AD. Connection is read-only by default.</li>
      <li>Hit <strong>Run Quick Check</strong> — ~30 seconds across the 40 highest-priority audit controls.</li>
      <li>Review findings on the CIO Dashboard. Export the boardroom PDF when ready.</li>
    </ol>
    <p class="muted">For 24/7 estate-wide audit history, install in Windows Service mode and access dashboards from any browser via Kestrel HTTPS.</p>
  </div>
</section>

<section class="section" id="who-its-for">
  <div class="container">
    <div class="section-eyebrow">// who it's for</div>
    <h2 class="section-title">Built for the people who sign the audit report.</h2>
    <div class="feature-grid">
      <div class="card">
        <h3>Senior DBAs / DBA leads</h3>
        <p>Replace 200+ ad-hoc scripts with a single audit. Framework-mapped output you can hand to InfoSec without reformatting.</p>
      </div>
      <div class="card">
        <h3>Database consultants</h3>
        <p>Standardise audit deliverables across clients. Reproducible methodology, a named source for every check, white-label PDF output.</p>
      </div>
      <div class="card">
        <h3>InfoSec &amp; compliance teams</h3>
        <p>Get SQL Server findings in a format that maps cleanly onto your existing GRC tooling. NIST controls in, NIST controls out.</p>
      </div>
      <div class="card">
        <h3>CIOs &amp; technology leaders</h3>
        <p>"How mature is our SQL estate?" answered in a 30-page PDF that survives an auditor's spot-check. Board-ready, not toolkit-shaped.</p>
      </div>
    </div>
  </div>
</section>

<section class="section">
  <div class="container">
    <div class="section-eyebrow">// faq</div>
    <h2 class="section-title">Common questions.</h2>
    <div class="panel">
      <h3>Does SQLTriage write to my SQL Server?</h3>
      <p>Not when it runs its health checks. Every check is read-only against DMVs — no agent, no schema change, no extended event session. Connect, scan, leave.</p>
      <p>Separately, SQLTriage ships opt-in configuration and remediation pages that <em>do</em> write, and they say so: Server Configuration &amp; Hardening runs <code>sp_configure</code>/<code>RECONFIGURE</code>, registry writes and msdb Agent objects; the XEvents page and slow-query recording create and drop event sessions; Remediation applies an approved change; DBA Tools runs the dbatools and PowerShell commands you type. Full Diagnostics installs helper procedures and result tables in master, lists them before it runs, and can remove the procedures and result tables that run created. None of these runs as part of an assessment, on a schedule, or on connect — an operator has to open the page and confirm. SQLTriage starts read-only, so each waits until you turn Read-only off. In the free Community edition only Full Diagnostics and DBA Tools write.</p>
    </div>
    <div class="panel">
      <h3>How is this different from Microsoft SQL Vulnerability Assessment?</h3>
      <p>Microsoft VA has 87 active rules (measured 2026-09), with no framework mapping, no remediation evidence trail and no maturity model. SQLTriage covers 500+ checks. Most name where their rule comes from, and most map to NIST/CIS/ISO/SOC 2/PCI/HIPAA/FedRAMP controls. The boardroom PDF is the output.</p>
    </div>
    <div class="panel">
      <h3>Is the framework mapping defensible to an auditor?</h3>
      <p>Each control mapping cites the clause from the published framework and says how close it is: a direct match, or related. A direct match is evidence your auditor can cite. A related mapping helps you find the control, and is not evidence on its own.</p>
    </div>
    <div class="panel">
      <h3>Does it really run as a Windows Service?</h3>
      <p>Yes. Headless service mode exposes dashboards via Kestrel HTTPS for remote browser access — useful for 24/7 monitoring of multi-server estates. Or run it as a desktop app for one-off audits.</p>
    </div>
    <div class="panel">
      <h3>Azure SQL?</h3>
      <p>Azure SQL Managed Instance is fully supported. Azure SQL Database (PaaS) has partial support — checks that require server-level DMV access are skipped automatically with a friendly notice.</p>
    </div>
    <div class="panel">
      <h3>License?</h3>
      <p>GNU GPL v3. Free for commercial use, no per-server fees, no subscription, no feature tiers. Source on GitHub.</p>
    </div>
    <div class="panel">
      <h3>Why is my alert firing constantly? <span style="color:var(--text-muted);font-weight:400;">(Full)</span></h3>
      <p>Alerts use IQR-based dynamic baselines. If a metric is genuinely outside its historical 25–75 percentile range, the alert fires. To tune: open the alert's edit modal, increase <code>NextAlertDelayMinutes</code> to suppress repeated firings, or enable Dry-Run mode (Settings → Alerts) to see what <em>would</em> fire without actually firing.</p>
    </div>
    <div class="panel">
      <h3>Do I need SQLWATCH?</h3>
      <p>No. Most pages work without it. Only the long-term historical dashboards (capacity trends, week-over-week comparisons) benefit from SQLWATCH. Live diagnostics, alerts, and the query plan viewer all work without it.</p>
    </div>
    <div class="panel">
      <h3>How do I move my saved server credentials to another machine?</h3>
      <p>Settings → Server Credentials → Export. This produces an <code>.lmcreds</code> file protected with a passphrase you choose. On the target machine, Settings → Server Credentials → Import, supply the file and passphrase.</p>
    </div>
    <div class="panel">
      <h3>Where are the logs?</h3>
      <p><code>logs/app-YYYYMMDD.log</code> next to the exe. Older logs are auto-rotated (kept 14 days). Set "Debug logging" in Settings to capture verbose output.</p>
    </div>
    <div class="panel">
      <h3>Have more questions?</h3>
      <p><a href="https://github.com/SQLAdrian/SQLTriage/discussions">Ask on GitHub Discussions</a> · <a href="https://github.com/SQLAdrian/SQLTriage/blob/main/QUICKSTART.md#frequently-asked-questions">Full FAQ in QUICKSTART.md</a> · <a href="https://github.com/SQLAdrian/SQLTriage/issues/new?template=bug_report.md">Report a bug</a></p>
    </div>
  </div>
</section>

<section class="section">
  <div class="container">
    <div class="panel accent" style="text-align:center;padding:2.5rem 1.5rem;">
      <h2 style="margin-bottom:0.85rem;">Ready to audit your SQL Server estate?</h2>
      <p class="muted" style="margin-bottom:1.5rem;font-size:var(--step-1);">Single download. No agent. No licensing. Your auditor will have nothing to argue with.</p>
      <div class="cta-row" style="justify-content:center;">
        <a class="btn btn-primary" href="https://www.sqldba.org/get-sqltriage/">Get SQLTriage for Windows</a>
        <a class="btn btn-ghost" href="https://github.com/SQLAdrian/SQLTriage">Source on GitHub</a>
      </div>
    </div>
  </div>
</section>
