---
layout: default
title: SQLTriage - Minimum-Privilege SQL Login
description: How to grant SQLTriage the least permissions it needs, by feature. Avoids the sysadmin-by-default shortcut that creates an audit finding on day one.
---
<!-- In the name of God, the Merciful, the Compassionate -->
<!-- Bismillah ar-Rahman ar-Raheem -->

# Minimum-Privilege SQL Login for SQLTriage

**Verified on** 2026-09-26 against SQLTriage dev `2dbc839`. On SQL Server 2017 (14.0.2130.4) and SQL Server 2022 (16.0.4275.2), notes marked (measured) were read one permission at a time, with test logins that each hold one of these grants or none, some with a DENY. On SQL Server 2025 (17.0.1135.8), a test login holding exactly the server grants below except `ALTER TRACE`, and no database users, was measured as a set. Notes without (measured) are read from SQLTriage's code and documentation. The optional grants and the four sections after them were measured on SQL Server 2025 (17.0.1135.8) on 2026-09-28, and on SQL Server 2017 and 2022 on 2026-09-29, except where a note names fewer versions. The optional grants were measured with one test login per grant, and the error-log and data-purity sections with the minimum-grant login alone, all against the checks and alerts of corpus `4bf4d20f` and dev `2dbc839`. The error-log section, the weak-password note and the data-purity section were measured again on 2026-10-08, with test logins that each hold one grant set, against the checks of corpus `b51be319` and SQLTriage's error-log alerts as changed on that date. On 2026-10-15, against SQLTriage dev `2bc4d72`, `ALTER TRACE` joined the grants below, and a test login holding exactly the server grants below, built from this page's script, was measured as a set on SQL Server 2017 (14.0.2130.4) and SQL Server 2022 (16.0.4275.2).

## Rationale

Granting `sysadmin` to a monitoring account is a common first-install shortcut, and it creates an audit finding on day one. A least-privilege account limits the damage if its credentials leak, and it shows auditors that the tool follows the principle it checks for.

## Permissions by Feature

| Feature | Required Permission | Scope |
|---|---|---|
| Core DMV polling (sessions, waits, blocking) | `VIEW SERVER STATE` | Server |
| The list of databases (13 alerts read it) | `VIEW ANY DATABASE` | Server |
| Object and index metadata, database files, offline databases | `VIEW ANY DEFINITION` | Server |
| File-growth alerts and the file-growth dashboard panel (read the default trace), and the server-side trace checks (read `sys.traces`) | `ALTER TRACE` | Server |
| Connection authentication | `CONNECT SQL` | Server |
| Per-database alerts (data, log and filegroup space, VLF count, compression, public role permissions) | A user in each database SQLTriage should read | Per database |
| Backup history (`msdb.dbo.backupset`) | No extra grant: `public` can read it | msdb |
| SQL Agent and Database Mail settings (optional) | `SELECT` on the msdb tables listed under **Optional grants SQLTriage can use** below, and `EXECUTE` on `msdb.dbo.agent_datetime` | msdb |
| Wait stats (`dm_os_wait_stats`) | `VIEW SERVER STATE` | Server |
| Linked-server inspection (`sys.servers`, `sys.linked_logins`) | `VIEW ANY DEFINITION` (`sys.servers` needs no grant) | Server |
| HADR / Availability Group state (the `sys.dm_hadr_*` views) | `VIEW SERVER STATE` | Server |
| Own impact: at least how much of SQL Server's CPU SQLTriage itself uses, per server, per hour (reads SQLTriage's own sessions and its statements in the plan cache; creates nothing on the server) | `VIEW SERVER STATE`. On SQL Server 2022 and later, `VIEW SERVER PERFORMANCE STATE` and `VIEW SERVER SECURITY STATE` together also work. Without them, each hour says "not measured" with the permission it needs | Server |
| Audit inspection (`sys.server_audits`, `sys.server_audit_specifications`) | No extra grant: the set above sees them. `CONTROL SERVER` is not needed | Server |
| Historical dashboards from an existing SQLWATCH or PerformanceMonitor database (optional) | Read access to that database, only if one is installed (not measured here) | Per database |
| Reading rows from your application tables | None. SQLTriage reads table rows only in a SQLWATCH or PerformanceMonitor database, and only if one is installed (row above) | N/A |

