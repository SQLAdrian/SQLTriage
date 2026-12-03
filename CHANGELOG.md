<!-- In the name of God, the Merciful, the Compassionate -->
<!-- Bismillah ar-Rahman ar-Raheem -->

# Changelog

All notable changes to SQLTriage are documented here.

Format follows [Keep a Changelog](https://keepachangelog.com/en/1.0.0/).
Versioning follows [Semantic Versioning](https://semver.org/).

> **Known gaps in this file** (recorded 2026-07-19 rather than papered over — the correct
> values were not written down at the time and are not being guessed at now):
>
> - **`0.85.2` appears twice**, dated 2026-04-14 and 2026-04-09. They are two different
>   releases five days apart; the earlier one's real version number was never recorded.
>   Treat the 2026-04-09 block as "the release before 0.85.2".
> - **`1.0.0` — 2026-02-24 is a stray heading.** It sits between `0.9.0` (2025-12-01) and
>   `0.78.6` (2026-03-13), so its position is chronologically right but its number is not:
>   development continued in the 0.7x–0.9x range after it. The shipping version has never
>   been 1.0.0.
> - **No entries between `0.85.2` (2026-04-14) and `0.99.1`.** Everything from 0.86
>   through 0.99.0 shipped without a changelog entry. `Config/version.json` is the
>   authoritative record of the current version.

---

## [Unreleased]

## [0.99.6] - next client kit

- This section is the What's new list of the next client kit. It covers every change a client can see since kit 4997 (0.99.5, build 4997). Some of these changes also shipped in 0.99.5 builds 5153 and 5254, and the [0.99.5] section below names some of them too.
- **The free Community edition has no instance limit.** It audits, runs Full Diagnostics and shows results for every server you add.
- **The Community edition prints a findings PDF.** The PDF lists the failed checks.
- **A Community build ignores a Full licence file.** Full features come with the paid edition.
- **The Community build does not download updates itself.** When a new version is out, it links to the download form at sqldba.org.
- **Full Diagnostics clean-up now removes the result tables it created.** When the clean-up box is ticked, the run removes the result tables it created as well as its procedures. A table that was there before the run stays, and the run names the tables it kept. You can change the box for each run.
- **Full Diagnostics checks that each procedure it installs is the copy this build shipped.** When installing the shipped copy fails and the server keeps a different copy, SQLTriage drops that copy once and sends the shipped one again. If that also fails, the run is refused. A drop of this kind loses any permission granted on the procedure, and SQLTriage tells you which procedure, on which server. Results from a changed procedure are never reused. Both summary CSVs carry these notices in a new column, AutomaticDropNotices.
- **New, off by default: Reinstall the diagnostic procedures and ignore earlier results.** The setting is on the Settings page. When it is on, the reinstall box in the confirm step starts ticked. A ticked run drops and re-creates the procedures its scripts install, and runs every script fresh. Any permission granted on those procedures is lost. You can change the box for each run.
- **Full Diagnostics says when sp_triage skipped steps.** When sp_triage could not run some of its steps, the script card and the Execution Summary show how many. Both summary CSVs carry the count in a new column, StepsCouldNotRun. Before, those rows came last in the output and the page never showed them.
- **Audit checks use your Query Timeout setting.** Each Audit Assessment check now stops at the Query Timeout: 60 seconds by default, and never less than 30. Before, each check stopped at a fixed 30 seconds. The Settings page shows the Query Timeout. A check that runs out of time now says it timed out, instead of reading as a server SQLTriage could not reach.
- **A refused check names the state permission the server named.** When the server's error names VIEW SERVER STATE, VIEW SERVER PERFORMANCE STATE, VIEW DATABASE STATE or VIEW DATABASE PERFORMANCE STATE, the message names that permission. Any other refusal gets a general permission message.
- **A login without VIEW SERVER STATE no longer makes a server look quiet.** Without that permission, SQL Server shows a login only its own session. The Environment page now shows such a server's client count as not measured, instead of zero or one. Test Connection says when the login cannot see other sessions. For a login that can read performance state and cannot see other sessions, it names the three alerts that will read Unknown.
- **More pages say "Cannot see" instead of a clean result they did not check.** The Alerting configuration and Extended Events pages, and the View sessions button on the Alerts page, no longer say no sessions exist when the login cannot see the session list. Pages that print a clean sentence, such as no anomalies or all passed, print it only when the read behind it ran. A change plan lists the rows it could not read under Not covered.
- **Vulnerability Assessment now counts a Low result as a finding.** A rule that fired at Information is listed and not scored. A run with no real pass shows no pass rate. Your pass rate may fall even though nothing changed on the server.
- **Missing-index suggestions offer a statement only from real names.** On the Vulnerability Assessment page, a suggestion offers a CREATE INDEX statement only when the server returned its database, schema, table and full column list. Otherwise the finding stays and no statement is offered. In the remediation script, every line of text from the server is a comment, and the missing-index statements sit in their own section, commented out.
- **Dashboards on a busy server load faster.** Two Query Store panels that timed out at 30 seconds under load now load in under 2 seconds on our test server. Sixteen SQLWATCH chart panels were rewritten so their cost stays steady. One took 132 seconds on SQL Server 2017 and now takes 0.2 seconds. The Query Store last-24-hours filter now compares in UTC, so it is no longer short by your time zone's offset. Under heavy load the regressed queries panel can still time out.
- **sp_triage runs as a login that is not sysadmin.** Such a run sends no error and returns its report. Each step the login may not run shows in the Could not run section, and no finding comes from a read it skipped. On Azure SQL Managed Instance, Azure SQL Database, Amazon RDS or SQL Server on Linux, the report's first row says that platform is not tested and results may be partial.
- **sp_triage reads the security checklist's results, and the checklist hides the passwords it finds.** Before, sp_triage looked for a table name the checklist does not create. The checklist's weak-password check no longer shows the password it found, in its results or the CSV.
- **sp_triage caps large error logs, fixes error 4104 and can report its installed version.** By default sp_triage skips an archived SQL Server error log or an Agent log over 50 MB, and reads only the last 7 days of a current error log over that size. Each file left out gets a row. Set @ErrorLogMaxMB to change the limit, or to NULL to read every log. The index usage step no longer fails with error 4104 in a database with a case-sensitive collation. Run sp_triage with @VersionCheckMode = 1 to read the installed version without a run.
- **sp_triage can hide names in its output.** Run it with @Anonymise = 1 when you share its output. The database, server, domain, login and file names and the IP addresses it can read show as tokens such as DB_01 and SERVER_01, in result rows and in messages. In messages, a SQL error shows its error number only. A Could not run row keeps SQL's error text, with the names above hidden. Object names, Agent job names and query text are not hidden. A database, login or file name under 4 characters, or made only of digits, is hidden only inside square brackets or quotes. A domain or server name under 4 characters, and an IP address, is hidden only where a space, an ASCII punctuation mark or the edge of the text stands on each side of it. An IP address right before or right after a full stop is not hidden. A short instance name right after -s in a service start parameter is not hidden. A name that is exactly a built-in SQL Server or Windows word (such as sa, dbo, guest, public, system, administrator, users, everyone, localhost) is not hidden. An anonymised run writes nothing to the export table. If the hiding step fails, the run shows no rows, or one row that says so.
- **The dba quick view lists a failed job by when its run ended.** A long run that started before the 24-hour window is no longer missed. The Failed Job Summary shows each job's first and last failure in time order.
- **Server Configuration has an Alert contact text field, blank by default.** The text you enter goes into the alerts the page creates, the deadlock alert included. Left blank, a new alert carries no contact text, and an existing deadlock alert gets the text Deadlock triggered. An existing alert that still carries the old built-in contact text is reported as a MANUAL row for you to review. A FAILED job row says deleted only when the delete ran.
- **Actions on a connection with several servers go to the server you picked.** On the Remediation page, such a connection acts on the instance you selected, never silently on the first one. Changing the instance drops every preview and confirmation made for the old one. The Export Pack now covers every server of the selected connection.
- **SQLTriage notices a removed audit log and a lost history key.** Deleting or re-creating the audit-log folder now makes the audit chain read BROKEN until an operator accepts the removal, with the reset step it names. When the key to the history store is missing or does not open it, SQLTriage replaces nothing and freezes no new baseline. It tells you to restore the key and restart SQLTriage.
- **Servers shows how many updates each instance is behind.** For each instance, the Servers page counts the updates it is missing on its own cumulative update branch. Click the count to see them. An instance on the GDR branch is told when a CU branch exists. The list is Microsoft's published SQL Server build list, so SQLTriage names no CVE and no severity that Microsoft does not give. Patch currency stays free.
- **The Audit Assessment no longer skips a database silently.** Auto-closed and standby databases are now assessed. An offline, suspect or other unreadable database gets one row that names it and says why it was not assessed.
- **Scheduler Health shows only what it has seen.** Each row's badge shows the state SQLTriage last read. A task it has never seen run no longer shows as running. A configured interval is labelled as configured, and a table with nothing recorded says so.
- **A Free window beside a Full service says so.** When the SQLTriage service on this PC runs the Full audit, a Free window shows a badge, a header pill and a line on the activation card. They say the window shows results for one SQL instance, and that audits started here use your own Free licence. Nothing changes what the window may do.
- **Certificate trust stays with the server you trusted.** Servers found by Dig deeper start untrusted: they no longer copy the first server's trust of its certificate. When you edit a connection and add a server it did not list before, its saved trust is cleared, so you tick it again for the hosts you trust.
- **Clear Results and Learn baseline need the operator role.** On Quick Check, Clear Results is disabled for a user without the operator role. On Performance Trends, Learn baseline and Learn all are disabled for such a user too. Before, these buttons ran for any user.
- **The update script uses the release zip you copy beside it.** Copy the release zip and its `.sha256` file into the folder SQLTriage is installed in, then run `Update-SQLTriage.ps1` there with no options. It updates from that zip and asks for no token. A zip that is not newer than the install, such as the one left from the last update, is skipped; if only such zips are there, it says the install is already at that build and changes nothing. If two newer zips are there, it stops and asks you to name one with `-ZipPath`. With `-Tag` it still downloads. The first time, also copy the `Update-SQLTriage.ps1` that comes with the release over the one in that folder: an older copy does not look for the zip. The update's backup also holds any zip in the install folder, so delete old zips when you no longer need them.
- **Smaller fixes.** A pop-up from your own click now shows only in your browser, and muting one browser no longer silences the others. Export and import of server connections keep an Entra MFA server as Entra MFA. Servers you add from Dig deeper keep their multi-subnet failover setting. The Export Pack scrubber also hides names that sit inside a longer object name. The NOC Alert Status Board and the Current Snapshot dashboard no longer name a refresh period they do not keep. An integer setting in appsettings.json that is not a number now falls back to its default, and SQLTriage warns once naming the setting. A failed script batch on Best Practice or Scheduled Tasks reports its error once, not wrapped twice. Saving a settings file retries for a moment when a virus scanner or indexer holds it. The What's new window opens once for each new list, with earlier versions folded below it.

## [0.99.5] - 2026-10-27

- This section covers every change since 0.99.4 (build 4616). The 0.99.4 section below still applies to anyone coming from 0.99.3 or earlier.
- **Full Audit now says when sp_triage skipped steps.** When sp_triage could not run some of its steps, /fullaudit shows "N step(s) could not run" on the script card and in the Execution Summary, and both summary CSV files carry a `StepsCouldNotRun` column. Before, those rows came last in the output and the page never showed them. The Execution Summary no longer says "Exported to CSV" for a run that exported nothing.
- **A login without VIEW SERVER STATE no longer makes a server look quiet.** Without that permission, SQL Server shows a login only its own session. The Environment page now shows such a server's client count as not measured (`?h`) instead of a count of zero or one. Test Connection now says when a login can read performance state and cannot see other sessions. It names the three alerts that will read Unknown. The failed-login event-session alert reads Unknown and names VIEW SERVER STATE, instead of giving a reading it could not make.
- **More pages say "Cannot see" instead of a clean result they did not check.** The Alerting configuration and Extended Events pages, and the View sessions button on the Alerts page, no longer say no sessions exist when the login cannot see the session list. The CIO power card, Performance Trends' anomaly check, the roadmap headline and the server configuration comparison print their clean sentence only when the read behind it ran. Otherwise they say what could not be seen and that this is not a clean result. The CIO heatmap and the CIO PDF show a dash, not a green zero, when no check was scored. The DBA handoff no longer says "No failed checks" when there are no cached findings. The Agent job timeline no longer shows a "No Agent Jobs Found" heading over its answer. The hardening script now reports a database whose file growth settings or columnstore indexes it could not read, instead of skipping it silently.
- **Paid kits are signed by SQLDBA.ORG.** SQLTriage.exe and every PowerShell script in this release carry a code signature, so a server that runs only signed scripts accepts them. Licence files are signed too, so this version needs the new licence file that comes with it.
- **New: change plans.** On the Report Bundles page, the Change plan card turns a server's latest audit into a staged plan, as a PDF and a .sql script. Each change lists its pre-checks, its rollback and how to verify it. SQLTriage runs nothing on the server. After you apply a plan, Mark applied and the Before/after report compare the server before and after.
- **SQLTriage asks your servers less often.** Dashboards refresh every 5 minutes by default instead of every 15 seconds. If you kept the old default, it moves once to 5 minutes; any other choice you saved is kept. Alerts that read the same system views on one server at the same time now share one round trip.
- **Query drill-down shows each query's CPU trend from Query Store.** Each row has a small trend line. Open a query to see a trend chart and an interval table with plan changes marked. A database whose Query Store is off or unreadable says so, with the reason.
- **A check that could not look now says so.** A check that was refused, read nothing, or read only part of its scope shows what it could not see, instead of a pass. A SQL Assessment rule that Microsoft's engine could not evaluate reads not run, never Passed. A server that answered stays online when one of its health readings was refused.
- **Exports and reports name the objects at fault.** Under each finding, the export pack, the command-line audit's CSV and JSON, and the technical report documents now carry the objects it names, its fix and its sources.
- **The backup alerts measure the newest backup.** Before, they measured the oldest backup record, so a database backed up every day could still look overdue. A fired backup alert now names its databases, with never for one that has no backup.
- **People on other computers see plain error messages.** When something fails for someone using SQLTriage from another machine, they see a plain sentence and a reference number, never the raw error. The full text is in the SQLTriage log under that reference.
- **The SQLTriage service runs the Code Hotspots capture.** Its Delta view now fills in while the service runs, and the desktop window of the same install leaves the capture to the service. The capture's cache file keeps the newest two snapshots per server and gives space back.
- **Saved server passwords stay saved, and encrypted.** Editing a saved server no longer clears its SQL password. A password saved in plain text by an older install, or typed during onboarding, is stored encrypted.
- **sp_triage: query sections keep their rows when a database is offline, and its fix scripts work for any object name.** On a server where a database is offline or in single-user mode, a cached plan from another database that names it no longer empties the Top Queries, Workload details I/O and stored procedure workload sections. Plans that can still be read stay in those sections; a plan that cannot be read is left out, and the "could not run" row names its database. The fix scripts for heaps, untrusted constraints and foreign keys, compression and stale statistics now bracket every name, so they run for a table or index whose name holds a closing bracket, a quote or a percent sign. For other names the scripts are unchanged, except that suggested missing-index names are now bracketed. The missing-index summary (section 18) shows the full table and column lists instead of the first 40 characters, and the error-log summary is no longer cut at 500 characters. Index usage (sections 36 and 37) is now read in every checked database, each with only its own indexes; before, it read one database and mixed in rows from the others. A table export into an older output table now adds the columns it is missing. Progress messages print names that contain a percent sign correctly.
- **sp_triage now makes eleven core checks on its own.** A run without the app now reports databases that are not online, the last good CHECKDB, PAGE_VERIFY, AUTO_CLOSE, AUTO_SHRINK, Query Store left off, global trace flags, certificate private-key backups for TDE and for backup encryption, recent memory dumps and linked servers. Each one writes a summary row that starts PASS, FAIL, WARN, INFO or SKIP with a count, so "checked and clean" can be told apart from "not checked". Each row names the matching SQLTriage check and the public sp_Blitz CheckID. The steps create nothing on the server and change no setting.
- **sp_triage: five fixes for unusual database names, older servers and busy servers.** A database whose name contains a quote or a closing bracket is now read by the per-database sections; before, they skipped it with an error. On SQL Server 2017 builds that lack the `total_spills` column (seen on 2017 RTM), the query-statistics capture no longer fails with error 207 and leaves every section built on it empty: each optional column is now read only when the server has it. A SCREEN run no longer deletes old rows from the export table. The one clean-up runs only on TABLE runs, keeps rows newer than the smaller of `@CleanupTime` and `@ExportCleanupDays`, and works under any session language. A debug result set that reached the client on servers with more than 10 user databases now appears only with `@Debug = 1`. No step now waits on a lock for longer than 5 seconds: the step shows a `Could not run` row (error 1222) and the run goes on, while the export-table writes still wait as long as they need. It bounds lock waits only, not slow scans. The buffer-pool scan behind `@BufferScanMaxGB` is now read once, behind that one gate.
- **A compliance document no longer claims a full audit-log check when the check stopped part-way.** The compliance bundle (HTML and PDF) now says "Partial verification" and that the check did not cover the whole log, followed by the file it could not read, why, and how many entries it checked. Before, it said "full-chain verification of all N retained entries across every segment". When a worse finding turns the verdict BROKEN or INDETERMINATE, the sentence "This is not a tamper finding." is no longer printed beside it. The exported verification report gains a "Stopped early" row, a note that its counts cover only the entries read before the stop, and an UNREADABLE entry in its status legend.
- **A locked audit log no longer reads as tampering.** When the audit-trail check cannot read a log file, for example because another program has it open, it now reports UNREADABLE in amber: it says which file, why, and how many entries it checked before it stopped, and that this is not a tamper finding. Before, the same case reported BROKEN. The check now reads the log beside a program that is writing to it, and retries a locked file briefly. BROKEN still means an entry that was read failed its signature or its link. A check that stopped part-way does not send the portal a new audit-trail fingerprint (the entry count and the signature of the newest entry, which the portal keeps so it can spot entries later removed or rewritten), unless the check also found a break (BROKEN). The next full check is not postponed.
- **sp_triage runs no shell command unless you ask, and every step that fails now says so.** With default parameters sp_triage no longer calls `xp_cmdshell`, even on a server where it is already switched on; the SPN section reads `skipped: opt-in (@EnableXpCmdShell = 1 runs setspn)` instead of the false "No SPNs registered". With `@EnableXpCmdShell = 1`, the service account name is checked against an allow-list and quoted before `setspn` runs, and a failed `setspn` reports `could not read SPNs: ` followed by all of its output lines, joined with ` | `. A dead PowerShell block that never ran was removed. Separately, a step that hits an error no longer disappears quietly: the output carries one `Could not run` row per failed step (Severity `8`), naming the step, the SQL error number when there is one, and the message, on screen and in the export table. Two structural tests (`SpTriageHostCommandCensusTests`, `SpTriageSkipRowCensusTests`) keep both rules true for every future edit.
- **The Critical "Error Log Fatal Entry" alert no longer fires on lines that say "This is not fatal."** SQL Server's version cleaner writes such lines; on one test server every line containing "Fatal" in 101 error-log files was one of them. The alert still fires on severity 20 to 25 errors and on any other line containing "Fatal". On the Alerts page and in Check Validator, an error-log alert now also shows, read only, the SQL it actually runs.
- **Alerts check less often and remind you every 6 hours.** Each alert now belongs to one of four cadence tiers: urgent (every minute), performance (every 15 minutes), hourly, and hygiene (every 6 hours). Alerts that count events (error log entries, failed logins, file growth, Agent job failures and completions, deadlocks) run at their tier too. Each looks back over its own check period plus one minute, so an event that happens between two checks is still counted. Failed logins are now counted per 15 minutes against the same thresholds (a warning above 5, critical above 20), so a slow run of guesses fires sooner. Any deadlock still raises a warning, now at the next check (within 15 minutes, it was 5), and the Critical level (more than 5 deadlocks) now counts deadlocks over 15 minutes instead of 5. An Agent job is counted when it finishes, not when it starts, so a job that fails after running longer than the check period is no longer missed; the Agent Jobs dashboard's 24-hour counts and the job timeline read the same way. Where you edited a file-growth or Agent job alert's query or thresholds, that alert keeps its 5-minute check, because its query still looks back only 5 minutes. The index fragmentation scan still runs once a day. An open alert sends one notification when it opens, then a reminder every 6 hours while it stays open, instead of every 5 minutes. A reminder says how long the alert has been open. When a condition alert that notified a channel clears, that channel gets one resolved note. One-off events (error log entries, logon failures, autogrowth, job failures, deadlocks) send none. An acknowledged alert stops reminding. A rise from Warning to Critical is sent at once. PagerDuty and ServiceNow receive the opening only. An existing install moves to the new schedule on its next start; any frequency or reminder value you set yourself is kept, unless it equals a value SQLTriage once shipped. On the Alerts page the global setting is now "Reminder every (minutes)", up to 1,440, and each alert shows its tier beside its frequency.
- Scheduled SQL query tasks with "Send Email" ticked now send an email on every run that completes. Before this release they sent none.

## [0.99.4] - 2026-10-15

- This section covers every change since 0.99.3 (build 4551). The 0.99.3 section below still applies to anyone coming from 0.99.1.
- **Fired alerts name what they are about and say what to do next.** The deadlock alerts name the table or database, the sessions involved and the time of the last recorded deadlock. The blocking alerts name the head blocker's session and database, and how many sessions it blocks. The Virtual Log File Count alert names the databases with the most virtual log files. The messages never name a login or a client machine.
- **New page: Query drill-down, under Analysis in the menu.** It lists the 25 statements that cost a server the most since their plans were cached. Open one to see the missing indexes its own plan asked for and its plan warnings. The page also shows the tables it touches, and the blocking and deadlocks it took part in. Code Hotspots and Blocking Forensics link to it.
- **Alerts on a busy server read Unknown, not OK.** When a server does not answer an alert's query in time, SQLTriage tries once more with a longer wait, when the alert's schedule leaves room. If that also runs out, the alert reads Unknown until it measures again. SQLTriage pauses most alert checks on a server that stops answering. Instance Unreachable and Host Machine Unreachable keep running, so a dead server still raises them.
- **The three file-growth alerts now read SQL Server's default trace.** They count the file growths it recorded in the last five minutes. That read needs ALTER TRACE, and the recommended monitoring login now includes it. For an existing login, grant it ALTER TRACE to switch the three alerts on. Without it, they show Unknown, never "no growth". An alert whose query or thresholds you changed keeps your version.
- **The index fragmentation alert asks less of your servers.** It now checks one database at a time, and reads only indexes over 1,000 pages. On one of our test servers, one run fell from about 1.4 million reads to about 41,000. If the check runs for 40 seconds, it stops and the alert reads Unknown for that run.
- **New, off by default: Require HTTPS from other machines.** Pages with password fields now show a red warning when someone opens them from another machine over plain http. SQLTriage keeps its HTTPS certificate across restarts, so browsers warn about it once. The update notes say how to turn the setting on.
- **Two security changes.** A web page on another site can no longer open the live connection that SQLTriage's pages run on. SQLTriage now ships version 10.0.13 of Microsoft's Windows sign-in package. Security scanners flag 10.0.12 under advisory GHSA-vrrp-6v32-2p8g. That flaw needs the package's LDAP option, which SQLTriage never turns on.
- **The recommended monitoring login now includes ALTER TRACE.** The three file-growth alerts read SQL Server's default trace, and that read needs ALTER TRACE. Without it they read Unknown and say why. The setup page (docs/min-privilege-sql-login.md) and its script now grant it. Test Connection lists ALTER TRACE when the login lacks it, with what that turns off and what else the grant allows: it also lets the login create, start and stop its own traces, which can record query text. SQLTriage's checks and alerts never start or stop a trace. To switch the three alerts on for an existing login, grant it ALTER TRACE.

## [0.99.3] - 2026-10-13

- This section covers every change since 0.99.1 build 4038. Builds 4215 and 4285, sent to clients as 0.99.1, already carried some of the lines below. There is no 0.99.2.
- **SQLTriage no longer re-runs heavy alert queries every 15 seconds.** At start-up SQLTriage collects a baseline for some alerts. On a healthy server a few of those alerts never got the samples they wait for, so they re-ran their query every 15 seconds for as long as SQLTriage ran. The index fragmentation scan was one of them. The baseline step now stops after at most 12 tries for each alert on each server, within about five minutes of start-up. Alerts that run less often than every five minutes, such as the daily index fragmentation scan, are no longer part of it and run only on their own schedule.
- **Administrator rights in a browser on the server now need a Windows sign-in.** Opening SQLTriage in a browser on the same machine no longer makes you an administrator. On the sign-in page, choose "Sign in with Windows". Windows then confirms you are in the computer's Administrators group. Signing out ends that proof too. The desktop window is unchanged. Anyone signed in through a browser is signed out once by this update.
- **SQLTriage checks each SQL Server's certificate when it connects.** Servers you added before this update keep working and are listed once so you can review them. The command-line audit checks certificates too. For a server with a self-signed certificate, add --trust-server-certificate to the command.
- **Code Hotspots leaves monitoring queries out, and says so.** Statements whose text contains "sys.", which covers system views and SQLTriage's own monitoring, no longer count as your workload. A "Left out" line shows how many statements and how much CPU were removed. It also names the databases they came from.
- **Code Hotspots names every database or says why.** When the SQLTriage login cannot see a database's name, the row says so and still opens. Ad-hoc and prepared queries now count under the database they were sent from.
- **Full Diagnostics asks once, and Cancel stops it.** Before any Full Diagnostics script runs, one confirm step names what the scripts create and which settings they may change. Cancel now stops a running script.
- **You choose whether the Full Diagnostics procedures stay.** The health checks are read-only SELECTs and install nothing. Full Diagnostics installs helper procedures and result tables in master and lists them before it runs. A new setting, "Keep the Full Diagnostics procedures on the server after a run", is on by default. When it is off, the clean-up box in the confirm step starts ticked, and the run removes the procedures it created. Procedures that were there before the run stay, including ones an earlier run kept. The result tables always stay. You can change the box for each run.
- **Live Wait Stats says what the waits mean.** The top panel, now called "What the waits mean", gives a one-line verdict. Below it, a table shows each wait family with its threshold and source. The Live Wait Stats panels, the wait panels on the correlation and BPCheck dashboards, the Signal Wait Ratio alert, the health check's top wait and the benchmark now leave out the same idle background waits. A panel you edited keeps your version.
- **SQLTriage uses less memory.** The program file is no longer compressed, so Windows maps it from disk instead of unpacking a private copy into memory. On our test machine at idle, the desktop window dropped from about 580 MB to about 360 MB and the service from about 415 MB to about 200 MB. The program file on disk is larger, about 430 MB instead of about 170 MB.
- **Every wait-statistics view now leaves out the same idle waits.** The Live Wait Stats panels, the wait-stats panels on the correlation and BPCheck dashboards, the Signal Wait Ratio alert, the health check's top wait and the benchmark's signal-wait figure all use one list of 94 idle background waits. Before, each kept its own list, so a quiet server could show an idle wait such as PREEMPTIVE_XE_DISPATCHER or PVS_PREALLOCATE at the top. The BPCheck wait panel no longer hides every wait whose name starts with SLEEP_, so SLEEP_BPOOL_STEAL (a memory wait) shows again. The benchmark's signal-wait rating now reads low under 30%, moderate from 30% to 50%, and high from 50%, the same bands as the Signal Wait Ratio alert. Panels you have not edited update on the next start; a panel you edited keeps your version.
- **Live Wait Stats now says what the waits mean.** A new panel at the top, "What the waits mean", gives a one-line verdict and a table of wait families (load, CPU pressure, log writes, data file I/O, parallelism, memory grants, locking, network, external calls). Each family shows normal, worth a look or problem, the threshold used and its source; thresholds with no published source say "SQLTriage heuristic". Below it each wait shows seconds of waiting per core per minute, so servers with different core counts read on one scale, and a short note on what the wait means, when it is a problem and what to check, with its sources. When recorded wait figures (Watch my servers) cover the time range you pick, the panel uses them; otherwise it shows totals since the last restart and says so.
- **The security checklist no longer records weak passwords it finds.** Check 105 still names each SQL login with a weak password, but the `password` value is now always `********` in the results and the CSV. The columns and the XML shape are unchanged. Rows written by earlier versions keep what they recorded. Check 112 now also works on Amazon RDS, where reading msdb's proxy tables is denied.
- **The shipped security checklist (stpChecklist_Seguranca) no longer fetches a web page from your SQL Server.** Its check 606 ("Outdated SQL Server") switched `Ole Automation Procedures` and `show advanced options` on and had the monitored server download a public build list. The check is removed from SQLTriage's copy, with its result row; the checklist makes no web request and changes no server setting.
- **sp_triage no longer switches xp_cmdshell on by default (behaviour change).** `@EnableXpCmdShell` now defaults to 0: with the default parameters sp_triage calls no `sp_configure` at all, and the host-probe sections (SPN registration, disk cluster size) report "skipped: xp_cmdshell disabled". Opt in with `@EnableXpCmdShell = 1`. An opted-in run that reaches its end now puts back both `xp_cmdshell` and `show advanced options` (before, only `xp_cmdshell`); a timeout, cancel or KILL cannot run that reset, and SQLTriage's own restore covers runs started from SQLTriage.
- **The desktop window starts faster in a folder that has months of history, and opens only once.** At start the window used to re-read every wait-statistics sample it held, which took about a minute on an install with 14 days of samples. It now picks up from the last hour it already summarised, one day at a time. A second launch from the same install folder brings the open window to the front instead of starting another copy. The service and the command-line modes are not affected.
- **sp_triage now runs to the end on any server with an availability group, including the SQL Server 2025 servers where it was first seen.** The per-database file and log read no longer stops the script with "does not have the identity property" (Msg 8106); the cause was the availability-group path, not the version. The section "DATABASE FILES - Disk Usage Ordered by largest" now lists the database files sp_triage reads, with each log's VLF count; before, it was empty on every server without an availability group. If a database's log read fails, a message names it and its log shows `?` for the VLF count. If its file reads fail, a message names it and it is left out of the section. Either way the run continues. Database names containing a quote or a bracket are now read correctly.
- **The error-log alerts now work for a login set up with the minimum-privilege guide.** The high-severity, fatal and failed-login alerts read the error log through SQL Server's `sys.sp_readerrorlog` when the login cannot run `xp_readerrorlog`. A `sysadmin` login reads it as before. A login without `VIEW SERVER STATE` still shows these alerts as Unknown. SQL Server sometimes writes the log's lines out of time order. There, a login that is not `sysadmin` can count the lines near the edge of the five-minute window differently from a `sysadmin` login: by up to 8 lines in the windows measured, most often by one.
- **The desktop window no longer runs monitoring twice when the SQLTriage service runs it.** This applies when the service, or a `--server` console, runs from the same install folder. The window checks each monitoring engine separately. It stands an engine down only while that engine is running in the service. If the service stops one engine, such as scheduled tasks, the window runs that engine and leaves the others to the service. An alert is sent once, by whichever process runs the alert engine. The window keeps working while it stands down. It shows the alerts the service records and pops up each new one. A notice on the page says who runs monitoring: the service or a server console. The notice gives the host's build, the time it started and its licence tier. When the service runs monitoring, the notice also says that scheduled report settings come from the service's Windows account. The notice changes on an open page when the service starts or stops monitoring. While the service runs an engine, the window's controls for that engine do nothing and say why. These are the Acknowledge buttons, the alert engine's Start/Stop and Run now, the scheduled-task engine's Start/Stop and the consolidation collection switch. If the service stops, the window notices within about a minute and takes over by itself. The consolidation collector takes over at its next scheduled sample. If an engine in the service stops ticking, the window takes it over after three of that engine's ticks. For the alert engine that is about two minutes. A scheduled task or a consolidation sample that hangs inside the service is not taken over. On taking over, the window does not re-send alerts the service already sent. It does not re-run a scheduled task the service already ran. The window stands down only when it can prove the service is alive. If the service is a different build, both keep watching and the window says so. Some queries still come from the window: code-hotspot capture, the live-sessions pre-warm and the pages you have open. If the window opened while alert baselines were still seeding, it can re-seed them once for a few minutes.
- **Two unfinished pages are gone from the menu.** Doc Generator and Hardening Checklist only said they were coming. They are no longer in any edition.
- **A service restart no longer repeats alert notifications.** On start the engine reloads the alerts that were still open and continues them: an alert that is still breaching sends again only when its normal re-notify time has passed, or at once if it was a held-back cause alert that breaks through. After an upgrade, the first re-notify for an old alert can come up to one cooldown late. After a restart, or when the window takes over the checks from the service, an alert checked less often than it re-notifies sends again only once a full check has passed since its last send. Its first re-notify can come up to one check late, never early. After an upgrade, an open alert set to escalate may page once more on its first check. A still-Critical alert can show one repeat urgent event in the client portal after a restart.
- **SQLDBA.ORG uploads take their token from your SQLTriage bundle.** The upload token is no longer in the app or its source. "Use SQLDBA.ORG Settings" stores no token: the bundle supplies it at the moment of upload, and the Settings page never shows it. Customer installs upload to one container, and every other install to a separate one. With no token in the bundle, Settings says the upload is unavailable, and the first skipped upload shows a notice. The consent window says how long uploaded files are kept: 12 months for a customer install, 90 days for every other install. For a customer install, findings drawn from those files stay until you ask for them to be deleted. An install that an earlier build set up with "Use SQLDBA.ORG Settings" moves to the new upload when it starts. The SQLDBA.ORG upload sends each file in one request and never replaces a file already there. It uses the built-in uploader only. If this install's edition changes after you agree to the SQLDBA.ORG upload, uploads pause until you agree again in Settings.
- **The community edition audits one SQL Server instance.** SQLTriage identifies each server before it audits it, so an availability group listener that has failed back still audits. A second name for the same instance audits as that instance once SQLTriage has identified it. A name it has never identified waits for the 24-hour limit on new names. To move the one audited instance to another server, remove it on the Manage Servers page, or run `SQLTriage.exe --audit --release-seat <name>`. If other instances this install audited before were never removed or released, the seat moves to the earliest of them first. `--release-seat` prints which one. An install that already audits more than one instance keeps the others read-only for 90 days: earlier results stay visible, no new audit runs against them, and a notice on the Audit Assessment and Manage Servers pages says until when. After 90 days their results are hidden, never deleted. Results saved for a server this install has not identified yet get the same 90 days, and after that they stay visible only if that server is the instance this install audits. Adding a second instance is refused; editing or removing a connection never is. Audit Assessment, Full Diagnostics, Microsoft Assessment and scheduled tasks report a server they did not audit as "Not run" with the reason: it could not be reached or identified, or it is not the instance this install audits. `--audit` prints the connection error for a server it cannot reach. For a server it could not identify, or that is not the instance this install audits, it prints "NOT RUN" with the reason. In Full Audit the instance check never stops a run.
- **Fix steps are part of Full Audit.** In the community edition, where SQLTriage's own fix steps would show, the Audit Assessment, CIO Dashboard, DBA Dashboard and Remediation Playbooks pages show "Fix steps are part of Full Audit." instead, and so do the reports and the API that carry fix steps. The results JSON, including `--audit --format json`, leaves fix steps out. Cost estimates and peer benchmarks are not shown in the community edition. The health score, the compliance map and the roadmap stay free. On the Audit Assessment page, each finding also shows why it matters, where the check comes from and the framework controls it maps to.
- **The 24-hour message says what the community edition includes.** It no longer says the limit is lifted at no charge.
- **The rebuilt undo script now carries its own window-only warning.** When the review cannot find the Apply's own connection, the script's header says so. The saved, downloaded and copied script carries it too. Some of its lines may undo a change someone else made. Check each one first.
- **Server Configuration can now rebuild the undo for its last Apply.** Review last apply reads one instance's own records. It shows what the last Apply most likely changed there, with the old and new values where the server kept them. It also builds an undo script from those records. Some changes keep no date or old value, such as alerts, operators and the error-log count. When the Apply's own connection cannot be found, the list shows the changes from roughly the first hour after the Apply started. Those rows are marked IN WINDOW, not APPLIED, and a banner says so. An operator the Apply created gets a delete line only while it still exists with the address the Apply gave it. Otherwise it is flagged to confirm first. The review is offered for each selected instance, and on an Apply row that failed or saved no undo file. It only reads the server and never runs the undo. You download or copy the script, review it, and run it yourself.
- **sp_triage now counts an index as consultant-created only when SQLDBA appears in its name.** A client-specific match was removed.
- **Live Wait Stats no longer opens the SQLWATCH database on a server that does not have it.** Its two SQLWATCH panels, Wait Events by Category and Wait Event Details, now ask from master first. On such a server they now report that SQLWATCH is not on this instance, or that this login cannot open it, instead of connecting. This also holds if you have edited those panels. On a server that has SQLWATCH they run as before. The search for SQLWATCH across your servers also asks from master first.
- **The desktop window appears sooner.** Background services now start while the window opens, instead of before it. The start screen shows how long it has waited, instead of steps it has not done.
- **Server Configuration Apply no longer overwrites your Agent operators or job notifications.** Apply no longer changes an existing Agent operator. Its sweep of job failure notifications fills only jobs that e-mail nobody. It sets the SQL Agent fail-safe operator only when none is set. The Daily Cycle Errorlog job it recreates keeps the operator and level it e-mailed on failure. An alert that already notifies the operator keeps its notification method. It creates a new operator only with an address you give, in plain printable characters. Preview then lists the alerts and jobs Apply will set to notify that operator. Its change report and undo script now survive a statement error part-way through the run, and Preview marks a row it did not check against the server as UNCHECKED. The shipped Best Practice scripts WeeklyReportSchedule.sql and 03. dba quick view.sql no longer hold any mail address or name a fixed operator: the addresses they send to are settings at the top of each script, empty by default. With those settings empty, WeeklyReportSchedule.sql no longer switches on Database Mail or changes a mail setting, and it never replaces a SQL Agent mail profile that is already set. An install whose copies are the unedited shipped ones gets the new scripts. A copy you edited is kept as you edited it, and a server that already ran the old scripts keeps what those scripts created.
- **The Query Store page shows which runs of a query the app cancelled, and can build a script that removes a hard-coded FAST n hint.** A new "Completed vs Cancelled Runs" table on the Top Queries tab splits each query's runs into completed, cancelled and failed, with averages weighted by runs and the main wait of the cancelled runs (SQL Server 2017 and later). New installs show the table. An upgraded install keeps its own dashboard settings, so the table appears there only after Settings, Restore a Dashboard, Query Store, and that restore replaces any edits made to the Query Store dashboard. The script builder, "Cancel a hard-coded FAST n hint", is part of the Query Store page, so every install that has that page gets it on this build. Community builds without live monitoring have neither. Building a script needs the Operator or Admin role. It reads one query's Query Store history and checks first for a plan guide that already applies to the statement: if one does, it names the guide and its hints and builds no script. Then it says whether removing the hint can help. It says do not apply only when cancelled runs are at least half of the query's time and at least an hour, and at least half of their time was spent waiting on the client (Network IO) rather than working on the server. It also builds no fix when cancelled runs are at least half of the query's time and add up to less than an hour, which it calls too little to judge, when lock waits take at least half of their time, which it calls blocking, not the plan, or when Query Store cannot show where their time went, which it calls cannot tell. Otherwise it builds a script to review and run by hand, a plan guide on SQL Server 2016-2019 or a Query Store hint on 2022 and Azure SQL. The script stops by itself if a plan guide applies by the time it runs, and its undo section does nothing until you set @run_undo to 1. SQLTriage never runs it. The execution plan viewer now shows a plan guide, a Query Store hint and a row goal above each statement.
- **An active alert no longer sends a notification on every check.** Every shipped alert carries a next-alert delay of 0, which the Alerts page cannot set, and until now that 0 meant no delay at all, so an alert that stayed active notified again at each check. A delay of 0 now means "not set": an active alert repeats its notification at its cooldown, which is the global Cooldown on the Alerts page (5 minutes unless you changed it) or the alert's own delay when you set one. A per-alert cooldown of 0 is treated the same way. The Alerts list now shows the delay in force, and the edit form opens with the delay blank when none is set, so saving an alert no longer writes 0 back.
- **Cause alerts stay quiet unless they cross their own Critical threshold.** Diagnostic alerts such as CPU, memory and latency counters are recorded and shown as before, and marked on the Alerts page and the NOC wall; the desktop still shows its pop-up. They send a notification only when a check crosses the alert's own Critical threshold, when the alert escalates, or when you tick "Notify even though it is a cause alert" on it. Outage alerts, such as an unreachable instance or a full log, always notify, and so does any alert you created yourself. Whether an alert is a cause or a symptom comes from the product: editing `signalKind` in `alert-definitions.json` changes nothing, and the log says so once. The service log writes "Alert not sent:" once when an alert is held back, and an "Alert sent:" line naming the threshold tier and rule for each alert notification it sends. The setting is "Quiet cause alerts" on the Alerts page.
- **A new setting emails every alert that notifies.** "Email every alert that notifies" on the Alerts page sends each notification by email as well, when email is set up. An escalation then goes by email too. The email card on Alerting Config states the rule in force.
- **New installs start with both settings on. An existing install keeps its behaviour until you choose.** A one-time banner offers Accept, Keep current settings or Remind me later to users who can manage alerts, and the choice is written to the audit log. The same banner says when alerts are running and no notification channel is switched on, and the log then writes a Warning at most once an hour with the number of notifications that had nowhere to go.
- **The free edition runs no background checks until you switch them on.** Settings > General has a new switch, "Watch my servers and pop up alerts". While it is off, the free edition contacts your servers only when you run an audit or open a page: alert checks, the background collectors and the startup session prefetch stay off. Blocking Forensics, the CIO and DBA dashboards and Server Health say that live data is off. An existing install sees a one-time notice with Switch on and Keep off. With the switch on, every pop-up says how to switch it off again, and an installed SQLTriage Windows service follows the switch on its next check, with no restart.
- **SQLTriage now says when its alert checks were not running.** After an unclean stop of more than 15 minutes, the next start sends one notification naming when checks stopped and started again. An evaluation loop that stalls for 10 minutes sends one notification too. A service that stops and never starts again still tells nobody; a separate watcher for that case is planned. Installing the Windows service now fails if Windows refuses to set restart-on-failure, and prints the command that sets it.
- **The Deadlock alert no longer advises adding NOLOCK hints.** The shipped definition drops that advice. An existing install keeps the text in its own file, and nothing in the app shows it.
- **Live Sessions no longer crashes when a connection runs two queries at once.** A session using Multiple Active Result Sets (MARS) with two requests in flight appeared twice in the list, and the page then failed with "Something went wrong". Each session now appears once. Head blockers are listed first. A session that is idle while holding an open transaction shows its last statement. Physical and logical reads are labelled correctly, and session memory is shown in KB (it was showing a count of 8 KB pages). The page also redraws on its refresh timer again. Before, it loaded new data on the timer and showed it only after you clicked Refresh.
- **The Live Sessions export has a new last column, BlockedInChain.** For each session it counts every session blocked beneath it, directly or further down the chain. For a head blocker, that is the number the page shows. BlockedCount still counts only the sessions blocked directly. Sessions that block others are ranked by their whole chain, and the direct count breaks ties.
- **Live Monitor has a new "What hurts now" panel.** It compares two samples of the selected server taken a few seconds apart, and lists only what is hurting now, most severe first. It checks blocking, the heaviest waits, worker and CPU pressure, memory grant waits, slow storage, tasks waiting on tempdb pages in both samples, the transaction log, failed Agent jobs and availability group health. Blocking includes a head blocker that is idle in an open transaction, with its last statement. Waits are measured in milliseconds of waiting per second. The log item appears when a log is nearly full and either held from reuse or unable to grow, and job failures cover the last hour. On a quiet server the panel says "Nothing is hurting right now" and lists what it checked. If your login cannot see a signal, the panel names the signal and the reason instead of implying all is well. Rates cover at most the last 300 seconds; after a longer gap the panel starts a fresh window. "Blocks N sessions" counts every session beneath the head blocker, and adds "(M directly)" when fewer are blocked directly. Live Sessions and the Blocking Chains panel use the same wording. The panel is not in the Community edition.
- **Several live panels now show the right data.** Deadlocks reads the system_health event files by each deadlock's own time; before, it went empty about a day after SQL Server started. Blocking Chains shows a head blocker that is idle in an open transaction, with its last statement, and names the database of the locked resource. The wait lists on Current Snapshot, Query Performance and BPCheck are no longer led by idle background waits. One of their excluded names, `SLEEP_BUFFERPOOL_SERVIS`, was not a real wait type. Database Health's security overview now runs on SQL Server 2017; it failed on a column that only exists from SQL Server 2019. The Backup Health "no full backup" and "no log backup" cards no longer read 0 when backup history holds a row with no database name. Index Health's fragmentation and unused-index panels read the current database only, and their descriptions now say so. On upgrade, an existing install receives these corrections for every panel you have not edited.
- **Three more wait types are treated as idle background waits:** `XE_FILE_TARGET_TVF`, `XE_LIVE_TARGET_TVF` and `PVS_PREALLOCATE`. All three are on the ignorable-waits list in DarlingData's procedures, and two are also on the First Responder Kit's. `PVS_PREALLOCATE` accrued steadily on our test server with Accelerated Database Recovery on, and not on two servers without it. `SLEEP_BPOOL_STEAL` now counts as a memory wait. These changes also apply to Performance Trends and the stored wait history.
- **The service log now names the rule that fired each alert.** The "Alert fired:" line now names the rule after the value, followed by the threshold it crossed when the rule has one. For example: `- value: 81 - basis: FixedThreshold, threshold: 80`. The rules are FixedThreshold (a threshold in the alert's settings), LearnedBaseline (a threshold learned from the alert's own recent readings), TrendAnomaly (readings moving steadily the wrong way, with no threshold) and BaselineDeviation (a set percentage above the recent average). The alert history keeps only the rule from the latest check that found a problem. This line is now the one record of which rule sent an alert's first notification. It is written once, when the alert first fires, and a repeat notification writes no line. The start of the line is unchanged, so a search for "Alert fired:" still finds it.
- **Upgrading from an older build now brings every alert, dashboard panel and diagnostic script output query you have not changed up to the current version.** For an alert, that means its query, unit, comparison, thresholds, name and description, and for two alerts their baseline setting; up to three alerts also get their current query mode, and one its hold time; severity labels are not changed. An alert whose threshold you set back to a value an earlier release shipped is treated as unchanged and is brought up to date. One exception: a warning of 10 on the TempDB Files Different Sizes alert is kept, because on the oldest builds an alerts file the app saved looks the same as one where you chose 10, so on those installs that alert keeps a warning of 10. Before, some kept their old queries: on installs from build 3301, the Deadlock Rate alert and the Plan Cache Hit Ratio and Batch Requests & Compilations panels. An alert counts as unchanged when its query, unit, comparison and thresholds are still ones a release shipped. An alert whose query and thresholds are already current keeps a name or description you wrote. The SQL Server Response Time and SQL Server Process CPU Low alerts are the exception, as in earlier releases: they take the shipped name and description on every start. Your enable/disable choices and cooldowns are kept, and so are alerts whose query or thresholds you changed and panels you edited. When an alert's query is brought up to date, its name and description move to the current wording too, even if you renamed it. Panels this product has since removed stay on your dashboards as they were. The log names every item updated.
- **The minimum-privilege setup guide now says only what was measured.** Linked-server logins and several audit checks rest on `VIEW ANY DEFINITION`, and `CONTROL SERVER` is not needed to inspect audits. A new section names what the minimum grants do not cover: SQL Agent and Database Mail settings in msdb, the error log, some registry values, server-side traces and the model database. The write-path lists in the guide and in both READMEs now also name the SQL Agent job controls, the Query Executor, scheduled SQL tasks, the Ola Hallengren deploy and Kill Session; a scheduled SQL task writes only the T-SQL an Admin saved in it. Notes marked (measured) were measured one permission at a time on SQL Server 2017 and 2022, and as a whole set on SQL Server 2025; the rest are read from the code and documentation. Test Connection now also says that without `VIEW ANY DEFINITION`, linked-server logins come back as none and some audit checks show "Coverage unknown". The public site gets the new guide with the next public release.
- **The minimum-privilege setup guide and Test Connection now name two optional grants.** Read access to SQL Agent settings and to Database Mail settings in msdb lets SQLTriage assess them, and neither is needed for monitoring. The guide gives the T-SQL for each, says what each lets the login do, and names the grants that also work and are not recommended. Test Connection and the About page list the optional grants too. A connection test lists each one the login does not hold as information, and the test result does not change. The guide also says the error log needs no extra grant through `sys.sp_readerrorlog`. Measured on SQL Server 2017, 2022 and 2025. (Test Connection's not-held reading is proved in tests and live on SQL Server 2017 and 2022 test logins.)
- **An update script now ships with every full release.** `Update-SQLTriage.ps1` runs from the folder SQLTriage is installed in and needs nothing else there. It takes a release zip you were given, or downloads the release from a private release repository with the read-only token you were given. It checks the zip's SHA-256 fingerprint before it touches anything. It takes a full backup beside the install and checks it before the first copy. It updates a Windows service install, or a folder that runs without a service (`Install-SQLTriage.ps1 -NoService`, which refuses while SQLTriage is still running from that folder). It never copies over your settings, databases, audit logs or licence. Inside `config\` it refreshes three product files: `version.json`, `free-bundle.dat` and `schemas\dashboard.schema.json`. Afterwards it compares your settings and the keys in your config folder with the backup by SHA-256. It compares your databases and audit logs by size and timestamp only: that shows nothing wrote to them, and it is not a check of their contents. If it stops before copying, nothing changed. If it fails at any point after copying started, it prints the exact command that puts the previous version back. `Install-SQLTriage.ps1` also no longer refuses a build 3301 install: it required `config\portal-settings.json`, which that build kept elsewhere. On the first start after the update, the new build brings the alert definitions and dashboard panels you have not edited up to its own versions. Both are logged. Proved on the build machine, on a build 3301 folder install rebuilt from its commit on 2026-09-25, in two runs: with encrypted stores, no store was migrated; with plaintext stores, each store was exported first and no row was lost. Every client file was byte-identical across the update, and after the first start every table was still present, with at least as many rows. The rehearsal's data was small: 3 of 6 stores held rows: 1,158 and 1,159 rows in the two runs. For a client's own original 3301 build, the encrypted-store case is believed, not proved. Not yet proved: the real run on a service install, and the download from GitHub. The download stays untested until a real release exists in the release repository and one real download is made with a per-client token before the first client send.
- **A Release build loads its checks only from the bundle.** The `CheckRepository:UseSourceParser` setting is now ignored outside debug builds, and it is removed from the shipped `appsettings.json`. An existing install keeps the key in its own copy of that file, and nothing reads it.

- **The administrator created during first-run setup can sign in.** Setup created the account and its password. It left local password sign-in switched off, so the sign-in page showed no password form. Setup now switches local password sign-in on. If it cannot, it says so and does not report the account as ready. Installs set up with 0.97.0 through 0.99.1 are affected.
- **To fix an install set up with 0.97.0 through 0.99.1,** work on the server machine itself. Open `http://localhost:<port>/settings` in a browser there. Enter the recovery password if the install has one. Open the **Security & Access** tab. Under **Sign-in methods**, tick **Local passwords**. The change saves when you tick it.
- **The sign-in page no longer says RBAC is switched on when it is not.** When there is no way to sign in, it shows the same access-control state the Settings page shows. When access control is off, it points at Settings on the server itself, and at `/onboarding` first on an install with no accounts yet (setup offers the first administrator only then). When access control is switched on and not enforced, its advice now includes Local passwords "for an account that already has a password", and its last-resort advice says the file move "removes every account". The `/login` page no longer says RBAC is not enabled when the access-control settings file could not be read.
- **Settings can set a password for a local account that has none, and adding a local account asks for its password.** To repair an install whose first administrator was created by setup in 0.85.3 through 0.96.5 (setup saved that administrator with no password, and those versions had no password sign-in at all): work on the server machine itself. Open `http://localhost:<port>/settings`. Enter the recovery password if the install has one. Open **Security & Access**. Use **Set password** on that account's row. Then, under **Sign-in methods**, tick **Local passwords**. The account can now sign in with that password.
- **Changes to sign-in methods and accounts are recorded in the audit log from every place that makes them:** Settings, first-run setup, the REST API, and accounts created automatically at sign-in once they are saved. Setting the recovery password is recorded too, never its value. The record of a sign-in settings change now includes Windows authentication, its allowed domains and Local passwords, and is filed under "RBAC" instead of "Settings". Passwords are never recorded. A sign-in that binds a Windows SID or follows a rename is not recorded.
- **Three dashboard panel descriptions now say what the panel shows** (wait statistics, plan cache, memory statistics). An existing install set up with 0.85.3 or later gets the new wording unless that panel was edited, in the panel editor or by hand.
- **Dashboard panel fixes now reach installs whose dashboards were edited in the app.** Editing a dashboard in the app rewrote the whole dashboard file, and no earlier panel fix reached that install afterwards. Each panel is now compared as the app reads it. A panel whose own content was edited, in the panel editor or by hand, keeps the edit. Moving, adding, removing or switching off a panel no longer stops the other panels getting fixes.
- **Restore to shipped no longer rewrites a dashboard that is already at the shipped state.** On an install whose dashboards were saved by the app, it rewrote the file and said Restored even when nothing differed.
- **The Instance Overview and Long Running Queries dashboards now run their own queries.** Two of their panels shared an id with a Repository dashboard panel, so they ran the Repository panel's query. "File IO Throughput MB/s" showed bytes per second. An existing install gets the change at startup unless that panel was edited, in the panel editor or by hand. An install with an edited copy keeps the old panel and logs a warning naming each shared id. Restore a Dashboard in Settings fixes that dashboard and drops your edits to it. The Performance Counters panel on Instance Overview still runs the Repository panel's query for now, because its own query adds up each minute's samples and would read several times too high.
- **Repository dashboard panels read the SQLWATCH database for users without script permission.** Nine Repository panels, and the switched-off More Key Stats panel on Instance Overview, named master as their database. Their tables are in SQLWATCH. They now name SQLWATCH. This holds unless another session has pointed the shared connection at a database other than master. An existing install gets the change at startup unless that panel was edited, in the panel editor or by hand. A Repository panel you edited keeps its old database setting. If it stops showing data for users without script permission, set its database to SQLWATCH.
- **Check Trend now leaves skipped and informational runs out of a check's pass rate, as the audit grid does.** They count as not assessed, alongside runs that could not fully assess the target. The pass rate, the "Not assessed" tile, the last-result badge and the sparkline dots all use this rule. Some pass rates go down. A check whose runs were all skipped or informational read 100% and now shows no pass rate.
- **The Governance page no longer offers a Data Grid button.** It showed no grid. It only changed the page's padding, width and heading style.
- **Alerts that cannot see every database now say so.** Thirteen alerts read the server's list of databases. When the monitoring login could not see that list, they reported 0, no value, or a reading taken from the system databases alone. That looked like all was well. They now read Unknown and name the missing permission, VIEW ANY DATABASE. Granting VIEW ANY DATABASE fixes it, but a DENY on public still overrides it. This is not checked on Azure SQL Database.
- **Six per-database alerts now say when the login cannot enter any user database.** They are database space, log space, filegroup space, VLF count, compression success rate and public role permissions. A monitoring login with no user in any user database used to read the system databases only. It now reads Unknown on these six. That includes a login set up as the setup guide described it before this release. Partial access: the reading covers only the databases the login can enter. The fix is a user in each database. GRANT CONNECT ANY DATABASE also worked, proved on SQL Server 2025 only.
- **Existing installs receive these alert changes when SQLTriage starts.** Existing installs get it at startup unless that alert's query, unit, operator or either threshold was changed; an install where only a threshold was tuned keeps the old query.
- **Test Connection now names missing monitoring permissions.** After a server connects, the Servers page lists each permission the monitoring login lacks and what that affects. It does not change the test's result and does not block Save. This is not checked on Azure SQL Database.
- **The minimum-privilege setup guide is corrected.** It now grants VIEW ANY DATABASE explicitly and creates a user in each database SQLTriage should read. It no longer recommends db_backupoperator: that role lets a login take backups, and backup history is read through public. The About page lists the same permissions as Test Connection.
- **Alerts that watch other sessions now say when they cannot see them.** Long-running query, blocked session count and blocking process read the server's list of running requests. A monitoring login without VIEW SERVER STATE sees only its own session there. So these alerts read 0 or no value, and the server looked healthy. They now read Unknown and name VIEW SERVER STATE. The failed-login XEvent session check (off by default) reads the server's list of event sessions, which such a login also cannot see. It reported the session missing even when it existed. It now reads Unknown too. This does not change these alerts on Azure SQL Database. On SQL Server 2022 and later, a login that holds only VIEW SERVER PERFORMANCE STATE also reads Unknown on these alerts, so grant VIEW SERVER STATE itself. Existing installs get the change at startup unless that alert's query, unit, operator or either threshold was changed. An install where only a threshold was tuned keeps the old query.
- **Alerts: the Primary Channel picker (full edition) now routes the alert.** A blank pick keeps today's route. A pick sends that alert's notifications to that channel only. If the pick is unknown, disabled, or below that channel's minimum severity, the alert goes on the global route and the log says why. "Send email on trigger" still sends email whatever the pick; picking Email (SMTP) sends email even without that tick. An escalation with no channel of its own follows the Primary Channel. An escalation routed to Email (SMTP) now sends the email; before, it sent nothing. A picked Escalation Channel that cannot deliver now falls back the same way; before, it sent nothing.
- **If you set a Primary Channel on an alert before this release, it had no effect. It now routes that alert to that channel, and to email as well when "Send email on trigger" is ticked. Check your alerts' Primary Channel on the Alerts page (full edition) before upgrading.** The log names each such alert when SQLTriage starts.
- **Portal daily summary (full edition): an alert can be left out.** The editor's "Include in daily summary email" tick did nothing, and SQLTriage itself sends no daily summary email. It is replaced by "Leave out of the portal daily summary". Nothing is left out until someone ticks it, so existing summaries are unchanged. When alerts are left out, the published summary document records how many. The portal does not show that count yet, so a summary with alerts left out can look like one with no other alerts.
- **A scheduled task can run against a chosen set of servers.** The task editor offers All enabled servers or Chosen servers. All enabled servers includes servers you add later. Chosen servers lists each server in your enabled saved connections with a tick box. Saving Chosen servers with nothing ticked is refused, and nothing is saved.
- **A chosen server that no enabled saved connection lists is skipped, and the task says so.** The other chosen servers still run. Each skipped server gets its own warning in the log on every due run and its own row in the task's history. That row is written after the servers that ran, so the task list shows the skip as the latest run. The editor keeps a skipped server ticked and marked until you untick it. A task set to one server is now skipped the same way when there are no enabled saved connections at all. It used to stop with nothing in the log.
- **Tasks saved by earlier versions keep their server.** A task set to one server, or to all enabled servers, is saved as before. An older version reads a task with several servers as set to a placeholder server that no saved connection lists, so it never runs that task on every server. If an older version saves any task, the tasks with several servers lose their server lists. This version then skips each of them, with a warning, until you choose its servers again.
- **Times taken from a UTC clock now say they are UTC.** This covers the circuit-breaker log line, the Settings user list (last login and last review), Scheduler Health and Check Trend. The circuit-breaker log read "Next retry at 11:24:09" on a line stamped 23:23 +12:00. Check Trend's daily pass-rate chart now says its days are UTC days. Other time displays were not all traced: 41 remain unchecked.
- **README.md, SUPPORT.md, DEPLOYMENT_GUIDE.md, CONTRIBUTING.md and the project site no longer tell you to deploy SQLWATCH from SQLTriage.** SQLTriage reads a SQLWATCH database if one is installed. It does not install one. The public site follows at the next publish.
- **Removed the unused connection dialog and an unused Settings test-connection method.** No screen changes.
- **Editing a dashboard panel now edits and saves the panel you opened.** On an install that still holds two panels with the same id (the Repository dashboard's switched-off copies), editing the second no longer overwrites the first. Cancelling an edit after a save now leaves the saved panel as it was. If the dashboard changes while a panel is open for editing, the save goes to the one panel with that id. If there is not exactly one, nothing is saved and the editor stays open with your edit.
- **The duplicate copies are removed at startup.** Only a switched-off panel whose id repeats a switched-on panel's id on the same dashboard is removed. The switched-on panel is kept. Two switched-on panels with the same id are both kept.
- **The PerformanceMonitor Plan Cache panel now shows the latest cache size per object type, and its caption says so.** It promised hit ratio and plan reuse, and its number added up average plan sizes over the whole range. The new query was parsed, not run: no PerformanceMonitor database was available to test it. Installs whose copy of that panel was never edited, including a copy the app re-saved, receive the change at startup; an edited copy keeps the operator's version.
- **Check Trend and the rehydrated audit grid now leave a run that errored out of the pass rate, as the live grid does.** Runs recorded before this build keep reading as they did (the error was never stored).
- Tooling (not in the product; separate batch): the full-profile record script now claims the build slot through one atomic helper and releases only its own claim. While it waits on an empty slot it names the slot, its age and any build process running, instead of printing (no owner.txt). It still waits up to -MutexWaitMinutes on an empty slot younger than 45 minutes, or older while any build process or unreadable shell is running.
- **Index scripts run, name their database and carry guardrails.** The index scripts on Index Analysis, Maintenance Recommendations, the plan viewer and the remediation path are now built in one place. On Index Analysis, a suggestion with two or more equality columns, or a table whose name holds a character such as ] or -, now gives a script that runs; before, it failed with a syntax error. Those scripts name their database, schema and table and quote every name. The unused-index list no longer offers DROP for a unique index or a clustered index (rowstore or columnstore), and it lists a partitioned index once. Primary keys and unique constraints were already left out. The index maintenance script on Maintenance Recommendations no longer uses USE or GO, so it does not depend on the database it runs from. Each script copied or downloaded from those places starts with comment lines giving the prerequisites, the impact, what SQLTriage checked and the rollback, and the Index Analysis page shows the same text beside each copy button. The remediation preview for adding a missing index shows it too. In the plan viewer, "Execute on server" appears only when it can run, asks you to confirm first with that text, and reports what happened: it says "Index created" only when the index was created. RESUMABLE is offered there only on SQL Server 2019 and later with SORT_IN_TEMPDB off, the combination CREATE INDEX accepts; before, the plan viewer's default options gave a statement SQL Server refused on Enterprise and Developer editions of SQL Server 2017 and later. Not changed in this build: the SQL Assessment missing-index export and the Create Script column of the live-indexes dashboard panel.
- **SQLTriage no longer recommends a value for cost threshold for parallelism.** The Remediation page used to pre-fill 50 on every server and call 50 the standard starting point. The box is now empty, and its tooltip says SQLTriage recommends no value: choose one from the statements the finding lists and test it on a copy first. The fix's description says the same. The Installation Helper sample row no longer shows 50. A corpus fix that sets this setting to a fixed value is now refused and listed as preview-only, with that reason. In the corpus, the two cost threshold checks' fix text is now a test step that changes nothing until you set `@candidate`. Clients see that corpus text only after the next bundle re-cut.
- **The Server Configuration and Hardening script no longer sets cost threshold for parallelism by default.** It used to raise 5 to 50 on every apply. It now sets the value only when you turn on `@ApplyCostThreshold` and write your own `@CostThresholdTarget` into the script, and only on a server still at the default 5. With no target it reports the setting as SKIPPED. We believe two effects (read, not yet run). On a server at the default 5, the preview reports cost threshold for parallelism as SKIPPED instead of PLANNED, so the /remediation hardening headline counts one fewer setting. And an in-app hardening apply no longer changes cost threshold for parallelism: the Remediation row, with a value you enter, is the only in-app way to set it. The script read this setting, and recovery interval, as TINYINT, which cannot hold a value above 255; both now read INT, and so do six on/off settings read the same way. What the old script did on a server above 255 was not tested.
- **We believe the power estimate adds its parallelism driver on fewer servers than before** (read, not run): the cost threshold check now fails only at 5 or below.
- **The Full Audit's sp_PerfCheck output still suggests 50 for cost threshold for parallelism.** sp_PerfCheck is a third-party script shipped unchanged. That line is its author's attributed opinion, not a SQLTriage recommendation.
- **The tempdb contention alert no longer counts page 0.** Page 0 is a data file's header page, not an allocation page, and the alert counted waits on it as allocation contention. An install's stored copy of the old alert definition is registered to upgrade to the new one (we believe this from the code; it was not run on an install).
- **The change-credit ledger survives a crash during a save.** SQLTriage now keeps a backup copy of the ledger. If the ledger file is missing at start, SQLTriage loads a readable backup copy when there is one, and the credit panel says so. If there is none and this install has kept a ledger before, it withholds change credits until you restore the file.
- **sp_triage's "Latches in TempDB" section now flags latch waits on every PFS, GAM and SGAM page, not only pages 1, 2 and 3.** Its page test read `<page> - 1 % 8088 = 0`. SQL Server computes `1 % 8088` first, so that test matched page 1 only, and the GAM and SGAM tests matched only pages 2 and 3. A wait on page 8088, 16176, 511232 or 511233 was graded Good and labelled "Is Not PFS, GAM, or SGAM page". The section now uses the tempdb contention alert's page test, which also leaves out page 0, the file header. We ran the new test on SQL Server 2022 and 2017 over page numbers whose types SQL Server reported; neither server had tempdb latch waits at the time, so it has not yet run against a real one. The bundled BPCheck script (Check_BP_Servers.sql, Microsoft's, shipped unchanged and off by default) still labels page 0 a PFS page: that is recorded, not fixed. A new test checks which pages each copy of this page test selects, in SQLTriage's own scripts and configuration files.

## [0.99.1]

- **Alerts tell the truth when they cannot measure something.** An alert that could never produce a value now either fires on the basis it was ruled to fire on, or says it has nothing to report. The integrity check says it could not be evaluated instead of implying the database is clean. A database that has never been checked says so, in place of a number in the millions of hours.
- **A skipped check no longer looks like a pass.** Skipped checks render as skipped in the client-facing output. The audit summary counts them separately.
- **One unreadable database no longer blocks a whole preview.** An Availability Group secondary that cannot be read is recorded as skipped, and the rest of the batch continues.
- **Scheduled SQL tasks are checked before they run.** A scheduled query that would drop, truncate, restore, kill or otherwise change the server is refused when you save the task, and again before it runs. The refusal names the exact statement class in the task's run history, on screen, and in the audit log. Interactive queries you run yourself are unchanged, and index rebuilds, statistics updates, DBCC checks, sp_Blitz runs and backups to a local path all still run.
- **Your edits to the Best Practice scripts survive an update.** A stock script you have not touched keeps receiving improvements. A script you have edited is kept as it is, and the current stock revision sits beside it.
- **The check counts on screen and in the docs are measured, not rounded up.** The corpus ships 523 checks. The product, the README and the site now state a floor they can defend, and the category tiles show measured figures.
- **Every check names where its rule comes from.** 401 of the 523 checks link to the published source.
- **Alert escalation works for every alert that supports it.** The seven query-mode alerts can escalate. A measured clear ends an episode even when the alert's state was already reclaimed.
- **Release binaries no longer carry source text.** Embedded source in the community build went from 128 units to 6, and a guard now keeps it there.
- **The governance score is free.** The community build shows it on the Free tier. The CIO executive PDF comes with the paid build.

## [0.85.2] — 2026-04-14

**Query Plan V2 — multi-statement tabs, 4-column pane, collapse/expand, cost highlights.**

### Added
- **Statement tab bar always visible** — tab bar now renders for single-statement plans too; always shown above the plan canvas; tabs clipped by `overflow:hidden` fixed by moving the bar outside `#qp-container` as a sibling in `.query-plan-modal-body`
- **Tab cost heat colours** — statement tabs with ≥50% batch cost get a red background tint + bold red cost %, 20–49% amber tint, mirroring operator cost highlighting so the most expensive statement stands out immediately
- **Operator detail pane — 4-column grid** — pane widened from 420 px to 660 px; short property rows are paired two-per-row (label | value | label | value); wide rows (predicates, index DDL, Object, etc.) span all four columns
- **Index DDL — Copy DDL button always shown** — index action bar now appears whenever a suggested index exists regardless of No-Pants mode; always includes a **Copy DDL** button; **Execute on server** button only appears when No-Pants + ConnectionId are both active
- **Tree node collapse/expand** — nodes with children show a `−` / `+` toggle on their left edge; clicking hides/shows all descendant nodes and their connecting edges; edges tagged with `data-edge-source`/`data-edge-target` for targeted hide
- **Summary section chevrons** — every summary panel section (Parameters, Wait Stats, Statistics Used, SET Options, Trace Flags) is now individually collapsible via a `▼` / `▶` chevron; clicking the section title toggles it; sections default open

### Fixed
- **No-Pants options bar CSS** — added `.plan-options-panel` CSS rule with `flex-shrink:0`; `.query-plan-modal-body` changed to `overflow:hidden` to prevent double-scroll; `.plan-controls` search bar gets `flex-shrink:0`

---

## [0.85.2] — 2026-04-09

**PM Health dashboard, parallel Full Audit, enhanced blocking, and reliability fixes.**

### Added
- **PM Health & Diagnostics dashboard** — 12-panel dashboard built on Erik Darling PerformanceMonitor `report.*` views: critical issues summary, collection health, daily summary (CPU/memory/waits), CPU spikes, memory pressure events, plan cache bloat stat + detail grid, memory grant pressure, CPU scheduler runnable queue StatCard, parameter sniffing (PSP) detection, file I/O latency by drive, blocking chain analysis
- **FinOps panels** — Database Resource Cost (logical reads + CPU per database), Provisioning Assessment (allocated vs used space), and Peak Hours analysis added to the Database Health dashboard
- **Full Audit — Sequential / Parallel execution** — inline toggle on the run-all-servers toolbar; Parallel mode fans out per-server runs with a configurable stagger delay (default 5 s), confirmation modal with amber bolt warning; Sequential mode shows a plain confirmation; both modes update the UI thread-safely via `InvokeAsync`
- **Live Monitor — Runnable Tasks StatCard** — scheduler runnable queue depth added to the Live Monitor dashboard
- **TempDB contention analysis panel** — `report.tempdb_contention_analysis` surfaced on the Live TempDB dashboard

### Changed
- **Blocking panel — exact statement extraction** — uses `statement_start_offset` / `statement_end_offset` from `sys.dm_exec_requests` to show the precise blocking statement rather than the full batch; `query_plan_xml` column added so the blocking query's plan opens in the Query Plan V2 viewer on click
- **Query Plan V2 — Operator Cost display** — merged separate "Relative Cost %" row into the "Operator Cost" row (`0.003821 (14.0%)`) to match SSMS / Azure Data Studio format; leftmost root operator always shows 100.0%

### Fixed
- **DataGrid table height jitter** — dashboard DataGrid panels now cap at 3× their configured `height` in pixels with `overflow-y: auto` and a sticky `<thead>`; prevents page-layout shift when row counts change between refreshes
- **Settings — Preview Features checkbox disabled** — `_noPantsModeActive` and `_experimentalModeActive` were not updated by the toggle handlers, leaving the dependent checkbox perpetually disabled; both fields now sync on change
- **Maturity Roadmap nav link not updating live** — `UserSettingsService.SetShowMaturityRoadmap` now fires `OnShowMaturityRoadmapChanged`; `NavMenu` subscribes and calls `StateHasChanged` so the nav entry appears/disappears immediately without a page reload
- **Update applier — old PowerShell fallback** — `WriteUpdateApplierScript` now uses a 3-tier extraction chain: `Expand-Archive` (PS 5+) → .NET `[System.IO.Compression.ZipFile]` → `Shell.Application` COM object; covers Server 2008 R2 / PS 2 targets
- **Update — server mode / air-gap manual import** — Service Management page now includes a Manual Update section with an `<InputFile>` component (max 500 MB); uploaded ZIP is piped to `AutoUpdateService.StageFromFileAsync` and staged identically to an auto-downloaded update
- **SQLite cache — eviction scan performance** — added `CREATE INDEX IF NOT EXISTS` on `fetched_at` for all 6 cache tables (`cache_timeseries`, `cache_stat`, `cache_bargauge`, `cache_datatable`, `cache_checkstatus`, `cache_metadata`); eliminates full-table scans on the 5-minute eviction cycle

---

## [0.82.0] — 2026-04-02

**Diagnostics Maturity Roadmap, multi-file audit aggregation, experimental mode, and UX improvements.**

### Added
- **Diagnostics Maturity Roadmap** — maps sp_triage (`SectionID`) and sp_Blitz (`CheckID`) CSV output to a 5-level maturity framework (Foundation → Hardened → Performant → Observable → Optimised); category tag badges on each check row; PDF export
- **Multi-file audit selection** — checkbox list replaces single dropdown; select multiple servers/files simultaneously; maturity scores aggregated across all selected files
- **sp_Blitz CSV support** — output folder now detects `*blitz*.csv` files in addition to `*sp_triage*.csv`; uses `CheckID` and `ServerName` columns automatically
- **Items Impacted counter** — total occurrence count of fired checks (mapped, non-informational) shown in the maturity summary panel
- **Experimental mode toggle** — amber flask icon in nav footer; gates preview features (Plan Analyzer, BP Scripts, Capacity Planning, notification channels); persisted to user settings; global event broadcast
- **WhatsApp notification channel** — added to multi-channel alerting

### Changed
- **Nav order** — Tools section moved directly under Audits
- **Azure Blob connection test** — three-tier probe (GetProperties → ListBlobs → write probe) handles write-only and directory-scoped SAS tokens without false 403 failures
- **Taskbar icon** — minimising no longer hides app from taskbar; tray-hide is tray-menu only
- **PDF export** — removed dark cover page that caused blank/black first page in WebView2; export now starts directly with maturity content

### Fixed
- **sp_Blitz files not appearing** — `ServerName` column lookup (was looking for `SQLInstance`); date column index 4 (empty header)
- **Items Impacted inflation** — previously summed all CSV rows including unmapped and informational IDs; now only counts IDs present in roadmap-mapping.json after exclusions
- **Build version stamping** — `StampVersionFromJson` now runs `AfterTargets="IncrementBuildNumber"` to guarantee it reads the incremented value

---

## [0.80.0] — 2026-03-26

**Enterprise monitoring, multi-channel alerting, and server management release.**

### Added
- **Replication Monitor dashboard** — publications, subscriptions, undistributed commands, and distribution agent history from `distribution` database DMVs
- **Always On AG dashboard** — AG health summary, replica status, database sync state with redo/send queue sizes, send queue trend (TimeSeries), redo queue trend (TimeSeries), AG listeners
- **SQL Agent Job Monitor dashboard** — 4 stat cards (running/failed/succeeded/disabled), all-jobs overview with last outcome and next run, failure detail (step-level), long-running jobs, job schedules
- **Slack notification channel** — incoming webhook with Block Kit attachments, color-coded by severity
- **Generic Webhook channel** — HTTP POST with optional Bearer token and custom headers
- **PagerDuty channel** — Events API v2 with dedup key and severity mapping
- **ServiceNow channel** — REST Table API incident creation with urgency/impact mapping
- **Server tagging** — comma-separated tags per connection, displayed as badges on server cards
- **Server environment labels** — Production, Staging, Development, QA, DR dropdown with color-coded badges
- **Server filter bar** — click-to-filter by environment or tag across the server inventory
- **Blazor Circuit Handler** — logs circuit open/close/reconnect/disconnect with active circuit count for server-mode diagnostics
- **SQLDBA.ORG quick-setup** — one-click Azure Blob Export configuration with consent modal listing shared data categories
- **Browser print fallback** — `window.print()` PDF export when running in server mode (no WebView2)

### Changed
- **Connection pool default → 50** — increased from 20 for better multi-circuit concurrency in server mode
- **Script timeout default → 900 s** — increased from 300 s to support long-running audit scripts (sp_Blitz, sp_triage)
- **Full Audit row limits removed** — diagnostic scripts now return all rows without truncation
- **Async void handlers eliminated** — CacheEvictionService timer and memory-pressure callbacks now delegate to proper `async Task` methods
- **Teams Adaptive Card** — fixed `$schema` key using Dictionary approach (C# identifiers can't start with `$`)
- **System tray icon** — now extracted from running exe via `Icon.ExtractAssociatedIcon` to match window/taskbar icon
- **About page** — added Alerting & Notifications, Server Management feature cards; added Replication, Always On AG, Job Monitor to dashboard table
- **README** — added Alerting & Notifications, Server Management, Always On AG, Replication, Job Monitor sections

### Fixed
- **Zoom event leak** — `MainWindow.xaml.cs` now unsubscribes from `OnZoomChanged` on window close
- **Server mode DI crash** — added missing service registrations for `AlertDefinitionService`, `AlertHistoryService`, `AlertEvaluationService`, `ScheduledTaskDefinitionService`, `ScheduledTaskHistoryService`, `ScheduledTaskEngine`
- **PDF export in server mode** — "WebView not available" error resolved with browser print fallback across Quick Check, Vulnerability Assessment, Sessions, and Dashboard Toolbar

---

## [0.79.0] — 2026-03-23

**Build 616.** Azure Blob integration, UI consistency overhaul, and reliability fixes.

### Added
- **Azure Blob Export — connection diagnostics modal** — displays SAS token parameters (version, services, permissions, expiry), endpoint URL, auth mode, and signature (truncated) for troubleshooting 403/400 errors
- **Azure Blob Export — toast notifications** — real-time success/failure feedback for auto-uploaded audit CSVs (previously logged silently)
- **Azure Blob Export — AzCopy stdout capture** — AzCopy v10 writes errors to stdout, not stderr; now captures both streams concurrently to surface error details
- **Azure Blob Export — directory-scoped SAS support** — removed `CreateIfNotExistsAsync` calls that fail with narrow SAS scopes; falls back from `GetPropertiesAsync` to blob listing
- **Azure Blob Export — container name slash splitting** — `raw/ready` auto-splits into container `raw` with blob prefix `ready/`
- **Settings page — 2-column layout** — small settings groups rendered in a CSS grid for better information density; wide sections (Cache, Azure Blob, Alerting) span full width below
- **Settings page — Azure Blob diagnostics button** — one-click access to the connection diagnostics modal from the Azure Blob settings group
- **SQL Auth error hint** — Servers and Settings pages now show a descriptive hint when SQL Server is configured for Windows-only auth mode
- **Guide page — Alerting & Service Management cards** — new navigation cards for the Alerting Config and Service & Updates pages

### Changed
- **AlertingConfig page** — converted from Tailwind CSS to app's native CSS design system (`.settings-page`, `.settings-group`, `.settings-field`, `.settings-btn`, `.severity-badge`)
- **ServiceManagement page** — converted from Tailwind CSS to app's native CSS design system with CSS variable–based status indicators
- **`MaxCacheSizeBytes` → `MaxCacheSizeMB`** — config key renamed across `appsettings.Production.json`, `appsettings.Development.json`, `CacheEvictionService`, and `CachingQueryExecutor`; values now specified in megabytes
- **Azure SDK container client** — changed from `new BlobContainerClient(sasUri)` to `BlobServiceClient` approach, fixing `InvalidUri` (400) errors
- **AzCopy error capture** — concurrent stdout/stderr reads to prevent process deadlock
- **Startup zoom** — default zoom level changed from 200% to 150% in `user-settings.json`
- **About page** — added Azure Blob Export feature card; updated User Experience section
- **Removed ExportData page** — standalone Azure export page was redundant with Settings auto-upload; removed from nav and codebase

### Fixed
- **Full Audit progress bar** — fixed calculation that showed 200% with single-server runs (1-based index math); clamped to `Math.Min(pct, 100)`
- **Doubled blob name** — `UploadLocalCsvAsync` no longer re-decorates filenames through `BuildBlobName`; prepends blob prefix directly
- **IAsyncDisposable crash on exit** — `App.xaml.cs` now tries `DisposeAsync()` before falling back to `IDisposable.Dispose()`, fixing `ServerModeService` shutdown error
- **Edit server "already exists"** — duplicate-name check moved into the add-new branch only, unblocking edits of existing servers
- **Azure Blob hostname normalization** — strips `.blob.core.windows.net` suffix from account name input

---

## [0.78.6] — 2026-03-13

**Build 282.** Post-release feature expansion and query plan overhaul.

### Added
- **Live Index Health dashboard** (`liveindexes`) — missing index count stat card, high-impact missing indexes grid, indexes with >30% fragmentation, unused index candidates
- **Backup Health dashboard** (`backuphealth`) — databases without a full backup in 7 days, databases without a log backup in 1 hour, last full backup per database, recent backup history grid
- **Live Query Stats dashboard** (`livequerystats`) — plan cache hit ratio, plan count, top queries by CPU / logical reads / duration
- **Live Jobs dashboard** (`livejobs`) — currently running jobs count, failed jobs in last 24 hours, running job detail grid, failure history, all-jobs status grid
- **Live TempDB dashboard** (`livetempdb`) — used MB stat card, version store MB, long-running transaction count, per-file usage, top session consumers, long-transaction detail
- **Locking Waits % stat card** added to Live Wait Stats dashboard — `LCK%` waits as a percentage of total waits, with 10% / 30% colour thresholds
- **Vulnerability Assessment page** — dedicated page for SQL Server security assessment results
- **Query Plan V2 detail pane** — replaces CSS-only tooltip; single shared `position:absolute` pane per canvas at `top:8px; right:8px`; hover-interactable; full object path (database.schema.table), `EstimateExecutions`, individual cost components, predicate text, and warnings
- **Query Plan V2 — root node shows 100%** — the leftmost operator always displays 100.0% cumulative cost regardless of floating-point rounding
- **Query Plan V2 — Copy button** — `fa-solid fa-copy` button in the pane header copies the node details to the clipboard; icon flips to `fa-check` for 1.8 s on success
- **Query Plan V2 — fade on exit** — pane fades out over 1.5 s after the cursor leaves the node; hovering over the pane cancels the fade and restores full opacity
- **Query Plan V2 — extended XML fields** — `EstimateExecutions`, `ObjectDb`, `ObjectSchema`, and `Predicate` extracted by `ExecutionPlanParser` and surfaced in the detail pane
- **Performance Monitor — execution plan viewer** — `query_plan_xml` column in the Expensive Queries grid now shows the plan-badge icon and opens the Query Plan V2 viewer on click (extends `DynamicPanel` candidate-column detection to `query_plan_xml`, `query_plan`, `plan_xml`)
- **Cancellable dashboard loads** — `DynamicDashboard` now uses a `CancellationTokenSource` pattern (`StartLoad()` / `CancelLoad()`); switching servers or triggering a refresh cancels any in-flight queries
- **Cancel button in loading bar** — `fa-solid fa-xmark` button in the dashboard loading indicator allows the user to abort the current load

### Fixed
- `SessionDataService` — broken brace structure left by a partial refactor caused `CS1501` / `CS1513` compile errors; replaced with a clean ternary connection-factory pattern

---

## [1.0.0] — 2026-02-24

**First public production release.** Build 104.

### Added
- **Interactive execution plan viewer** — graphical SQL Server execution plan rendering with node-level cost tooltips, powered by `html-query-plan`
- **Query Plan Modal** — click any query row with a cached plan badge (📋) to open the visual plan in a full-screen overlay
- **Full Audit page** (`Ctrl+4`) — comprehensive deep-dive covering configuration review, security assessment, backup verification, and index fragmentation
- **Quick Check** (`Ctrl+Q`) — instant health snapshot with configurable severity filtering (Critical / Warning / Info)
- **Blocking chain analysis** — real-time blocking tree with lead blocker identification
- **Wait event statistics** — historical wait categories with trend charts
- **Long query detection** — configurable threshold with query text and duration details
- **Dashboard Editor** (`Ctrl+E`) — in-app JSON editor for customising panel layouts without restarting
- **10 UI themes** — switchable at runtime via the theme selector
- **Keyboard shortcut system** — `Ctrl+1–9` for dashboards, `?` for help overlay, `Esc` to close modals
- **Panel maximise / full-screen** — expand any panel to fill the window
- **Delta-fetch for time-series** — subsequent refreshes only retrieve new data points
- **SQLite WAL-mode cache** — offline resilience; panels serve stale data when SQL Server is unreachable
- **Scheduled SQLite maintenance** — automatic VACUUM and OPTIMIZE every 4 hours; integrity check every 6 runs
- **Two-tier query throttle** — separate semaphore limits for heavy and light queries
- **Rate limiter** — configurable max queries per minute with optional popup warning
- **Session idle detection** — polling rate drops automatically when the application window is inactive
- **Memory pressure monitor** — background service that alerts and optionally evicts cache under high memory load
- **DPAPI credential encryption** — connection passwords encrypted at rest via Windows Data Protection API
- **MFA / Azure AD authentication** — modern auth support via `Azure.Identity` (`DefaultAzureCredential`)
- **Audit log** — JSONL-format query execution and user action log, 90-day configurable retention
- **Auto-update check** — notifies when a newer GitHub release is available
- **Automated SQLWATCH deployment** — deploy the SQLWATCH dacpac to a new server directly from the app
- **Multi-server support** — add unlimited server connections; switch via instance dropdown or "All Instances" aggregate view
- **Repository dashboard** — status card for every monitored server on one screen
- **Toast notification system** — non-blocking feedback for background operations
- **Serilog structured logging** — 30-day rolling file logs with configurable verbosity per namespace

### Changed
- Dashboard configuration moved to `dashboard-config.json` (fully editable, hot-reloaded on save)
- Query executor now streams results using `Utf8JsonWriter` to reduce peak memory during large fetches
- Row reading refactored to use `ArrayPool<T>` — eliminates per-row allocations on hot paths
- Cache writes use per-query locks instead of a global lock, reducing write contention
- Server GC + concurrent GC enabled in `runtimeconfig.template.json` for optimal throughput

### Security
- All user-supplied query parameters use `SqlParameter` — no string interpolation in SQL paths
- Connection strings with `enc:` prefix are decrypted at runtime; plain-text passwords are warned against in the UI
- `TrustServerCertificate` defaults to `true` for ease of first use; UI surfaces a warning and a toggle

---

## [0.9.0] — 2025-12-01

### Added
- **CachingQueryExecutor** — wraps the base executor with transparent SQLite read-through / write-behind caching
- **CacheStateTracker** — tracks per-panel cache freshness and surfaces stale-data indicators in the UI
- **CacheEvictionService** — background service that enforces `MaxCacheSizeBytes` and `CacheEvictionHours` limits
- **DynamicDashboard / DynamicPanel** — generic panel renderer driven entirely by `dashboard-config.json`
- **StatCard, BarGauge, DeltaStatCard** — new panel types for KPI-style displays
- **TimeSeriesChart** — ApexCharts-based panel with configurable colour thresholds
- **DataGrid** — sortable, filterable grid panel with export-to-CSV

### Changed
- Navigation restructured into collapsible sidebar
- Dashboard toolbar added with instance selector, refresh controls, and theme picker

---

## [0.8.0] — 2025-09-15

### Added
- **Health check framework** — configurable SQL checks with threshold-based pass/warn/fail evaluation
- **Checks page** — results table with severity colouring and drill-down details
- **Bulk-edit checks** — update thresholds for multiple checks at once
- **AlertingService** — evaluates check results and raises UI alerts on threshold breaches
- **DiagnosticScriptRunner** — executes bundled SQL diagnostic scripts (sp_Blitz, sp_triage, checklists)

### Changed
- `QueryExecutor` made injectable; all callers now use the `IDbConnectionFactory` abstraction

---

## [0.7.0] — 2025-07-01

### Added
- **Sessions page** — active session list with session bubble visualisation
- **SessionBubbleView** — colour-coded session map grouped by wait type
- **SessionDetailPanel** — per-session detail with query text, wait info, and kill action
- **Live Monitor dashboard** — combined sessions + top queries + wait stats view
- **ConnectionDialog** — server connection setup with test-connection flow
- **CredentialProtector** — DPAPI-based encryption/decryption for stored passwords

---

## [0.6.0] — 2025-04-15

### Added
- Initial WPF + Blazor WebView shell
- `QueryExecutor` with async SQL Server connectivity
- `DashboardConfigService` — loads and caches `dashboard-config.json` with O(1) query lookup
- `AutoRefreshService` — timer-based panel refresh with configurable interval
- `ConnectionManager` — in-memory server connection registry
- Serilog wired to file sink (`logs/app-YYYYMMDD.log`)
- `appsettings.json` configuration loading
- Dark theme baseline CSS

---

## [0.5.0] — 2025-01-20

**WPF shell with embedded SQL scripts and a proper connection manager.**

The PowerShell wrapper was outgrown. Moved to a proper .NET 8 WPF application hosting a simple WinForms-style
grid. SQL scripts are compiled as embedded resources. First version where a non-DBA could plausibly run it.

### Added
- WPF window with DataGrid result display
- Hardcoded set of embedded SQL health scripts (blocking, top CPU, missing indexes, wait stats)
- Server picker dropdown — remembers last used connection in `appsettings.json`
- "Run All" button executes each script in sequence and tabs the results
- Copy-to-clipboard on grid selection
- Basic error surface: red status bar on SQL connection failure

### Changed
- Connection credentials moved out of the script body into app config
- Scripts no longer need editing before running — server name is entered once in the UI

---

## [0.4.0] — 2024-08-10

**Dynamic script folders — drop a `.sql` file in, it appears in the menu.**

Scripts outgrew the single file. Introduced a `scripts/` folder convention: any `.sql` file placed there
shows up in the PowerShell menu automatically. Categories driven by filename prefix (`blocking_`, `memory_`, etc.).
Shared by the team via a network share for the first time.

### Added
- Script discovery from a configurable `$ScriptsFolder` path (local or UNC)
- Category grouping by filename prefix in the menu
- `--server` and `--database` CLI parameters so scripts can be called from SSMS external tools
- Basic HTML report export (`Export-HtmlReport`) — opens in the default browser
- `config.json` for connection defaults (replaces hardcoded variables at top of script)

### Changed
- Parameterised all scripts — `$ServerName` / `$DatabaseName` injected at runtime, no per-script editing required
- Output now shows elapsed time per script

---

## [0.3.0] — 2023-05-14

**PowerShell rewrite — menus, colours, and shareable scripts.**

The `.sql`-in-a-bat file approach hit its ceiling. Rewrote as a PowerShell `.ps1` leveraging
`Invoke-Sqlcmd`. First version shared with colleagues; ran from a USB stick at client sites.

### Added
- Interactive numbered menu: choose a health check to run
- Colour-coded output (`Write-Host` with `-ForegroundColor`) — red for blocking, yellow for warnings
- `Test-Connection` pre-check before attempting SQL queries
- Blocking chain output with lead-blocker identification
- Top-10 queries by CPU, by reads, by duration
- Wait statistics summary with category grouping
- Missing index recommendations from `sys.dm_db_missing_index_details`
- `.\healthcheck.ps1 -Server MYSERVER -Quiet` for unattended CSV output

### Changed
- Moved from `sqlcmd.exe` subprocess calls to native `Invoke-Sqlcmd`
- All queries parameterised — no string concatenation with server/db names

---

## [0.2.0] — 2021-11-03

**Batch file upgraded — multiple queries, basic formatting, `sqlcmd` modes.**

Still a `.bat` / `.sql` pair, but grown past a single query. Introduced `sqlcmd` variables so the
server name could be passed on the command line. Shared internally as an attachment to a wiki page.

### Added
- Five separate named queries: blocking sessions, top CPU, long-running queries, missing indexes, last backup status
- `sqlcmd -v Server=$(SERVER)` variable substitution — server name no longer hardcoded in the file
- `-W` flag strips trailing whitespace from output
- `-s","` CSV mode option for piping results into Excel
- Simple separator headers between query sections (`--- BLOCKING ---`, `--- TOP CPU ---`)

### Changed
- Moved from a single monolithic query to separate named sections
- Output redirected to timestamped log file (`results_YYYYMMDD_HHMMSS.txt`) in addition to console

---

## [0.1.0] — 2019-06-01

**In the beginning there was a `.sql` file and a batch script to run it.**

A single `health_check.sql` dropped in a shared folder, wrapped in `run.bat` that called `sqlcmd.exe`.
Ran on one server. Results printed to the console window and vanished when you closed it. The server
name was hardcoded on line 3 of the batch file. It worked. It was enough. For a while.

These were never trivial scripts. From day one the queries drew on `sys.dm_exec_requests`,
`sys.dm_os_wait_stats`, `sys.dm_db_missing_index_details`, `sys.dm_exec_query_stats`, and the
full sp_Blitz and sp_triage community scripts. A thousand lines of SQL that had been refined through
years of client engagements — the friction was never the diagnostics, it was the ceremony of running them.

### Added
- `health_check.sql` — ~1 200 lines covering: blocking chains (lead blocker + waiters), top-25 queries by CPU / logical reads / duration, wait stats with category mapping, missing index recommendations with impact score, unused index candidates, last backup per database (full + log), VLF counts, auto-growth events, database file free space, SQL Agent job failures (last 24 h), and a server configuration review (MAXDOP, cost threshold, memory settings, instant file initialisation)
- `sp_triage.sql` and `sp_Blitz.sql` — community scripts included verbatim; run automatically as part of the full-check sequence
- `run.bat` — calls `sqlcmd.exe -S MYSERVER -d master -i health_check.sql -o results_<timestamp>.txt`; server name set once at the top of the file
- Output to both console and a timestamped results file so findings survived closing the window

---



