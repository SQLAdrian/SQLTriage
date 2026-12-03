/* In the name of God, the Merciful, the Compassionate */

// ── lane minpriv-doc-errorlog-wrapper, 2026-10-08: the error-log alerts' wrapper branch, censused by STRUCTURE ──
//
// WHY. xp_readerrorlog refuses every non-sysadmin login measured (Msg 229 on .\OLD2017, .\NEW2022 and
// .\AG2, for logins holding VIEW SERVER STATE, VIEW ANY DEFINITION or neither), so the three
// error_log_scan alerts read Unknown for a login set up with the minimum-privilege guide.
// sys.sp_readerrorlog admits VIEW SERVER STATE. So each statement BuildErrorLogScanSql returns now
// branches: the old xp_readerrorlog read when the login may execute it, else sys.sp_readerrorlog.
//
// THE INVARIANT, for EVERY shipped alert whose queryMode is "error_log_scan" (enumerated from
// Config/alert-definitions.json, never hand-listed):
//  (i)   exactly one top-level IF, whose predicate is
//        HAS_PERMS_BY_NAME(N'master.sys.xp_readerrorlog', N'OBJECT', N'EXECUTE') = 1;
//  (ii)  exactly one xp_readerrorlog call, in the THEN block, and at least one sys.sp_readerrorlog
//        call, every one of them in the ELSE block (a rule over an empty set fails);
//  (iii) every sys.sp_readerrorlog call sits inside a TRY, and every TRY around it has a CATCH that is
//        exactly THROW; with no arguments. A refused login gets Msg 27219, the handler fails closed and
//        the alert reads Unknown. An empty CATCH returns a FALSE ZERO instead (PROVED on .\OLD2017 and
//  (iv)  every argument to either procedure is an integer, NULL, a variable or an N'...' literal
//        (xp_readerrorlog rejects varchar: the 2026-09-09 defect, ErrorLogScanUnicodeArgumentTests);
//  (v)   the ELSE block ends with the window filter, because sys.sp_readerrorlog takes no dates;
//  (vi)  each line counts once: only the FIRST wrapper read may insert straight into @r. Every later
//        read goes to a staging table variable, which reaches @r only through
//        INSERT INTO @r SELECT LogDate, ProcessInfo, [Text] FROM <staging> WHERE [Text] NOT LIKE
//        N'%<s>%' COLLATE Latin1_General_CI_AS [AND ...], one NOT LIKE per EARLIER search string <s>,
//        compared case-insensitively (the search itself is case-insensitive), and each staged read
//        reaches @r exactly once;
//  (vii) the sysadmin path is the pre-lane statement (error_log_fatal's final count excepted: lane
//        errorlog-fatal-predicate, 2026-10-09, changed it on purpose to the colon form): top-level statements [0] and [1], the THEN
//        block's single statement and the last top-level statement equal the pre-lane text's
//        fragments (parsed by the SAME parser, never a hand-typed copy), and between [1] and the IF only
//        in statement [0] the window argument of @f may differ from the pre-lane DATEADD(MINUTE,-5,GETDATE()),
//        and must be DATEADD(SECOND,-n,GETDATE()) with n = AlertCadence.LookbackSeconds of the alert's effective
//        frequency, read from the syntax tree; every other fragment of statement [0] stays pinned;
//  (viii) INV-EL8 (lane errorlog-census-completeness, 2026-10-09): for EVERY shipped error_log_scan
//        alert, every error-log line the statement's final count can count is read by the wrapper
//        (ELSE) branch from the SAME log the sysadmin (THEN) branch reads, and nothing in the wrapper
//        branch removes or changes a read line except the window filter. In short:
//        A. the final count's WHERE is split on OR into LIKE predicates on [Text], each LIKE pattern
//           expanded (classes first, then wildcards) into alternatives of literal segments; with no
//           WHERE the one alternative is the THEN block's xp_readerrorlog search strings. AMENDED ONCE
//           [Text] LIKE '<lit>' AND [Text] NOT LIKE '<lit>'. The NOT LIKE only narrows what that arm counts,
//           so B and C read the LIKE alone; it is refused when its pattern is computed, when the NOT holds
//           anything but one LIKE, and when it would remove the whole arm (every literal segment of one of its
//           alternatives is inside the LIKE's own text, so every counted line matches it);
//        B+C. every alternative is covered by a sys.sp_readerrorlog read of the same log number and log
//           type as the THEN read, each of whose searches is a case-insensitive substring of one of the
//           alternative's segments (a read with no search covers every line);
//        D. the ELSE block holds only table-variable declarations, INSERTs, DELETEs and THROW; the only
//           DELETEs are the closing window filter and a bare DELETE FROM <staging> placed after the
//           transfer of every read into that staging table before it.
//        Any shape it cannot read fails (a census that cannot read a count must not pass it). G05 of the
//        2026-10-08 gate (N'Severity: 2' -> N'Severity: 25') was the mutation every other rule let through.
//
// It reads the ScriptDom syntax tree (TSql160Parser via AlertQueryCensusSource.Parse), not characters.
// Every rule has a negative self-test below: a mutated statement must produce that rule's violation,
// so the census is shown to be able to say no. ErrorLogScanWrapperLiveTests proves the paths against
// real servers; the count equivalence of the two paths is the lane's probe harness, not a test here.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class ErrorLogScanWrapperCensusTests
    {
        private readonly ITestOutputHelper _out;
        public ErrorLogScanWrapperCensusTests(ITestOutputHelper output) => _out = output;

        internal const string ResultTable = "@r";
        internal const string WindowFilter = "DELETE FROM @r WHERE LogDate < @f OR LogDate > @t;";
        internal const string DedupeCollation = "Latin1_General_CI_AS";

        // The pre-lane statements. OldErrorLogSeverity and OldLogonFailure are byte for byte as they shipped at
        // evidence/minpriv-doc-errorlog-wrapper-2026-10-08/probe/candidate/<id>.old.sql). OldErrorLogFatal's
        // declarations and xp_readerrorlog insert are the f7b54fa7 text; its final count was changed on purpose by
        // lane errorlog-fatal-predicate (2026-10-09) from the colon-less 'severity 2[0-5]', which matched no line
        // SQL Server writes, to 'Severity: 2[0-5]' (evidence/errorlog-fatal-predicate-2026-10-09/). On 2026-10-26 lane
        // bundle-alert-windows changed it on purpose again (Q3, built on the recommended answer): the "Fatal" arm now
        // ([Text] LIKE '%Fatal%' AND [Text] NOT LIKE '%This is not fatal%').
        // Rule (vii) parses these with the same parser and compares fragments.
        internal const string OldErrorLogSeverity = "DECLARE @f DATETIME = DATEADD(MINUTE,-5,GETDATE()), @t DATETIME = GETDATE(); DECLARE @r TABLE(LogDate DATETIME, ProcessInfo NVARCHAR(50), [Text] NVARCHAR(MAX)); INSERT INTO @r EXEC xp_readerrorlog 0, 1, N'Severity:', NULL, @f, @t; SELECT COUNT(*) FROM @r WHERE [Text] LIKE '%Severity: 1[7-9]%' OR [Text] LIKE '%Severity: 2%'";
        internal const string OldErrorLogFatal = "DECLARE @f DATETIME = DATEADD(MINUTE,-5,GETDATE()), @t DATETIME = GETDATE(); DECLARE @r TABLE(LogDate DATETIME, ProcessInfo NVARCHAR(50), [Text] NVARCHAR(MAX)); INSERT INTO @r EXEC xp_readerrorlog 0, 1, NULL, NULL, @f, @t; SELECT COUNT(*) FROM @r WHERE ([Text] LIKE '%Fatal%' AND [Text] NOT LIKE '%This is not fatal%') OR [Text] LIKE '%Severity: 2[0-5]%'";
        internal const string OldLogonFailure = "DECLARE @f DATETIME = DATEADD(MINUTE,-5,GETDATE()), @t DATETIME = GETDATE(); DECLARE @r TABLE(LogDate DATETIME, ProcessInfo NVARCHAR(50), [Text] NVARCHAR(MAX)); INSERT INTO @r EXEC xp_readerrorlog 0, 1, N'Login failed', NULL, @f, @t; SELECT COUNT(*) FROM @r";

        /// <summary>The pinned pre-lane text of <paramref name="id"/>, or null when none is pinned. A new
        /// error_log_scan alert fails rule (vii) until its sysadmin text is pinned here.</summary>
        internal static string? OldText(string id) => id switch
        {
            "error_log_severity" => OldErrorLogSeverity,
            "error_log_fatal" => OldErrorLogFatal,
            "logon_failure" => OldLogonFailure,
            _ => null
        };

        /// <summary>The statement the evaluator runs for shipped alert <paramref name="id"/>: the product's own
        /// AlertEvaluationService.ExecutedTextFor (the window follows the alert's shipped frequency). For an id that
        /// does not ship, BuildErrorLogScanSql with a one-minute window (null when it maps no statement).</summary>
        internal static string? ShippedScanSql(string id)
        {
            var alert = AlertQueryCensusSource.Shipped().SingleOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
            return alert == null ? AlertEvaluationService.BuildErrorLogScanSql(id, 60) : AlertEvaluationService.ExecutedTextFor(alert);
        }

        /// <summary>The window, in seconds, shipped alert <paramref name="id"/> must read: AlertCadence.LookbackSeconds of
        /// its effective frequency (AlertEvaluationService.EventWindowSeconds). Null for an id that does not ship.</summary>
        internal static int? ShippedLookbackSeconds(string id)
        {
            var alert = AlertQueryCensusSource.Shipped().SingleOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
            return alert == null ? null : AlertCadence.LookbackSeconds(AlertEvaluationService.EffectiveFrequencySeconds(alert));
        }

        /// <summary>Every shipped alert the evaluator dispatches to ScanErrorLogAsync (its switch on
        /// queryMode is ordinal), disabled ones included: an operator can enable them.</summary>
        internal static List<string> ShippedErrorLogScanIds() =>
            AlertQueryCensusSource.Shipped()
                .Where(a => string.Equals(a.QueryMode, "error_log_scan", StringComparison.Ordinal))
                .Select(a => a.Id)
                .ToList();

        internal sealed class Report
        {
            public List<string> Violations = new();
            public int XpCalls;
            public int SpCalls;
            public int Reads;
            public int Transfers;
        }

        [Fact]
        public void EveryErrorLogScanAlert_readsTheLogByTheWrapperRules()
        {
            var ids = ShippedErrorLogScanIds();
            Assert.NotEmpty(ids);

            var violations = new List<string>();
            foreach (var id in ids)
            {
                var sql = ShippedScanSql(id);
                if (sql == null)
                {
                    violations.Add($"{id}: ships with queryMode error_log_scan but BuildErrorLogScanSql maps no statement");
                    continue;
                }
                var report = Census(id, sql, OldText(id), ShippedLookbackSeconds(id));
                _out.WriteLine($"{id}: xp_readerrorlog={report.XpCalls} sp_readerrorlog={report.SpCalls} wrapperReads={report.Reads} stagedTransfers={report.Transfers} violations={report.Violations.Count}");
                violations.AddRange(report.Violations);
            }
            _out.WriteLine($"ids censused: {ids.Count} ({string.Join(", ", ids)})");
            Assert.True(violations.Count == 0, string.Join("\n", violations));
        }

        /// <summary>Each rule must be able to say no. Every row mutates the SHIPPED statement once (the
        /// find must occur exactly once) and requires that rule's violation.</summary>
        [Theory]
        [InlineData("(i)", "logon_failure", "N'OBJECT', N'EXECUTE') = 1", "N'OBJECT', N'SELECT') = 1")]
        [InlineData("(ii)", "logon_failure", "EXEC sys.sp_readerrorlog 0, 1, N'Login failed'", "EXEC xp_readerrorlog 0, 1, N'Login failed'")]
        [InlineData("(ii)", "logon_failure", "BEGIN TRY INSERT INTO @r EXEC sys.sp_readerrorlog 0, 1, N'Login failed'; END TRY BEGIN CATCH THROW; END CATCH; ", "")]
        [InlineData("(iii)", "logon_failure", "BEGIN CATCH THROW; END CATCH", "BEGIN CATCH END CATCH")]
        [InlineData("(iii)", "error_log_fatal", "BEGIN TRY INSERT INTO @r EXEC sys.sp_readerrorlog 0, 1, N'Fatal';", "INSERT INTO @r EXEC sys.sp_readerrorlog 0, 1, N'Fatal'; BEGIN TRY")]
        [InlineData("(iv)", "error_log_severity", "EXEC sys.sp_readerrorlog 0, 1, N'Severity: 18'", "EXEC sys.sp_readerrorlog 0, 1, 'Severity: 18'")]
        [InlineData("(iv)", "logon_failure", "EXEC xp_readerrorlog 0, 1, N'Login failed'", "EXEC xp_readerrorlog 0, 1, 'Login failed'")]
        [InlineData("(v)", "logon_failure", "DELETE FROM @r WHERE LogDate < @f OR LogDate > @t;", "DELETE FROM @r WHERE LogDate < @f;")]
        [InlineData("(vi)", "error_log_fatal", " WHERE [Text] NOT LIKE N'%fatal%' COLLATE Latin1_General_CI_AS", "")]
        [InlineData("(vi)", "error_log_fatal", "INSERT INTO @r2 EXEC sys.sp_readerrorlog", "INSERT INTO @r EXEC sys.sp_readerrorlog")]
        [InlineData("(vi)", "error_log_fatal", "N'%fatal%' COLLATE Latin1_General_CI_AS", "N'%fatal%' COLLATE Latin1_General_CS_AS")]
        [InlineData("(vi)", "error_log_severity", " AND [Text] NOT LIKE N'%Severity: 19%' COLLATE Latin1_General_CI_AS", "")]
        [InlineData("(vii)", "logon_failure", "N'Login failed', NULL, @f, @t;", "N'Login failed', NULL, NULL, NULL;")]
        [InlineData("(vii)", "logon_failure", "IF HAS_PERMS_BY_NAME", "SET @f = DATEADD(MINUTE,-10,GETDATE()); IF HAS_PERMS_BY_NAME")]
        [InlineData("(vii)", "logon_failure", "DATEADD(SECOND,-960,GETDATE())", "DATEADD(SECOND,-300,GETDATE())")]          // bundle-alert-windows: a window that is not the lookback
        [InlineData("(vii)", "logon_failure", "DATEADD(SECOND,-960,GETDATE())", "DATEADD(MINUTE,-16,GETDATE())")]           // the same 960 s, but a unit swap
        [InlineData("(vii)", "error_log_severity", "DATEADD(SECOND,-3660,GETDATE())", "DATEADD(SECOND,-3660,SYSDATETIME())")] // not GETDATE-relative
        [InlineData("(vii)", "logon_failure", "@t DATETIME = GETDATE();", "@t DATETIME = DATEADD(SECOND,0,GETDATE());")]    // a second DATEADD in statement [0]
        [InlineData("(viii)", "error_log_fatal", "N'Severity: 2'", "N'Severity: 25'")]                          // errorlog-fatal-predicate: 20-24 counted, unread
        [InlineData("(viii)", "error_log_fatal", "N'Severity: 2'", "N'severity 2'")]                           // the pre-2026-10-09 defect itself
        [InlineData("(viii)", "error_log_fatal", "N'Fatal'", "N'Fatalx'")]                                     // the Fatal arm unread
        [InlineData("(viii)", "error_log_fatal", "EXEC sys.sp_readerrorlog 0, 1, N'Severity: 2'", "EXEC sys.sp_readerrorlog 1, 1, N'Severity: 2'")] // the previous log
        [InlineData("(viii)", "error_log_severity", "N'Severity: 2'", "N'Severity: 25'")]                       // G05 of the 10-08 gate, the survivor
        [InlineData("(viii)", "error_log_severity", "N'Severity: 18'", "N'Severity: 18x'")]                     // class member 18
        [InlineData("(viii)", "logon_failure", "EXEC sys.sp_readerrorlog 0, 1, N'Login failed'", "EXEC sys.sp_readerrorlog 0, 2, N'Login failed'")]   // the Agent log
        [InlineData("(viii)", "error_log_severity", "EXEC sys.sp_readerrorlog 0, 1, N'Severity: 2'", "EXEC sys.sp_readerrorlog 1, 1, N'Severity: 2'")] // the previous log
        [InlineData("(viii)", "error_log_severity", "END CATCH; DELETE FROM @r WHERE", "END CATCH; DELETE FROM @r WHERE [Text] LIKE N'%Severity: 2%'; DELETE FROM @r WHERE")]
        [InlineData("(viii)", "error_log_severity", "INSERT INTO @w EXEC sys.sp_readerrorlog 0, 1, N'Severity: 2';", "INSERT INTO @w EXEC sys.sp_readerrorlog 0, 1, N'Severity: 2'; DELETE FROM @w;")]
        [InlineData("(viii)", "logon_failure", "END CATCH; DELETE FROM @r", "END CATCH; UPDATE @r SET [Text] = N''; DELETE FROM @r")]
        [InlineData("(viii)", "logon_failure", "END CATCH; DELETE FROM @r", "END CATCH; SET @f = GETDATE(); DELETE FROM @r")]
        [InlineData("(viii)", "logon_failure", "sys.sp_readerrorlog 0, 1, N'Login failed'", "sys.sp_readerrorlog 0, 1, N'Login failedX'")]          // the no-WHERE arm
        [InlineData("(viii)", "logon_failure", "sys.sp_readerrorlog 0, 1, N'Login failed'", "sys.sp_readerrorlog 0, 1, NULL, N'Login failed'")]      // NULL search, then a search
        [InlineData("(viii)", "error_log_severity", "'%Severity: 1[7-9]%'", "'%Severity: 1[^7-9]%'")]           // fails closed: a negated class
        [InlineData("(viii)", "error_log_severity", "SELECT COUNT(*) FROM @r WHERE", "SELECT COUNT(*) FROM @r WHERE [Text] NOT LIKE '%Backup%' AND")] // fails closed: an AND (NOT LIKE first is not the one shape read)
        [InlineData("(viii)", "error_log_fatal", "NOT LIKE '%This is not fatal%'", "NOT LIKE '%This is not ' + 'fatal%'")]            // bundle-alert-windows: a computed exclusion
        [InlineData("(viii)", "error_log_fatal", "[Text] NOT LIKE '%This is not fatal%'", "NOT ([Text] LIKE '%This is not fatal%' OR [Text] LIKE '%x%')")] // an OR inside the NOT
        [InlineData("(viii)", "error_log_fatal", "'%This is not fatal%'", "'%atal%'")]                                              // an exclusion that removes the whole arm
        [InlineData("(viii)", "error_log_fatal", "'%This is not fatal%'", "'%'")]                                                   // the same, by matching every line
        public void EachRule_failsOnAStatementThatBreaksIt(string rule, string id, string find, string replace)
        {
            var shipped = ShippedScanSql(id);
            Assert.NotNull(shipped);
            Assert.Empty(Census(id, shipped!, OldText(id), ShippedLookbackSeconds(id)).Violations);

            var mutated = MutateOnce(shipped!, find, replace);
            var report = Census(id, mutated, OldText(id), ShippedLookbackSeconds(id));
            foreach (var v in report.Violations) _out.WriteLine(v);
            Assert.True(report.Violations.Any(v => v.Contains($" {rule}: ", StringComparison.Ordinal)),
                $"rule {rule} did not fire on {id} mutated [{find}] -> [{replace}]; violations: {string.Join(" | ", report.Violations)}");
        }

        [Fact]
        public void AnIdWithNoPinnedPreLaneText_failsRuleVii()
        {
            var shipped = ShippedScanSql("logon_failure");
            Assert.NotNull(shipped);
            var report = Census("not_a_shipped_id", shipped!, OldText("not_a_shipped_id"), ShippedLookbackSeconds("logon_failure"));
            Assert.Contains(report.Violations, v => v.Contains(" (vii): ", StringComparison.Ordinal));
        }

        /// <summary>Rule (viii)'s LIKE reader: classes are read before wildcards, so '[%]' and '[_]' are literals,
        /// and every shape it cannot read is null (fail closed). Alternatives print as [seg|seg], space-separated.</summary>
        [Theory]
        [InlineData("%Severity: 1[7-9]%", "[Severity: 17] [Severity: 18] [Severity: 19]")]
        [InlineData("%Severity: 2[0-5]%", "[Severity: 20] [Severity: 21] [Severity: 22] [Severity: 23] [Severity: 24] [Severity: 25]")]
        [InlineData("%a_b%", "[a|b]")]
        [InlineData("%[%]x%", "[%x]")]
        [InlineData("%[_]%", "[_]")]
        [InlineData("%", "[every line]")]
        [InlineData("%[^a]%", "null")]
        [InlineData("%[a%", "null")]
        [InlineData("%[]%", "null")]
        [InlineData("%[a-c]%", "null")]                          // a letter range follows collation order, not modelled
        [InlineData("%[0-9][0-9][0-9][0-9]%", "null")]           // 10,000 alternatives, over MaxLikeAlternatives
        public void LikeExpansion_readsClassesBeforeWildcards(string pattern, string expected)
        {
            var expanded = ExpandLike(pattern);
            var shown = expanded == null ? "null" : string.Join(" ", expanded.Select(ShowAlternative));
            Assert.Equal(expected, shown);
        }

        private static string MutateOnce(string sql, string find, string replace)
        {
            var first = sql.IndexOf(find, StringComparison.Ordinal);
            Assert.True(first >= 0, $"self-test find [{find}] is not in the shipped statement; update the self-test with the statement");
            Assert.True(sql.IndexOf(find, first + 1, StringComparison.Ordinal) < 0, $"self-test find [{find}] occurs more than once");
            return sql.Substring(0, first) + replace + sql.Substring(first + find.Length);
        }

        // ── the census ──────────────────────────────────────────────────────────────────────────────

        /// <param name="lookbackSeconds">The window statement [0] must read (rule (vii) as amended 2026-10-26); null
        /// requires statement [0] to equal the pre-lane text exactly.</param>
        internal static Report Census(string id, string sql, string? oldSql, int? lookbackSeconds)
        {
            var r = new Report();
            var v = r.Violations;
            var script = AlertQueryCensusSource.Parse(sql, out var errors);
            if (script == null || errors.Count > 0 || script.Batches.Count != 1)
            {
                v.Add($"{id} (parse): the statement does not parse as one batch ({AlertQueryCensusSource.DescribeParseErrors(errors)}), so no rule can be checked");
                return r;
            }
            var top = script.Batches[0].Statements;

            // (i) exactly one top-level IF on the xp_readerrorlog permission.
            var ifs = top.OfType<IfStatement>().ToList();
            if (ifs.Count != 1)
            {
                v.Add($"{id} (i): {ifs.Count} top-level IF statements; exactly one must choose between xp_readerrorlog and sys.sp_readerrorlog");
                return r;
            }
            var branch = ifs[0];
            if (!IsXpPermissionPredicate(branch.Predicate))
                v.Add($"{id} (i): the IF predicate is [{Text(sql, branch.Predicate)}], not HAS_PERMS_BY_NAME(N'master.sys.xp_readerrorlog', N'OBJECT', N'EXECUTE') = 1");

            var thenList = Statements(branch.ThenStatement);
            var elseList = Statements(branch.ElseStatement);

            // (ii) one xp call, in THEN; at least one sp call, all in ELSE.
            var whole = Collect(script);
            var all = whole.Procs;
            var thenProcs = CollectAll(thenList).Procs;
            var elseProcs = CollectAll(elseList).Procs;
            r.XpCalls = all.Count(p => IsProc(p, "xp_readerrorlog"));
            r.SpCalls = all.Count(p => IsProc(p, "sp_readerrorlog"));
            var xpThen = thenProcs.Count(p => IsProc(p, "xp_readerrorlog"));
            var spElse = elseProcs.Count(p => IsProc(p, "sp_readerrorlog"));
            if (r.XpCalls != 1 || xpThen != 1)
                v.Add($"{id} (ii): {r.XpCalls} xp_readerrorlog call(s), {xpThen} of them in the THEN block; exactly one, in the THEN block");
            if (spElse < 1)
                v.Add($"{id} (ii): no sys.sp_readerrorlog call in the ELSE block, so a login without sysadmin has no way to read the log (a rule over an empty set fails)");
            if (r.SpCalls != spElse)
                v.Add($"{id} (ii): {r.SpCalls - spElse} sys.sp_readerrorlog call(s) outside the ELSE block");
            foreach (var p in all.Where(p => ProcName(p) == null))
                v.Add($"{id} (ii): [{Text(sql, p)}] calls a procedure through a variable, which this census cannot name");

            // (iii) every sp call is inside a TRY, and every TRY around it rethrows and does nothing else.
            var tries = whole.Tries;
            foreach (var sp in all.Where(p => IsProc(p, "sp_readerrorlog")))
            {
                var around = tries.Where(t => t.TryStatements != null && Collect(t.TryStatements).Procs.Any(x => ReferenceEquals(x, sp))).ToList();
                if (around.Count == 0)
                    v.Add($"{id} (iii): [{Text(sql, sp)}] is not inside a TRY, so a refused login is not guaranteed to raise");
                foreach (var t in around.Where(t => !CatchIsBareThrow(t)))
                    v.Add($"{id} (iii): [{Text(sql, sp)}] sits in a TRY whose CATCH is [{CatchText(sql, t)}], not exactly THROW; - a refusal there returns a FALSE ZERO instead of failing closed");
            }

            // (iv) every argument to either procedure is an integer, NULL, a variable or an N'...' literal.
            foreach (var p in all.Where(p => IsProc(p, "xp_readerrorlog") || IsProc(p, "sp_readerrorlog")))
                foreach (var arg in p.Parameters)
                {
                    var pv = arg.ParameterValue;
                    var ok = pv is IntegerLiteral || pv is NullLiteral || pv is VariableReference || (pv is StringLiteral s && s.IsNational);
                    if (!ok)
                        v.Add($"{id} (iv): argument [{Text(sql, arg)}] of [{ProcName(p)}] is not an integer, NULL, a variable or an N'...' literal");
                }

            // (v) the ELSE block ends with the window filter.
            var lastElse = elseList.LastOrDefault();
            if (lastElse is not DeleteStatement || !string.Equals(Text(sql, lastElse), WindowFilter, StringComparison.Ordinal))
                v.Add($"{id} (v): the ELSE block ends with [{(lastElse == null ? "nothing" : Text(sql, lastElse))}], not [{WindowFilter}]; sys.sp_readerrorlog takes no dates, so without it the alert counts the whole log");

            // (vi) each line counts once.
            CheckEachLineOnce(id, sql, elseList, r);

            // (vii) the sysadmin path is the pre-lane statement.
            CheckSysadminPathUnchanged(id, sql, top, branch, thenList, oldSql, lookbackSeconds, v);

            // (viii) the wrapper reads every line the count counts, from the same log, and loses none.
            CheckWrapperReadsWhatIsCounted(id, sql, top, thenList, elseList, v);
            return r;
        }

        // ── rule (viii), INV-EL8 ────────────────────────────────────────────────────────────────────

        /// <summary>The most alternatives one LIKE pattern may expand to before the census refuses to read it.</summary>
        internal const int MaxLikeAlternatives = 4096;

        private static void CheckWrapperReadsWhatIsCounted(string id, string sql, IList<TSqlStatement> top,
            IReadOnlyList<TSqlStatement> thenList, IReadOnlyList<TSqlStatement> elseList, List<string> v)
        {
            // The sysadmin read fixes which log the count is about: its 1st (log number) and 2nd (log type) arguments.
            var xps = CollectAll(thenList).Procs.Where(p => IsProc(p, "xp_readerrorlog")).ToList();
            var xp = xps.Count == 1 ? xps[0] : null;
            if (xp == null)
                v.Add($"{id} (viii): the THEN block holds {xps.Count} xp_readerrorlog call(s), so the census cannot tell which log the count is about");
            var logNumber = xp != null ? IntegerArgument(xp, 0) : null;
            var logType = xp != null ? IntegerArgument(xp, 1) : null;
            if (xp != null && (logNumber == null || logType == null))
                v.Add($"{id} (viii): [{Text(sql, xp)}] does not name its log by two integer literals, so the census cannot tell which log the count is about");

            // A. What the final count can count.
            var alternatives = CountedAlternatives(id, sql, top, xp, v);

            // B. What the wrapper branch reads, and from which log.
            var reads = new List<(ExecutableProcedureReference Proc, List<string> Searches)>();
            foreach (var sp in CollectAll(elseList).Procs.Where(p => IsProc(p, "sp_readerrorlog")))
            {
                var n = IntegerArgument(sp, 0);
                var t = IntegerArgument(sp, 1);
                if (n == null || t == null || logNumber == null || logType == null || n != logNumber || t != logType)
                {
                    v.Add($"{id} (viii): [{Text(sql, sp)}] reads log ({Show(n)}, {Show(t)}), not the log the sysadmin branch reads ({Show(logNumber)}, {Show(logType)}), so it covers no counted line");
                    continue;
                }
                var searches = Searches(sp, out var unreadable);
                if (unreadable != null)
                {
                    v.Add($"{id} (viii): [{Text(sql, sp)}] {unreadable}, so the census counts it as covering no line");
                    continue;
                }
                reads.Add((sp, searches!));
            }

            // C. Every alternative needs a covering read.
            if (alternatives != null)
                foreach (var (alt, source) in alternatives)
                    if (!reads.Any(rd => Covers(rd.Searches, alt)))
                        v.Add($"{id} (viii): a line matching {ShowAlternative(alt)} (from [{source}]) is counted, but no sys.sp_readerrorlog read of the same log returns it, so a login without sysadmin never counts it");

            // D. Nothing in the wrapper branch loses a read line.
            CheckNothingLosesALine(id, sql, elseList, v);
        }

        /// <summary>The final count's alternatives, each a list of literal segments every counted line contains
        /// (empty = every line), paired with the source text; null when the census cannot read the count.</summary>
        private static List<(List<string> Segments, string Source)>? CountedAlternatives(string id, string sql,
            IList<TSqlStatement> top, ExecutableProcedureReference? xp, List<string> v)
        {
            var last = top.Count > 0 ? top[top.Count - 1] : null;
            if (last is not SelectStatement select
                || select.QueryExpression is not QuerySpecification query
                || query.FromClause?.TableReferences.Count != 1
                || query.FromClause.TableReferences[0] is not VariableTableReference counted
                || !SameVariable(counted.Variable?.Name, ResultTable))
            {
                v.Add($"{id} (viii): the last top-level statement [{(last == null ? "nothing" : Text(sql, last))}] is not a SELECT from @r alone, so the census cannot read what this count counts");
                return null;
            }

            var result = new List<(List<string> Segments, string Source)>();
            var where = query.WhereClause?.SearchCondition;
            if (where == null)
            {
                // No WHERE: the count counts every line the sysadmin read returns; its searches are literal strings.
                if (xp == null) return null;
                var searches = Searches(xp, out var unreadable);
                if (unreadable != null)
                {
                    v.Add($"{id} (viii): the count has no WHERE and [{Text(sql, xp)}] {unreadable}, so the census cannot read what this count counts");
                    return null;
                }
                result.Add((searches!, Text(sql, xp)));
                return result;
            }

            var disjuncts = new List<BooleanExpression>();
            FlattenOr(where, disjuncts);
            var readable = true;
            foreach (var raw in disjuncts)
            {
                var d = raw;
                var inner = d is BooleanParenthesisExpression paren ? paren.Expression : d;
                if (inner is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } conj
                    && conj.FirstExpression is LikePredicate kept && !kept.NotDefined)
                {
                    if (!IsTextLikeLiteral(conj.SecondExpression, wantNot: true, out var excluded))
                    {
                        v.Add($"{id} (viii): [{Text(sql, d)}] in the final count excludes lines by something other than one [Text] NOT LIKE '<literal pattern>' (a computed pattern, an OR inside the NOT, or another condition), so the census cannot read what this count counts");
                        readable = false;
                        continue;
                    }
                    var keptAlternatives = IsTextLikeLiteral(kept, wantNot: false, out var keptPattern) ? ExpandLike(keptPattern!) : null;
                    var excludedAlternatives = ExpandLike(excluded!);
                    if (keptAlternatives == null || excludedAlternatives == null)
                    {
                        v.Add($"{id} (viii): [{Text(sql, d)}] has a LIKE or NOT LIKE pattern this census cannot expand, so it cannot read what this count counts");
                        readable = false;
                        continue;
                    }
                    var whole = keptAlternatives.FirstOrDefault(k => excludedAlternatives.Any(x =>
                        x.All(seg => string.Concat(k).Contains(seg, StringComparison.OrdinalIgnoreCase))));
                    if (whole != null)
                    {
                        v.Add($"{id} (viii): [{Text(sql, d)}] excludes every line its LIKE counts ({ShowAlternative(whole)}), so that arm counts nothing");
                        readable = false;
                        continue;
                    }
                    d = kept;
                }
                if (d is LikePredicate like
                    && !like.NotDefined
                    && like.EscapeExpression == null
                    && like.FirstExpression is ColumnReferenceExpression col
                    && string.Equals(col.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value, "Text", StringComparison.OrdinalIgnoreCase)
                    && like.SecondExpression is StringLiteral pattern)
                {
                    var expanded = ExpandLike(pattern.Value);
                    if (expanded == null)
                    {
                        v.Add($"{id} (viii): the pattern of [{Text(sql, d)}] has a class this census cannot expand (negated, empty, unclosed, a non-digit range or over {MaxLikeAlternatives} alternatives), so it cannot read what this count counts");
                        readable = false;
                        continue;
                    }
                    foreach (var alt in expanded) result.Add((alt, Text(sql, d)));
                }
                else
                {
                    v.Add($"{id} (viii): [{Text(sql, d)}] in the final count is not [Text] LIKE '<literal pattern>' (an AND, NOT LIKE, ESCAPE or computed pattern), so the census cannot read what this count counts");
                    readable = false;
                }
            }
            return readable ? result : null;
        }

        /// <summary>True when <paramref name="e"/> is exactly [Text] LIKE '&lt;literal&gt;' (or NOT LIKE, per
        /// <paramref name="wantNot"/>) with no ESCAPE; <paramref name="pattern"/> is the literal.</summary>
        private static bool IsTextLikeLiteral(BooleanExpression e, bool wantNot, out string? pattern)
        {
            pattern = null;
            if (e is not LikePredicate like || like.NotDefined != wantNot || like.EscapeExpression != null
                || like.FirstExpression is not ColumnReferenceExpression col
                || !string.Equals(col.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value, "Text", StringComparison.OrdinalIgnoreCase)
                || like.SecondExpression is not StringLiteral literal)
                return false;
            pattern = literal.Value;
            return true;
        }

        /// <summary>The search strings of an error-log read: its 3rd argument and, when present and not NULL, its
        /// 4th. Both NULL or absent = no search (every line). Sets <paramref name="unreadable"/> to the reason when
        /// the census cannot read them: a non-literal search, or a NULL 3rd with a non-NULL 4th (what the
        /// procedures do with that shape is UNTESTED).</summary>
        private static List<string>? Searches(ExecutableProcedureReference p, out string? unreadable)
        {
            unreadable = null;
            var third = p.Parameters.Count > 2 ? p.Parameters[2].ParameterValue : null;
            var fourth = p.Parameters.Count > 3 ? p.Parameters[3].ParameterValue : null;
            var thirdNull = third == null || third is NullLiteral;
            var fourthNull = fourth == null || fourth is NullLiteral;
            if (thirdNull && !fourthNull)
            {
                unreadable = "passes a second search string with no first one";
                return null;
            }
            var searches = new List<string>();
            foreach (var s in new[] { third, fourth })
            {
                if (s == null || s is NullLiteral) continue;
                if (s is not StringLiteral lit)
                {
                    unreadable = "searches with something other than a string literal";
                    return null;
                }
                searches.Add(lit.Value);
            }
            return searches;
        }

        /// <summary>A read covers an alternative when every one of its searches is a case-insensitive substring of
        /// some segment of the alternative: then every line the alternative matches contains every search, and the
        /// read returns it. A read with no search covers everything; an every-line alternative (no segments) is
        /// covered only by a read with no search.</summary>
        private static bool Covers(List<string> searches, List<string> segments) =>
            searches.All(s => segments.Any(seg => seg.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0));

        /// <summary>Expands a LIKE pattern into its alternatives, each the list of non-empty literal segments every
        /// matching line contains; null when the census cannot read the pattern. Left to right, classes FIRST: '['
        /// opens a class that runs to the next ']', in which a digit range 'a-b' expands and any other character is
        /// a member, so '[%]' and '[_]' are the literal '%' and '_'. A class that is negated ('^'), empty or never
        /// closed, or a range between anything but two ASCII digits (a letter range follows the collation's order,
        /// which this census does not model), yields null. Outside a class '%' and '_' end the segment. Classes
        /// expand as a cartesian product; more than <see cref="MaxLikeAlternatives"/> alternatives yields null.</summary>
        internal static List<List<string>>? ExpandLike(string pattern)
        {
            // null entry = a wildcard; otherwise the characters that position may be.
            var tokens = new List<char[]?>();
            for (var i = 0; i < pattern.Length; i++)
            {
                var c = pattern[i];
                if (c == '%' || c == '_') { tokens.Add(null); continue; }
                if (c != '[') { tokens.Add(new[] { c }); continue; }
                var close = pattern.IndexOf(']', i + 1);
                if (close < 0) return null;
                var body = pattern.Substring(i + 1, close - i - 1);
                if (body.Length == 0 || body[0] == '^') return null;
                var members = new List<char>();
                for (var j = 0; j < body.Length; j++)
                {
                    if (j + 2 < body.Length && body[j + 1] == '-')
                    {
                        char lo = body[j], hi = body[j + 2];
                        if (lo < '0' || lo > '9' || hi < '0' || hi > '9' || lo > hi) return null;
                        for (var d = lo; d <= hi; d++) members.Add(d);
                        j += 2;
                    }
                    else
                        members.Add(body[j]);
                }
                tokens.Add(members.Distinct().ToArray());
                i = close;
            }

            long count = 1;
            foreach (var t in tokens.Where(t => t != null))
            {
                count *= t!.Length;
                if (count > MaxLikeAlternatives) return null;
            }

            var combos = new List<List<char?>> { new() };
            foreach (var t in tokens)
            {
                if (t == null) { foreach (var combo in combos) combo.Add(null); continue; }
                combos = combos.SelectMany(combo => t.Select(ch => new List<char?>(combo) { ch })).ToList();
            }

            var result = new List<List<string>>();
            foreach (var combo in combos)
            {
                var segments = new List<string>();
                var current = new System.Text.StringBuilder();
                foreach (var ch in combo)
                {
                    if (ch.HasValue) { current.Append(ch.Value); continue; }
                    if (current.Length > 0) segments.Add(current.ToString());
                    current.Clear();
                }
                if (current.Length > 0) segments.Add(current.ToString());
                result.Add(segments);
            }
            return result;
        }

        /// <summary>D: the ELSE block, walked through BEGIN...END and both lists of every TRY...CATCH, may hold only
        /// table-variable declarations, INSERTs, DELETEs and THROW (an UPDATE, MERGE, SET or SELECT can narrow or
        /// rewrite what is counted). A DELETE is either the window filter that ends the ELSE block, or a bare
        /// DELETE FROM &lt;staging&gt; (a table variable other than @r; no WHERE, TOP, OUTPUT or second FROM) placed
        /// after the transfer into @r of every read into that staging table before it.</summary>
        private static void CheckNothingLosesALine(string id, string sql, IReadOnlyList<TSqlStatement> elseList, List<string> v)
        {
            var walked = new List<TSqlStatement>();
            Walk(elseList, walked);
            var lastElse = elseList.LastOrDefault();

            var inserts = CollectAll(elseList).Inserts;
            var stagedReads = new List<(int Offset, string Target)>();
            var transfers = new List<(int Offset, string Source)>();
            foreach (var ins in inserts)
            {
                var spec = ins.InsertSpecification;
                var target = (spec?.Target as VariableTableReference)?.Variable?.Name;
                if (target == null) continue;
                if (spec!.InsertSource is ExecuteInsertSource exec
                    && exec.Execute?.ExecutableEntity is ExecutableProcedureReference proc
                    && IsProc(proc, "sp_readerrorlog"))
                {
                    if (!SameVariable(target, ResultTable)) stagedReads.Add((ins.StartOffset, target));
                }
                else if (SameVariable(target, ResultTable)
                    && spec.InsertSource is SelectInsertSource select
                    && select.Select is QuerySpecification query
                    && query.FromClause?.TableReferences.Count == 1
                    && query.FromClause.TableReferences[0] is VariableTableReference source
                    && !SameVariable(source.Variable.Name, ResultTable))
                {
                    transfers.Add((ins.StartOffset, source.Variable.Name));
                }
            }

            foreach (var s in walked)
            {
                if (s is DeclareTableVariableStatement || s is InsertStatement || s is ThrowStatement) continue;
                if (s is not DeleteStatement del)
                {
                    v.Add($"{id} (viii): [{Text(sql, s)}] in the wrapper branch is not a table-variable declaration, INSERT, DELETE or THROW, so it can narrow or rewrite the lines the count counts");
                    continue;
                }
                if (ReferenceEquals(del, lastElse) && string.Equals(Text(sql, del), WindowFilter, StringComparison.Ordinal))
                    continue;

                var spec = del.DeleteSpecification;
                var target = (spec?.Target as VariableTableReference)?.Variable?.Name;
                if (target == null || SameVariable(target, ResultTable)
                    || spec!.WhereClause != null || spec.TopRowFilter != null || spec.OutputClause != null
                    || spec.OutputIntoClause != null || spec.FromClause != null || del.WithCtesAndXmlNamespaces != null)
                {
                    v.Add($"{id} (viii): [{Text(sql, del)}] deletes read lines and is neither the closing window filter [{WindowFilter}] nor a bare DELETE FROM <staging table>");
                    continue;
                }
                foreach (var read in stagedReads.Where(x => SameVariable(x.Target, target) && x.Offset < del.StartOffset))
                {
                    var nextFill = stagedReads.Where(x => SameVariable(x.Target, target) && x.Offset > read.Offset)
                        .Select(x => x.Offset).DefaultIfEmpty(int.MaxValue).Min();
                    var moved = transfers.Any(t => SameVariable(t.Source, target) && t.Offset > read.Offset
                        && t.Offset < del.StartOffset && t.Offset < nextFill);
                    if (!moved)
                        v.Add($"{id} (viii): [{Text(sql, del)}] clears {target} before the lines a read put there reach @r, so those lines are never counted");
                }
            }
        }

        private static void Walk(IEnumerable<TSqlStatement> statements, List<TSqlStatement> into)
        {
            foreach (var s in statements)
            {
                switch (s)
                {
                    case BeginEndBlockStatement block:
                        Walk(block.StatementList?.Statements ?? Enumerable.Empty<TSqlStatement>(), into);
                        break;
                    case TryCatchStatement t:
                        Walk(t.TryStatements?.Statements ?? Enumerable.Empty<TSqlStatement>(), into);
                        Walk(t.CatchStatements?.Statements ?? Enumerable.Empty<TSqlStatement>(), into);
                        break;
                    default:
                        into.Add(s);
                        break;
                }
            }
        }

        private static void FlattenOr(BooleanExpression e, List<BooleanExpression> into)
        {
            switch (e)
            {
                case BooleanBinaryExpression b when b.BinaryExpressionType == BooleanBinaryExpressionType.Or:
                    FlattenOr(b.FirstExpression, into);
                    FlattenOr(b.SecondExpression, into);
                    break;
                case BooleanParenthesisExpression p:
                    FlattenOr(p.Expression, into);
                    break;
                default:
                    into.Add(e);
                    break;
            }
        }

        private static long? IntegerArgument(ExecutableProcedureReference p, int index) =>
            p.Parameters.Count > index && p.Parameters[index].ParameterValue is IntegerLiteral lit
            && long.TryParse(lit.Value, out var n) ? n : null;

        private static string Show(long? n) => n?.ToString() ?? "unreadable";

        internal static string ShowAlternative(List<string> segments) =>
            segments.Count == 0 ? "[every line]" : "[" + string.Join("|", segments) + "]";

        private static void CheckEachLineOnce(string id, string sql, IReadOnlyList<TSqlStatement> elseList, Report r)
        {
            var v = r.Violations;
            var inserts = CollectAll(elseList).Inserts.OrderBy(i => i.StartOffset).ToList();
            var reads = new List<(InsertStatement Stmt, string Target, string? Search)>();
            var transfers = new List<(InsertStatement Stmt, string Source, QuerySpecification Query)>();
            foreach (var ins in inserts)
            {
                var spec = ins.InsertSpecification;
                var target = (spec?.Target as VariableTableReference)?.Variable?.Name;
                if (target == null)
                {
                    v.Add($"{id} (vi): [{Text(sql, ins)}] inserts into something other than a table variable");
                    continue;
                }
                if (spec!.InsertSource is ExecuteInsertSource exec
                    && exec.Execute?.ExecutableEntity is ExecutableProcedureReference proc
                    && IsProc(proc, "sp_readerrorlog"))
                {
                    var search = proc.Parameters.Count > 2 ? proc.Parameters[2].ParameterValue as StringLiteral : null;
                    reads.Add((ins, target, search?.Value));
                }
                else if (SameVariable(target, ResultTable)
                    && spec.InsertSource is SelectInsertSource select
                    && select.Select is QuerySpecification query
                    && query.FromClause?.TableReferences.Count == 1
                    && query.FromClause.TableReferences[0] is VariableTableReference source
                    && !SameVariable(source.Variable.Name, ResultTable))
                {
                    transfers.Add((ins, source.Variable.Name, query));
                }
                else
                {
                    v.Add($"{id} (vi): [{Text(sql, ins)}] puts rows into {target} without being a sys.sp_readerrorlog read or a transfer from a staging table into @r");
                }
            }
            r.Reads = reads.Count;
            r.Transfers = transfers.Count;

            for (var k = 1; k < reads.Count; k++)
                if (SameVariable(reads[k].Target, ResultTable))
                    v.Add($"{id} (vi): the search for N'{reads[k].Search}' inserts straight into @r; only the first read may, so a line an earlier search returned counts twice");
            if (reads.Count > 1)
                foreach (var read in reads.Where(x => x.Search == null))
                    v.Add($"{id} (vi): [{Text(sql, read.Stmt)}] searches with no literal string, so no filter can drop the lines another search returns");

            foreach (var t in transfers)
            {
                var k = reads.FindLastIndex(x => x.Stmt.StartOffset < t.Stmt.StartOffset && SameVariable(x.Target, t.Source));
                if (k < 0)
                {
                    v.Add($"{id} (vi): [{Text(sql, t.Stmt)}] moves rows from {t.Source}, which no sys.sp_readerrorlog read filled before it");
                    continue;
                }
                CheckTransferShape(id, sql, t.Stmt, t.Query, v);
                var earlier = reads.Take(k).Select(x => x.Search ?? "").ToList();
                CheckFilter(id, sql, t.Stmt, t.Query.WhereClause?.SearchCondition, earlier, v);
            }

            for (var k = 0; k < reads.Count; k++)
            {
                if (SameVariable(reads[k].Target, ResultTable)) continue;
                var start = reads[k].Stmt.StartOffset;
                var nextFill = reads.Skip(k + 1).Where(x => SameVariable(x.Target, reads[k].Target)).Select(x => x.Stmt.StartOffset).DefaultIfEmpty(int.MaxValue).First();
                var moves = transfers.Count(t => SameVariable(t.Source, reads[k].Target) && t.Stmt.StartOffset > start && t.Stmt.StartOffset < nextFill);
                if (moves != 1)
                    v.Add($"{id} (vi): the lines the search for N'{reads[k].Search}' puts into {reads[k].Target} reach @r {moves} time(s) before that table is filled again; exactly once");
            }
        }

        private static void CheckTransferShape(string id, string sql, InsertStatement ins, QuerySpecification query, List<string> v)
        {
            var columns = query.SelectElements
                .Select(e => (e as SelectScalarExpression)?.Expression as ColumnReferenceExpression)
                .Select(c => c?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value)
                .ToList();
            var wanted = new[] { "LogDate", "ProcessInfo", "Text" };
            var columnsOk = columns.Count == wanted.Length
                && columns.Zip(wanted, (a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase)).All(x => x);
            if (!columnsOk || query.TopRowFilter != null || query.UniqueRowFilter != UniqueRowFilter.NotSpecified
                || query.GroupByClause != null || query.HavingClause != null)
                v.Add($"{id} (vi): [{Text(sql, ins)}] is not INSERT INTO @r SELECT LogDate, ProcessInfo, [Text] FROM <staging> WHERE ... (no TOP, DISTINCT or grouping)");
        }

        private static void CheckFilter(string id, string sql, InsertStatement ins, BooleanExpression? where, List<string> earlier, List<string> v)
        {
            var conjuncts = new List<BooleanExpression>();
            if (where != null) Flatten(where, conjuncts);
            var patterns = new List<string>();
            foreach (var c in conjuncts)
            {
                if (c is LikePredicate like
                    && like.NotDefined
                    && like.EscapeExpression == null
                    && like.FirstExpression is ColumnReferenceExpression col
                    && string.Equals(col.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value, "Text", StringComparison.OrdinalIgnoreCase)
                    && like.SecondExpression is StringLiteral pattern
                    && pattern.IsNational
                    && string.Equals(pattern.Collation?.Value, DedupeCollation, StringComparison.OrdinalIgnoreCase)
                    && pattern.Value.Length >= 2 && pattern.Value[0] == '%' && pattern.Value[pattern.Value.Length - 1] == '%')
                    patterns.Add(pattern.Value.Substring(1, pattern.Value.Length - 2));
                else
                    v.Add($"{id} (vi): [{Text(sql, c)}] in [{Text(sql, ins)}] is not [Text] NOT LIKE N'%<earlier search>%' COLLATE {DedupeCollation}");
            }

            var unmatched = new List<string>(patterns);
            foreach (var e in earlier)
            {
                var i = unmatched.FindIndex(p => string.Equals(p, e, StringComparison.OrdinalIgnoreCase));
                if (i < 0)
                    v.Add($"{id} (vi): [{Text(sql, ins)}] has no NOT LIKE for the earlier search N'{e}', so a line both searches return counts twice");
                else
                    unmatched.RemoveAt(i);
            }
            foreach (var p in unmatched)
                v.Add($"{id} (vi): [{Text(sql, ins)}] filters N'%{p}%', which matches no earlier search, so it drops lines nothing else counted");
        }

        private static void CheckSysadminPathUnchanged(string id, string sql, IList<TSqlStatement> top, IfStatement branch,
            IReadOnlyList<TSqlStatement> thenList, string? oldSql, int? lookbackSeconds, List<string> v)
        {
            if (oldSql == null)
            {
                v.Add($"{id} (vii): no pre-lane text is pinned for this id in ErrorLogScanWrapperCensusTests.OldText, so the sysadmin path cannot be shown unchanged");
                return;
            }
            var old = AlertQueryCensusSource.Parse(oldSql, out var oldErrors);
            if (old == null || oldErrors.Count > 0 || old.Batches.Count != 1 || old.Batches[0].Statements.Count != 4
                || old.Batches[0].Statements[2] is not InsertStatement)
            {
                v.Add($"{id} (vii): the pinned pre-lane text does not parse as DECLARE; DECLARE TABLE; INSERT ... EXEC; SELECT");
                return;
            }
            var o = old.Batches[0].Statements;
            if (top.Count < 4)
            {
                v.Add($"{id} (vii): {top.Count} top-level statements; the pre-lane two declarations, the IF and the final count need at least four");
                return;
            }
            if (lookbackSeconds is int lookback) CheckWindowDeclaration(id, sql, top[0], oldSql, o[0], lookback, v);
            for (var j = lookbackSeconds == null ? 0 : 1; j < 2; j++)
                if (!SameText(sql, top[j], oldSql, o[j]))
                    v.Add($"{id} (vii): top-level statement [{j}] is [{Text(sql, top[j])}], not the pre-lane [{Text(oldSql, o[j])}]");
            if (!SameText(sql, top[top.Count - 1], oldSql, o[3]))
                v.Add($"{id} (vii): the last top-level statement is [{Text(sql, top[top.Count - 1])}], not the pre-lane [{Text(oldSql, o[3])}]");

            var ifIndex = top.IndexOf(branch);
            if (ifIndex != top.Count - 2)
                v.Add($"{id} (vii): the IF is top-level statement [{ifIndex}] of {top.Count}; it must come right before the final count");
            for (var j = 2; j < Math.Max(2, ifIndex); j++)
                if (top[j] is not DeclareTableVariableStatement)
                    v.Add($"{id} (vii): [{Text(sql, top[j])}] stands between the pre-lane declarations and the IF; only table-variable declarations may");

            if (thenList.Count != 1 || !SameText(sql, thenList[0], oldSql, o[2]))
                v.Add($"{id} (vii): the THEN block is [{string.Join(" ", thenList.Select(s => Text(sql, s)))}], not exactly the pre-lane [{Text(oldSql, o[2])}]");
        }

        /// <summary>
        /// DATEADD(SECOND, -n, GETDATE()) with n == <paramref name="lookbackSeconds"/>, read from the syntax tree; with
        /// that one DATEADD put back to the pre-lane window, the statement is the pre-lane text exactly. So a different n,
        /// another unit, another clock function, or any second change in the statement is a (vii) violation.
        /// </summary>
        private static void CheckWindowDeclaration(string id, string sql, TSqlStatement now, string oldSql, TSqlStatement old,
            int lookbackSeconds, List<string> v)
        {
            var nowWindow = WindowOf(now);
            var oldWindow = WindowOf(old);
            if (nowWindow == null || oldWindow == null)
            {
                v.Add($"{id} (vii): top-level statement [0] [{Text(sql, now)}] does not declare @f as a DATEADD, so its window cannot be read");
                return;
            }
            var seconds = EventWindowLookbackCensusTests.ReadDateAddSeconds(nowWindow, out var problem);
            if (seconds == null)
                v.Add($"{id} (vii): @f is [{Text(sql, nowWindow)}]: {problem}");
            else if (seconds != lookbackSeconds)
                v.Add($"{id} (vii): @f reads a window of {seconds} s, not the lookback {lookbackSeconds} s (AlertCadence.LookbackSeconds of the alert's effective frequency)");
            var nowText = Text(sql, now);
            var rebuilt = nowText.Substring(0, nowWindow.StartOffset - now.StartOffset) + Text(oldSql, oldWindow)
                + nowText.Substring(nowWindow.StartOffset - now.StartOffset + nowWindow.FragmentLength);
            if (!string.Equals(rebuilt, Text(oldSql, old), StringComparison.Ordinal))
                v.Add($"{id} (vii): top-level statement [0] is [{nowText}], which differs from the pre-lane [{Text(oldSql, old)}] by more than the window of @f");
        }

        /// <summary>The value expression of the @f declaration in a DECLARE statement, when it is a DATEADD call.</summary>
        private static FunctionCall? WindowOf(TSqlStatement s)
        {
            if (s is not DeclareVariableStatement d) return null;
            var f = d.Declarations.FirstOrDefault(e => SameVariable(e.VariableName?.Value, "@f"))?.Value as FunctionCall;
            return f != null && string.Equals(f.FunctionName?.Value, "DATEADD", StringComparison.OrdinalIgnoreCase) ? f : null;
        }

        // ── helpers ─────────────────────────────────────────────────────────────────────────────────

        private static bool IsXpPermissionPredicate(BooleanExpression predicate)
        {
            if (predicate is not BooleanComparisonExpression cmp || cmp.ComparisonType != BooleanComparisonType.Equals) return false;
            var fn = cmp.FirstExpression as FunctionCall ?? cmp.SecondExpression as FunctionCall;
            var other = ReferenceEquals(fn, cmp.FirstExpression) ? cmp.SecondExpression : cmp.FirstExpression;
            if (fn == null || fn.CallTarget != null || other is not IntegerLiteral one || one.Value != "1") return false;
            if (!string.Equals(fn.FunctionName?.Value, "HAS_PERMS_BY_NAME", StringComparison.OrdinalIgnoreCase)) return false;
            var wanted = new[] { "master.sys.xp_readerrorlog", "OBJECT", "EXECUTE" };
            if (fn.Parameters.Count != wanted.Length) return false;
            for (var i = 0; i < wanted.Length; i++)
                if (fn.Parameters[i] is not StringLiteral s || !s.IsNational || !string.Equals(s.Value, wanted[i], StringComparison.OrdinalIgnoreCase))
                    return false;
            return true;
        }

        private static bool CatchIsBareThrow(TryCatchStatement t) =>
            t.CatchStatements?.Statements.Count == 1
            && t.CatchStatements.Statements[0] is ThrowStatement th
            && th.ErrorNumber == null;

        private static string CatchText(string sql, TryCatchStatement t) =>
            t.CatchStatements == null || t.CatchStatements.Statements.Count == 0
                ? "empty"
                : string.Join(" ", t.CatchStatements.Statements.Select(s => Text(sql, s)));

        private static IReadOnlyList<TSqlStatement> Statements(TSqlStatement? s) => s switch
        {
            null => Array.Empty<TSqlStatement>(),
            BeginEndBlockStatement block => block.StatementList?.Statements.ToList() ?? new List<TSqlStatement>(),
            _ => new TSqlStatement[] { s },
        };

        private static void Flatten(BooleanExpression e, List<BooleanExpression> into)
        {
            switch (e)
            {
                case BooleanBinaryExpression b when b.BinaryExpressionType == BooleanBinaryExpressionType.And:
                    Flatten(b.FirstExpression, into);
                    Flatten(b.SecondExpression, into);
                    break;
                case BooleanParenthesisExpression p:
                    Flatten(p.Expression, into);
                    break;
                default:
                    into.Add(e);
                    break;
            }
        }

        private static string? ProcName(ExecutableProcedureReference p) =>
            p.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value;

        private static bool IsProc(ExecutableProcedureReference p, string name) =>
            string.Equals(ProcName(p), name, StringComparison.OrdinalIgnoreCase);

        private static bool SameVariable(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static bool SameText(string sqlA, TSqlFragment a, string sqlB, TSqlFragment b) =>
            string.Equals(Text(sqlA, a), Text(sqlB, b), StringComparison.Ordinal);

        private static string Text(string sql, TSqlFragment f) =>
            f.StartOffset >= 0 && f.StartOffset + f.FragmentLength <= sql.Length ? sql.Substring(f.StartOffset, f.FragmentLength) : "";

        private static Collector Collect(TSqlFragment root)
        {
            var c = new Collector();
            root.Accept(c);
            return c;
        }

        private static Collector CollectAll(IEnumerable<TSqlStatement> statements)
        {
            var c = new Collector();
            foreach (var s in statements) s.Accept(c);
            return c;
        }

        private sealed class Collector : TSqlFragmentVisitor
        {
            public readonly List<ExecutableProcedureReference> Procs = new();
            public readonly List<TryCatchStatement> Tries = new();
            public readonly List<InsertStatement> Inserts = new();

            public override void ExplicitVisit(ExecutableProcedureReference node)
            {
                Procs.Add(node);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(TryCatchStatement node)
            {
                Tries.Add(node);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(InsertStatement node)
            {
                Inserts.Add(node);
                base.ExplicitVisit(node);
            }
        }
    }
}