## T-SQL: Create the Monitoring Account

A SQL login needs the server to allow SQL Server authentication (mixed mode). If it allows Windows authentication only, use a domain account instead.

```sql
-- Least-privilege login for SQLTriage monitoring
-- Replace {{strong-password}} with a strong password before running.
CREATE LOGIN [sqltriage_monitor] WITH PASSWORD = '{{strong-password}}';

-- Server-level grants (minimum for DMV polling, metadata, and connection)
GRANT VIEW SERVER STATE    TO [sqltriage_monitor];
GRANT VIEW ANY DATABASE    TO [sqltriage_monitor];
GRANT VIEW ANY DEFINITION  TO [sqltriage_monitor];
-- Reads the default trace (the file-growth alerts) and the list of running traces.
-- It also lets the login create, start and stop its own traces.
GRANT ALTER TRACE          TO [sqltriage_monitor];
GRANT CONNECT SQL          TO [sqltriage_monitor];

-- A user in each database SQLTriage should read.
-- Six per-database alerts read only the databases the login can enter.
-- Run this for each user database you want them to cover.
USE [YourDatabase];
CREATE USER [sqltriage_monitor] FOR LOGIN [sqltriage_monitor];
GO

-- Backup history needs no extra grant: public can read msdb.dbo.backupset.
-- db_backupoperator is not needed. It lets a login take backups, and it does not add that read.

-- Not recommended: sysadmin also works, and it is the audit finding this page exists to avoid.
-- ALTER SERVER ROLE [sysadmin] ADD MEMBER [sqltriage_monitor];
```

## Notes

- **Seeing every database.** `VIEW ANY DEFINITION` already covers `VIEW ANY DATABASE`, and `public` holds `VIEW ANY DATABASE` by default (read from SQL Server's permission catalog on SQL Server 2017 and 2022). The explicit grant above makes the need visible. What breaks it is a `DENY VIEW ANY DATABASE` on the login or on `public`. A DENY overrides both grants. Revoking `public`'s grant also breaks it for a login that has neither its own `VIEW ANY DATABASE` grant nor `VIEW ANY DEFINITION`. When the login cannot see every database, the 13 alerts that read the list of databases show Unknown and name the missing permission.
- **Per-database access.** Six alerts read only the databases the login can enter: data, log and filegroup space, VLF count, compression success rate, and public role permissions. With a user in some databases, the reading covers those databases and the system databases every login can enter (master, tempdb and msdb). With a user in none, they show Unknown. As an alternative to a user per database, `GRANT CONNECT ANY DATABASE TO [sqltriage_monitor];` let a test login enter every user database on SQL Server 2017, 2022 and 2025 (measured).
- **Offline databases.** `VIEW ANY DEFINITION` lets the offline-database alert see an offline database on a SQL Server version that hides that database's row from the login. Microsoft documents that behaviour. On SQL Server 2025 the row stayed visible with `VIEW ANY DATABASE` alone (measured).
- **Backup history** comes from `msdb.dbo.backupset`, which `public` can read. A login with no user in `msdb` read it on SQL Server 2017 and 2022 (measured). `db_backupoperator` holds BACKUP DATABASE, BACKUP LOG and CHECKPOINT. It lets a login take backups, and SQLTriage does not need that.
- **`VIEW DATABASE STATE` is not needed.** `VIEW SERVER STATE` covers it in every database (SQL Server's permission hierarchy, read from `sys.fn_builtin_permissions` on SQL Server 2017 and 2022).
- **Test Connection checks this for you.** On the **Servers** page, a successful connection test lists each of these permissions the login lacks and what that affects. It also lists each optional grant below that the login does not hold, and what SQLTriage cannot fully assess without it. That line is information: it does not change the test result. None of this is checked on Azure SQL Database.
- **Audit inspection.** SQL Server does not refuse a login that cannot see audits. It returns no rows. On SQL Server 2025 the set above saw every server audit and audit specification that `sysadmin` saw (measured). Several audit checks, such as SQLT-GAPFIL-00230, use `VIEW ANY DEFINITION` to tell "no audit configured" from "cannot see the audits". For those checks, a test login without it got "Coverage unknown" instead of a result, and a test login with it got the same result as `sysadmin`. The check that counts running audits reads a server state view instead, so it needs `VIEW SERVER STATE`, which the set above also grants (measured on SQL Server 2017 and 2022).
- **The health checks are read-only.** A health-check audit, a scheduled scan and a connection test do not write. The write paths are separate, opt-in pages an operator opens and acts on: server configuration Apply, Best Practice scripts, remediation, Extended Events sessions, index create from the plan viewer, starting, stopping, enabling or disabling SQL Agent jobs (the Agent Job Timeline page and a dashboard's run-job action), a dashboard panel's action cell, running T-SQL on the Query Executor page, scheduled SQL tasks and the Ola Hallengren deploy on the Scheduled Tasks page, killing a session on the Sessions page, and Full Diagnostics, which installs helper procedures and result tables in master. A scheduled SQL task runs later, unattended, and runs only the T-SQL an Admin saved in it. A login with only the grants on this page holds ALTER TRACE, which lets it create, start and stop traces, and none of ALTER SETTINGS, ALTER ANY EVENT SESSION, ALTER ANY DATABASE, or CREATE TABLE in master or msdb (with ALTER TRACE: measured on SQL Server 2017 and 2022 on 2026-10-15; the set without ALTER TRACE was also measured on SQL Server 2025). None of the test logins on SQL Server 2017 and 2022 that held only grants from the set above (some with a DENY) could run msdb's `sp_start_job` or `sp_update_job`, or held `ALTER ANY CONNECTION`, which killing a session needs (measured). The two optional msdb grants below add none of these (measured on SQL Server 2017, 2022 and 2025; `sp_update_job` and `ALTER ANY CONNECTION` were not re-measured for them).
- **`ALTER TRACE`.** SQLTriage's three file-growth alerts (Data File Auto-Growth, Log File Auto-Growth and TempDB Auto-Growth) read the default trace, which SQL Server keeps running unless an administrator turns it off. Five audit checks read the list of running traces. The Database Health dashboard's file-growth panel reads the default trace too. Without `ALTER TRACE`, SQL Server refuses those reads (measured on SQL Server 2017 and 2022), and SQLTriage shows the three alerts as Unknown, with a reason naming `ALTER TRACE`, never as "no growth" (read from SQLTriage's code). `ALTER TRACE` also lets the login create, start and stop its own traces, which is how SQL Server Profiler runs (Microsoft Learn: "To run SQL Server Profiler, users must be granted the ALTER TRACE permission."). A trace can record query text, and Microsoft Learn notes that query text captured by SQL Trace can contain sensitive information. SQLTriage's checks and alerts never start or stop a trace. If you leave this grant out, Test Connection lists it as missing, and everything except these alerts, checks and that panel works.
- **Linked-server inspection.** Any login can read `sys.servers`. `sys.linked_logins` returns rows only to a login with `VIEW ANY DEFINITION`. A login with `VIEW SERVER STATE` but not `VIEW ANY DEFINITION` saw none of them and got no error (measured on SQL Server 2017 and 2022). With the set above, a test login saw every row on SQL Server 2025 (measured).
- **HADR / AG state.** Without `VIEW SERVER STATE`, SQL Server refuses the `sys.dm_hadr_*` views. With it, they answer (measured on SQL Server 2017 and 2022, where HADR is off). With the set above, a test login saw every availability group, replica and replica state that `sysadmin` saw (measured on SQL Server 2025).
- **Query text.** The session, blocking and plan views read query text and plans from SQL Server's own views. Query text can contain literal values that users typed into their queries.
- **Other sessions.** Without `VIEW SERVER STATE`, SQL Server shows the login only its own session and hides the server's event sessions. Four alerts then show Unknown and name the missing permission. Three of them watch blocking and long-running queries. The fourth watches the failed-login event session. On SQL Server 2022 and later, grant `VIEW SERVER STATE` itself: a login that holds only `VIEW SERVER PERFORMANCE STATE` also shows Unknown on these alerts. Test Connection says so when a login holds `VIEW SERVER PERFORMANCE STATE` without `VIEW SERVER STATE` (read from SQLTriage's code). This does not change these alerts on Azure SQL Database.
- **Dedicated login per environment.** Use a separate `sqltriage_monitor` login for each monitored environment (dev, staging, production). This limits the impact of a credential leak to a single environment.
- **Rotate the password** on your organisation's schedule, and at once if it may have been exposed. SQLTriage stores the password encrypted (AES-256-GCM, with the key protected by Windows DPAPI). To rotate it, change the password on the SQL Server, then edit the connection on the **Servers** page.
- **Windows Authentication alternative.** Grant the same permissions to a domain service account instead of a SQL login. There is then no password for you to rotate.

## Optional grants SQLTriage can use

SQLTriage does not need these grants. Each one lets it assess settings in `msdb` that the grants above cannot read. Without them, the connection test result does not change, and Test Connection lists each one as optional and not held. Measured on SQL Server 2025 (17.0.1135.8) on 2026-09-28, and on SQL Server 2017 (14.0.2130.4) and SQL Server 2022 (16.0.4275.2) on 2026-09-29.

- **SQL Agent settings:** `SELECT` on 12 SQL Agent tables and views in `msdb`, and `EXECUTE` on one date function, `msdb.dbo.agent_datetime`. This switches on the checks and alerts that read jobs, job history, job steps, schedules, Agent alerts, operators and maintenance plans.
- **Database Mail settings:** `SELECT` on `msdb.dbo.sysmail_profile`, `sysmail_account` and `sysmail_profileaccount`. This switches on the check and the alert that read the Database Mail configuration.

Both need a user for the login in `msdb`. The script creates it once, and either part can be run alone.

```sql
-- Optional: lets SQLTriage assess SQL Agent and Database Mail settings.
-- Neither part is needed for monitoring. Run the part you want.
USE [msdb];
-- A user for the login in msdb. Skip this line if the login already has one.
CREATE USER [sqltriage_monitor] FOR LOGIN [sqltriage_monitor];
GO

-- SQL Agent settings
USE [msdb];
GRANT SELECT  ON dbo.sysalerts          TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysjobactivity     TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysjobhistory      TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysjobs            TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysjobschedules    TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysjobsteps        TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysmaintplan_plans TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysnotifications   TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysoperators       TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysproxylogin      TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysschedules       TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysssispackages    TO [sqltriage_monitor];
GRANT EXECUTE ON dbo.agent_datetime     TO [sqltriage_monitor];
GO

-- Database Mail settings
USE [msdb];
GRANT SELECT  ON dbo.sysmail_profile        TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysmail_account        TO [sqltriage_monitor];
GRANT SELECT  ON dbo.sysmail_profileaccount TO [sqltriage_monitor];
GO
```

- **What they let the login do.** These grants are `SELECT` on the listed tables and `EXECUTE` on one date function. Neither grant adds any of the 11 write permissions checked: `ALTER SETTINGS`, `ALTER ANY EVENT SESSION`, `ALTER ANY DATABASE`, `ALTER TRACE`, `ALTER ANY LOGIN`, `ALTER ANY SERVER ROLE`, `CREATE TABLE` in master, msdb or model, and `EXECUTE` on msdb's `sp_start_job` and `sp_send_dbmail`: a test login holding either grant, and not `ALTER TRACE`, held none of them (measured on SQL Server 2017, 2022 and 2025). The SQL Agent grant reads job-step command text (`msdb.dbo.sysjobsteps`), which can contain whatever an administrator typed into a job step, including passwords.
- **What they switch on.** The SQL Agent grant switched on 32 SQL Agent statements in SQLTriage's checks and alerts, and the Database Mail grant switched on 2 Database Mail statements. Each then read what `sysadmin` read (checks as of corpus `4bf4d20f`, measured on SQL Server 2017 and 2025). On SQL Server 2022, 30 of the 32 SQL Agent statements and both Database Mail statements read what `sysadmin` read. The other two SQL Agent statements each returned one fewer: a count of job completions in the last five minutes, and a count of moments in the last 14 days when two or more jobs started together. The instance was finishing jobs every minute while they ran. The grants do not cover three more reads. SQLTriage's mail-delivery view also reads mail history (`sysmail_allitems`, `sysmail_event_log`, `sysmail_principalprofile`, `sysmail_server`). The access-surface collector reads Agent proxies (`sysproxies`). The dashboard's All Jobs panel also reads `syscategories`. These read tables the grants do not name, so they still report that they could not read (read from the code, not measured).
- **`db_datareader` in msdb, with the same `EXECUTE` on `msdb.dbo.agent_datetime`, also works.** It reads every table and view in msdb (145 tables and 79 views on the SQL Server 2025 test instance). That includes Database Mail message bodies and attachments (`sysmail_mailitems`, `sysmail_attachments`), job-step logs (`sysjobstepslogs`) and cached credentials (`syscachedcredentials`).
- **The built-in roles are not a substitute.** `SQLAgentReaderRole` switched on none of these checks. `SQLAgentOperatorRole` switched on only the alert and operator checks (17 of 32). `DatabaseMailUserRole` switched on neither mail check. Each adds a power the grants above do not: the Agent roles can run msdb's `sp_start_job`, and `DatabaseMailUserRole` can send mail with `sp_send_dbmail` (measured on SQL Server 2017, 2022 and 2025).

## No grant needed: the error log

No extra grant is needed to read the error log through SQL Server's documented procedure `sys.sp_readerrorlog`. A test login with only the grants above read the log list and a filtered search through the log, and got the same rows as `sysadmin` (measured on SQL Server 2017, 2022 and 2025; a full-log comparison was not made). The procedure accepts `VIEW SERVER STATE`, which the set above grants (read from the procedure's definition on SQL Server 2017, 2022 and 2025). On SQL Server 2022 and 2025 it also accepts `VIEW ANY ERROR LOG` (read from the procedure's definition), a permission that does not exist on SQL Server 2017.

Three of SQLTriage's four error-log checks use these documented procedures when the login is not `sysadmin`. Error-log retention and error-log size read the list of logs through `sys.sp_enumerrorlogs`. Critical events in the error log searches the log through `sys.sp_readerrorlog`. With `VIEW SERVER STATE`, which the set above grants, each gave the same result as `sysadmin` (measured on SQL Server 2017, 2022 and 2025). A login without `VIEW SERVER STATE` gets "Coverage unknown" from them, not a clean result (measured). The fourth, the known engine error watchlist (`SQLT-VA-ERRORLOG-KNOWN-ERROR-WATCHLIST`), reads the log only as `sysadmin`. For any other login it reports "Coverage unknown" instead of a result (read from the check's code).

SQLTriage's three error-log alerts (high-severity errors, fatal errors and failed logins) also use this procedure when the login cannot run `xp_readerrorlog`. SQL Server refuses `xp_readerrorlog` to a login with only the grants above (measured). With `VIEW SERVER STATE`, which the set above grants, the alerts counted the same log lines as `sysadmin` wherever SQL Server had written the log in time order (measured on SQL Server 2017, 2022 and 2025). SQL Server sometimes writes lines out of time order, for example under memory pressure. There, a count can differ from `sysadmin`'s near the edge of the alert's five-minute window: by up to 8 lines in the windows measured, most often by one (measured on SQL Server 2022 and 2025). The failed-login alert reads every failed-login line in the current error log each time it runs. On a 16.6 MB log holding 27,302 such lines, that read took about 4 seconds (measured on SQL Server 2022). A login without `VIEW SERVER STATE` is refused the read (measured), and SQLTriage then shows these three alerts as Unknown (read from SQLTriage's code). A login that holds only `VIEW SERVER PERFORMANCE STATE` is refused too, and a login that holds only `VIEW ANY ERROR LOG` reads the log (measured on SQL Server 2022 and 2025 on 2026-10-16). Test Connection says so when a login holds `VIEW SERVER PERFORMANCE STATE` without `VIEW SERVER STATE` or `VIEW ANY ERROR LOG` (read from SQLTriage's code).

## Grants that work, and SQLTriage does not ask for them

Each of these switched on a read the grants above cannot make, and each gives the login more than SQLTriage needs. This page does not recommend them.

- **`VIEW ANY CRYPTOGRAPHICALLY SECURED DEFINITION`.** This permission exists from SQL Server 2022 (Microsoft Learn); measured on SQL Server 2022 and 2025. It let a test login read every SQL login's password hash, as `sysadmin` does. On SQL Server 2017 this permission does not exist. There, a test login with `CONTROL SERVER` read every password hash and the minimum set read none (measured). A password hash can be attacked offline. The weak-password check (`SQLT-CUSTOM-WEAK-SQL-PASSWORD`) tests passwords against these hashes. With the grants above plus this permission, it gave the same result as `sysadmin` (measured on SQL Server 2025). With the grants above alone, SQL Server shows the login no password hashes, and the check reports "Coverage unknown" instead of a result (measured on SQL Server 2025).
- **`securityadmin`.** Of the grants measured, it is the only one short of `sysadmin` that ran `sp_validatelogins`, which the check for Windows logins that no longer exist runs. `CONTROL SERVER` and `ALTER ANY LOGIN` were refused (measured on SQL Server 2017, 2022 and 2025). Microsoft Learn says to treat `securityadmin` as equivalent to `sysadmin`.
- **`sysadmin`, for three registry values:** the SQL Server Browser service account, the power-plan policy key and `SystemRoot` (`xp_regread`, `xp_instance_regread`). On SQL Server 2017, 2022 and 2025, the minimum set and `CONTROL SERVER` were refused all three, and `sysadmin` was not refused them (measured). For the power-plan policy key, `sysadmin`'s read returned no value on all three instances. SQL Server lets any login read some registry keys and refuses others. Every non-sysadmin test login read the login mode, the page file setting and the active power plan, and was refused the SQL Server Browser service account (measured on SQL Server 2017 and 2022). That power plan was the fallback key. The power-plan check reads the policy key, which SQL Server refused to every non-sysadmin test login on SQL Server 2017 and 2022 as well (measured 2026-09-26). A check that needs a refused key, such as the one that compares the Browser and Database Engine service accounts, cannot assess. On SQL Server 2025, the power-plan key every test login read was `SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes`. The power-plan check reads `SOFTWARE\Policies\Microsoft\Power\PowerSettings`, which SQL Server refused to every login except `sysadmin` (measured).

## The model database

One check reads the `model` database alone (`SQLT-BLITZ-TABLES-IN-THE-MODEL-DATABASE`), and a login with no user there cannot enter it. `CONNECT ANY DATABASE` (see **Per-database access** above) lets the login in, and so does a user in `model`. Both read the same objects as `sysadmin` (measured on SQL Server 2022 and 2025). On SQL Server 2017 both let the login into `model`, and the model check gave the same result as `sysadmin`, but each login saw 90 of the 96 objects `sysadmin` saw (measured). The cause was not measured. SQL Server copies a user in `model` into every database created afterwards.

## The data-purity check

The data-purity check (`SQLT-BPCHK-01470-DATABASES-NEED-DATA-PURITY-CHECK`) reads each user database's header with `DBCC DBINFO`. Under `sysadmin` it reads every user database. On SQL Server 2025, the grants above plus `CONNECT ANY DATABASE` (see **Per-database access** above) gave the same result as `sysadmin` (measured). On SQL Server 2017, SQL Server refused `DBCC DBINFO` on a user database to every test login that was not `sysadmin`, including one holding `VIEW SERVER STATE` (measured). On SQL Server 2022, a login that can enter the databases was not measured. When the check cannot read every user database, it reports "Coverage unknown" instead of a clean result (measured).
