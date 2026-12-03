/* In the name of God, the Merciful, the Compassionate */

// ── An alert never gives a reading from a login that cannot see, or cannot enter, what it reads ──
//    (lane sweep2-class1-1, 2026-09-24)
//
// INVARIANTS.
//   I-1   An alert never gives a reading from a login that cannot SEE every database it reads. Every
//         alert whose query names sys.databases (or the sys.sysdatabases compatibility view) begins,
//         after any leading SET options, with guard G1: THROW 50002 when the login lacks VIEW ANY
//         DATABASE. PROVED live 2026-09-24 on .\OLD2017 and .\NEW2022: a login with DENY VIEW ANY
//         DATABASE sees zero user databases, and the unguarded queries answered 0 (or a reading taken
//         from the system databases alone), which is indistinguishable from "all is well".
//   I-1b  An alert never gives a reading from a login that can see user databases but ENTER none of
//         them. Every alert whose query calls HAS_DBACCESS carries guard G2 (THROW 50003) right after
//         G1. Partial access (the login can enter some) is a documented limit, not a THROW.
//   I-1c  An alert that reads sys.master_files (or the sysaltfiles compatibility view) is on
//         MasterFilesReviewed, keyed on its id AND its definition signature: a login without VIEW ANY
//         DEFINITION sees fewer (or no) sys.master_files rows, so every such reader is a reviewed decision,
//         re-opened whenever its body changes. There is NO guard for it. A guard G3 (THROW 50004 without
//         VIEW ANY DEFINITION, ALTER ANY DATABASE or CREATE DATABASE in master) was built on the premise that
//         an OFFLINE database's sys.databases row is hidden from a login with VIEW ANY DATABASE alone. That
//         premise was REFUTED on SQL Server 2025 (17.0.1135.8, MSSQL$AG2, 2026-09-24: such a login saw the
//         OFFLINE row, the old query read a correct 1, and G3 turned it into Unknown), so G3 was withdrawn
//         (brief section 9c, option C). It is UNTESTED on 2017 and 2022.
//   I-T   (lane vss-blind-alerts, 2026-09-25) Every statement in a shipped alert that makes it read Unknown ON
//         PURPOSE (every THROW, bare re-THROW and RAISERROR, at any depth and inside parseable dynamic SQL) is an
//         exact top-level guard on KnownGuards (G1, G2, and G4 and G5 from AlertServerStateGuardCensusTests) or is on
//         ReviewedThrows for its current body. Rule: Every_deliberate_error_in_a_shipped_alert_is_a_guard_or_reviewed.
//
// WHAT THIS CENSUS READS: STRUCTURE. Every alert in Config/alert-definitions.json, enabled or not, is
// parsed by ScriptDom's TSql160Parser and walked as a syntax tree; a parse error is a failure naming the
// alert. Parseable string literals (dynamic SQL) are parsed and walked too, so a sys.databases read
// inside EXEC(N'...') still requires G1. A guard is matched as a TREE: an IfStatement with no ELSE whose
// predicate is the EngineEdition test and whose THEN is an IfStatement with no ELSE whose THEN is a
// ThrowStatement. BOTH predicates are compared, the inner one conjunct by conjunct, each rendered by
// ScriptDom's own script generator from its parse tree (so formatting and keyword case cannot matter,
// and the reformatted-guard control below proves it). The THROW number and state are compared as
// literals, and the message as the PARSED string literal, never the raw text (G2's message carries a
// doubled quote).
//
// WHY THE ENGINEEDITION TEST IS A NESTED IF. T-SQL does not promise that AND stops after its first half,
// so "EngineEdition <> 5 AND HAS_PERMS_BY_NAME(...) = 0" could evaluate the permission test on Azure SQL
// Database, where this lane changes nothing and nothing here can test it. The nested IF makes the
// exclusion structural. EngineEdition read 3 on .\OLD2017, .\NEW2022 and MSSQL$AG2 (PROVED 2026-09-24).
//
// NO COUNT IS PINNED. Each enumerated set is printed and asserted non-empty; a count would measure the
// catalogue, not the rule. Every rule has a negative control below, including controls that mutate a
// copy of the SHIPPED catalogue (strip G1 from one alert, strip G2 from one of the HAS_DBACCESS alerts,
// edit disk_space_low's body), so the census cannot pass vacuously.
//
// The engine path is unchanged: a THROW numbered 50000 or above reaches AlertEvaluationService as a
// SqlException, which records an evaluation failure (the wall reads Unknown), and
// ServerAnswerClassifier.IsAnsweredError reads it as "the server answered", so the circuit breaker does
// not count it.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class AlertDatabaseVisibilityGuardCensusTests
    {
        private readonly ITestOutputHelper _out;
        public AlertDatabaseVisibilityGuardCensusTests(ITestOutputHelper output) => _out = output;

        // ── The two guards, verbatim from the lane brief (sections 3a, 3b) ───────────────────────────────

        internal const string G1Text =
            "IF CONVERT(int, SERVERPROPERTY('EngineEdition')) <> 5 IF HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW ANY DATABASE') = 0 THROW 50002, N'SQLTriage cannot see every database on this server. The monitoring login lacks VIEW ANY DATABASE, so this alert cannot give a reading. Grant it VIEW ANY DATABASE, and remove any DENY of VIEW ANY DATABASE on the login or on public.', 1;";

        internal const string G2Text =
            "IF CONVERT(int, SERVERPROPERTY('EngineEdition')) <> 5 IF EXISTS (SELECT 1 FROM sys.databases WHERE database_id > 4 AND state = 0) AND NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id > 4 AND state = 0 AND HAS_DBACCESS(name) = 1) THROW 50003, N'SQLTriage can see this server''s user databases but cannot enter any of them, so this alert cannot give a reading. The monitoring login needs a user in each database it should read.', 1;";

        /// <summary>
        /// Every alert that reads sys.master_files, each reviewed for ONE body: its
        /// <c>AlertDefinitionMigrator.DefinitionSignature</c> as it ships. A two-way ratchet: a reviewed alert
        /// whose body changes goes red (review it again), an alert that starts reading sys.master_files goes red
        /// (review it), and an entry whose alert no longer reads sys.master_files goes red (delete it).
        /// </summary>
        internal static readonly IReadOnlyList<(string AlertId, string DefinitionSignature, string Why)> MasterFilesReviewed =
            new[]
            {
                // Re-reviewed 2026-12-01 (lane antigravity-waves-1-7-land, class K9): the body now reads sys.master_files through
                // VolumeStatsSql.FolderRepresentativesCte and calls sys.dm_os_volume_stats once per folder instead of once per file.
                ("disk_space_low", "c54a1acaaeed0859f0dff021e6cbb04c3071450fd59f7170c741088a5303ca27",
                 "reads sys.master_files for the volumes behind every database file; without VIEW ANY DEFINITION it sees fewer files "
                 + "and can miss a full volume: the completeness gap recorded by lane sweep2-class1-1 (brief section 8), unchanged by the "
                 + "per-folder form. The folder's representative is an ONLINE file of an ONLINE database, tested with "
                 + "DATABASEPROPERTYEX(DB_NAME(...), 'Status') and mf.state: the body names no sys.databases (ruling K9-R1), so I-1 and "
                 + "guard G1 do not apply, and where the status is not visible to the login (NULL) the file is kept, as before."),
                ("database_unavailable", "6781a0c8435db40a7ad5cde724a94065fc978166ca818127eb6bfc04dc2770e0",
                 "the sys.master_files UNION is a completeness improvement, not a guard: it also counts a user database that has files "
                 + "but no visible sys.databases row, which is how an OFFLINE database looks on a version that hides its row from a login "
                 + "without ALTER ANY DATABASE or CREATE DATABASE in master (Microsoft documents that; on SQL Server 2025 the row stayed "
                 + "visible with VIEW ANY DATABASE alone, measured 2026-09-24). A login without VIEW ANY DEFINITION sees no such files and "
                 + "reads exactly what the old query read. Guard G3 was withdrawn after its premise was refuted on 2025 (brief section 9c)."),
            };

        internal sealed record AlertBody(string Id, string Query, string Signature);

        internal sealed record GuardSpec(string Name, int Number, string Text);

        internal static readonly GuardSpec G1 = new("G1", 50002, G1Text);
        internal static readonly GuardSpec G2 = new("G2", 50003, G2Text);

        /// <summary>THE ONE LIST of the guards a shipped alert may carry (lane vss-blind-alerts, 2026-09-25): G1 and G2
        /// here, G4 (THROW 50005, VIEW SERVER STATE) and G5 (THROW 50008, VIEW SERVER STATE, event sessions; lane
        /// gemini-tables-build batch 3) from AlertServerStateGuardCensusTests. The stray-guard rule below
        /// reads it; a guard-shaped statement that is not exactly one of these is a violation.</summary>
        internal static readonly GuardSpec[] KnownGuards = { G1, G2, AlertServerStateGuardCensusTests.G4, AlertServerStateGuardCensusTests.G5 };

        /// <summary>
        /// Every deliberate error in a shipped alert that is NOT an exact KnownGuards statement, reviewed for ONE body
        /// (its <c>AlertDefinitionMigrator.DefinitionSignature</c> as it ships) and ONE error number. A two-way ratchet
        /// read by Every_deliberate_error_in_a_shipped_alert_is_a_guard_or_reviewed: a reviewed alert whose body changes
        /// goes red (review it again), and an entry whose alert no longer carries that error goes red (delete it).
        /// </summary>
        internal static readonly IReadOnlyList<(string AlertId, string DefinitionSignature, int Number, string Why)> ReviewedThrows =
            new[]
            {
                // Lane bundle-sp-triage-and-alerts (2026-11-25): the job history limiter alert's four not-evaluated THROWs, keyed on its
                // body as it ships (signature computed by the DefinitionSignature rule). Any body edit re-keys all four (C2-09).
                // Re-reviewed 2026-12-01 (lane antigravity-waves-1-7-land, class K4): the body changed ONLY in how it reads the longest waiter
                // (an OUTER APPLY per request became one grouped derived table, joined); the four THROW statements and the conditions that
                // raise them are byte-identical to the reviewed body, so each review below still holds. Re-signed to the new body.
                ("agent_job_history_limiter_long", "73a5a34c66e4bb4303658b2374e68063247da21a1d2891ee3e3ec1ee13e1511b", 50009,
                 "THROW 50009 on Azure SQL Managed Instance (EngineEdition 8), where reading the limiter is not proved: the alert reads Unknown, never Ok, mirroring PainNowSampler's limiter @err row (lane bundle-sp-triage-and-alerts, R-A6, C1-06)."),
                ("agent_job_history_limiter_long", "73a5a34c66e4bb4303658b2374e68063247da21a1d2891ee3e3ec1ee13e1511b", 50010,
                 "THROW 50010 on SQL Server on Linux, where reading the limiter is not proved: the alert reads Unknown, never Ok, mirroring PainNowSampler's limiter @err row (lane bundle-sp-triage-and-alerts, R-A6, C1-06)."),
                ("agent_job_history_limiter_long", "73a5a34c66e4bb4303658b2374e68063247da21a1d2891ee3e3ec1ee13e1511b", 50011,
                 "THROW 50011 when the login cannot see msdb.dbo.sp_jobhistory_row_limiter (OBJECT_ID is NULL), so a hidden procedure is never a silent no-reading: the alert reads Unknown, never Ok, mirroring PainNowSampler's limiter @err row (lane bundle-sp-triage-and-alerts, R-A6, C1-06)."),
                ("agent_job_history_limiter_long", "73a5a34c66e4bb4303658b2374e68063247da21a1d2891ee3e3ec1ee13e1511b", 50012,
                 "THROW 50012 on an engine edition outside 2, 3, 4, 5 and 8, where reading the limiter is not proved: the alert reads Unknown, never Ok, mirroring PainNowSampler's limiter @err row (lane bundle-sp-triage-and-alerts, R-A6, C1-06)."),
                ("integrity_check_overdue", "298e57ed895e14c22db45fcd771a3542c7c0817637a366d284d7fe7849ebe723", 50001,
                 "THROW 50001 when no online user database's last clean DBCC CHECKDB date can be read, so the alert reads Unknown "
                 + "instead of NULL (Adrian's ruling 2026-09-18, \"show it as Unknown now\"; pinned by IntegrityUnreadableIsUnknownTests)."),
                ("index_fragmentation", "3d1bbf424df90379e0ace4f3f54f3454f9816f06c4c9c8a998ee61996b4469e5", 50004,
                 "THROW 50004 when the one-database-at-a-time walk reaches 40 s before it has examined every online, accessible "
                 + "database: the message names how many were not examined, and the cycle reads Unknown rather than a MAX over part "
                 + "of the server (lane own-query-cost-tune-and-guard, 2026-10-14, Adrian's 2026-10-12 ruling: one database at a "
                 + "time with a time limit; design review findings 1 and 9)."),

                // Lane autogrow-alerts-never-fire (2026-10-15): the three autogrow alerts read the DEFAULT TRACE (EventClass 92
                // data, 93 log; Adrian's ruling 2026-10-14 22:31) instead of a system_health event that session never records.
                // Two plain top-level guards each, NOT the nested EngineEdition shape reserved for G1/G2/G4. 50004 is the
                // withdrawn G3, reused by index_fragmentation's walk limit since de4c1943, and not used here. Pinned by DefaultTraceUnreadableIsUnknownTests; the source is on
                // AlertEventSourceRecordedCensusTests.MeasuredSources.
                // Re-reviewed 2026-10-27 (lane bundle-alert-windows): the three bodies changed ONLY in their look-back window
                // (DATEADD(MINUTE, -5, ...) -> DATEADD(SECOND, -3660, ...), the hourly tier plus 60 s); both THROW statements and the
                // conditions that raise them are byte-identical to the reviewed bodies, so each review below still holds.
                // Re-reviewed 2026-11-19 (lane collector-cadence-and-report, CC3): the window moved again with the tier,
                // DATEADD(SECOND, -3660, ...) -> DATEADD(SECOND, -21660, ...) (hygiene, 6 h, plus 60 s); both THROW statements and
                // their conditions are byte-identical, so each review still holds. Re-signed to the new bodies.
                ("data_file_autogrow", "98ae0950fe8e27bfcf9fc3919ec10a0df717384bc43cb17612c053c69afa0aba", 50006,
                 "THROW 50006 when the login lacks ALTER TRACE, which fn_trace_gettable needs (without it the server raises Msg 8189), "
                 + "so the alert reads Unknown naming the missing permission (pinned by DefaultTraceUnreadableIsUnknownTests)."),
                ("data_file_autogrow", "98ae0950fe8e27bfcf9fc3919ec10a0df717384bc43cb17612c053c69afa0aba", 50007,
                 "THROW 50007 when no default trace is running (server option default trace enabled = 0), so the alert reads Unknown "
                 + "instead of a count of 0 for ever (pinned by DefaultTraceUnreadableIsUnknownTests)."),
                ("log_file_autogrow", "60d6d3d04de8964523cc558ea8022c05d4f5849bd77f65a37011c4aff3090c3a", 50006,
                 "THROW 50006 when the login lacks ALTER TRACE, which fn_trace_gettable needs (without it the server raises Msg 8189), "
                 + "so the alert reads Unknown naming the missing permission (pinned by DefaultTraceUnreadableIsUnknownTests)."),
                ("log_file_autogrow", "60d6d3d04de8964523cc558ea8022c05d4f5849bd77f65a37011c4aff3090c3a", 50007,
                 "THROW 50007 when no default trace is running (server option default trace enabled = 0), so the alert reads Unknown "
                 + "instead of a count of 0 for ever (pinned by DefaultTraceUnreadableIsUnknownTests)."),
                ("tempdb_autogrow", "8d022c257886f05e14bc652df329b84b6ed66fc215779d275595352be569beec", 50006,
                 "THROW 50006 when the login lacks ALTER TRACE, which fn_trace_gettable needs (without it the server raises Msg 8189), "
                 + "so the alert reads Unknown naming the missing permission (pinned by DefaultTraceUnreadableIsUnknownTests)."),
                ("tempdb_autogrow", "8d022c257886f05e14bc652df329b84b6ed66fc215779d275595352be569beec", 50007,
                 "THROW 50007 when no default trace is running (server option default trace enabled = 0), so the alert reads Unknown "
                 + "instead of a count of 0 for ever (pinned by DefaultTraceUnreadableIsUnknownTests)."),
            };

        // ── Loading ─────────────────────────────────────────────────────────────────────────────────────

        /// <summary>Every alert in a definitions document that has a non-empty query, enabled or not,
        /// with its signature computed by the REAL migrator from the raw JSON node.</summary>
        internal static List<AlertBody> Bodies(JsonNode root) =>
            root["alerts"]!.AsArray()
                .Select(n => n!.AsObject())
                .Where(o => o["query"] is JsonValue v && v.TryGetValue<string>(out var q) && !string.IsNullOrWhiteSpace(q))
                .Select(o => new AlertBody(o["id"]!.GetValue<string>(), o["query"]!.GetValue<string>(), AlertDefinitionMigrator.DefinitionSignature(o)))
                .ToList();

        internal static JsonNode ShippedRoot() => JsonNode.Parse(File.ReadAllText(AlertQueryCensusSource.ShippedPath()))!;

        // ── The tree walk ───────────────────────────────────────────────────────────────────────────────

        internal sealed class Reads
        {
            public bool NamesSysDatabases;
            public bool CallsHasDbAccess;
            public bool ReadsMasterFiles;
            public int DynamicLiteralsWalked;
        }

        private sealed class ReadVisitor : TSqlFragmentVisitor
        {
            private readonly Reads _reads;
            private readonly int _depth;
            public ReadVisitor(Reads reads, int depth) { _reads = reads; _depth = depth; }

            public override void ExplicitVisit(NamedTableReference node)
            {
                var name = node.SchemaObject;
                var schema = name?.SchemaIdentifier?.Value;
                var baseName = name?.BaseIdentifier?.Value;
                if (baseName != null)
                {
                    var sys = schema == null || string.Equals(schema, "sys", StringComparison.OrdinalIgnoreCase) || string.Equals(schema, "dbo", StringComparison.OrdinalIgnoreCase);
                    if ((string.Equals(baseName, "databases", StringComparison.OrdinalIgnoreCase) && string.Equals(schema, "sys", StringComparison.OrdinalIgnoreCase))
                        || (string.Equals(baseName, "sysdatabases", StringComparison.OrdinalIgnoreCase) && sys))
                        _reads.NamesSysDatabases = true;
                    if ((string.Equals(baseName, "master_files", StringComparison.OrdinalIgnoreCase) && string.Equals(schema, "sys", StringComparison.OrdinalIgnoreCase))
                        || (string.Equals(baseName, "sysaltfiles", StringComparison.OrdinalIgnoreCase) && sys))
                        _reads.ReadsMasterFiles = true;
                }
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(FunctionCall node)
            {
                if (string.Equals(node.FunctionName?.Value, "HAS_DBACCESS", StringComparison.OrdinalIgnoreCase))
                    _reads.CallsHasDbAccess = true;
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(StringLiteral node)
            {
                // Dynamic SQL: a literal that parses cleanly is walked as a tree too (depth-limited).
                if (_depth < 3 && !string.IsNullOrWhiteSpace(node.Value))
                {
                    var inner = AlertQueryCensusSource.Parse(node.Value, out var errors);
                    if (inner != null && errors.Count == 0 && inner.Batches.Count > 0)
                    {
                        _reads.DynamicLiteralsWalked++;
                        inner.Accept(new ReadVisitor(_reads, _depth + 1));
                    }
                }
                base.ExplicitVisit(node);
            }
        }

        /// <summary>ScriptDom's own rendering of a subtree. Keyword case and whitespace are the generator's;
        /// identifiers keep the author's case, so renderings are compared ignoring case (T-SQL resolves
        /// these names case-insensitively). The THROW message is compared exactly, as the parsed literal.</summary>
        internal static string Render(TSqlFragment fragment)
        {
            new Sql160ScriptGenerator(new SqlScriptGeneratorOptions()).GenerateScript(fragment, out var script);
            return script.Trim();
        }

        private static bool SameTree(TSqlFragment a, TSqlFragment b) =>
            string.Equals(Render(a), Render(b), StringComparison.OrdinalIgnoreCase);

        private static BooleanExpression Unwrap(BooleanExpression e) =>
            e is BooleanParenthesisExpression p ? Unwrap(p.Expression) : e;

        /// <summary>The conjuncts of a predicate: every operand of its top-level AND chain, in order.</summary>
        internal static List<BooleanExpression> Conjuncts(BooleanExpression e)
        {
            e = Unwrap(e);
            if (e is BooleanBinaryExpression b && b.BinaryExpressionType == BooleanBinaryExpressionType.And)
                return Conjuncts(b.FirstExpression).Concat(Conjuncts(b.SecondExpression)).ToList();
            return new List<BooleanExpression> { e };
        }

        /// <summary>A guard's SHAPE: IF (no ELSE) whose THEN is an IF (no ELSE) whose THEN is a THROW, the
        /// outer predicate testing SERVERPROPERTY('EngineEdition'). Statements of this shape are the guards;
        /// what a query READS is enumerated from every other statement.</summary>
        internal sealed record GuardParts(IfStatement Outer, IfStatement Inner, ThrowStatement Throw);

        internal static GuardParts? GuardShape(TSqlStatement s)
        {
            if (s is not IfStatement outer || outer.ElseStatement != null) return null;
            if (outer.ThenStatement is not IfStatement inner || inner.ElseStatement != null) return null;
            if (inner.ThenStatement is not ThrowStatement thrown) return null;
            var mentionsEngineEdition = false;
            outer.Predicate.Accept(new EngineEditionFinder(() => mentionsEngineEdition = true));
            return mentionsEngineEdition ? new GuardParts(outer, inner, thrown) : null;
        }

        private sealed class EngineEditionFinder : TSqlFragmentVisitor
        {
            private readonly Action _found;
            public EngineEditionFinder(Action found) => _found = found;
            public override void ExplicitVisit(FunctionCall node)
            {
                if (string.Equals(node.FunctionName?.Value, "SERVERPROPERTY", StringComparison.OrdinalIgnoreCase)
                    && node.Parameters.Count == 1 && node.Parameters[0] is StringLiteral lit
                    && string.Equals(lit.Value, "EngineEdition", StringComparison.OrdinalIgnoreCase))
                    _found();
                base.ExplicitVisit(node);
            }
        }

        /// <summary>Why a statement is not exactly <paramref name="spec"/>, or null when it is.</summary>
        internal static string? Mismatch(TSqlStatement s, GuardSpec spec)
        {
            var got = GuardShape(s);
            if (got == null)
                return "not guard-shaped (an IF testing EngineEdition, no ELSE, whose THEN is an IF with no ELSE, whose THEN is a THROW)";
            var want = GuardShape(ParseGuard(spec.Text))!;

            if (!SameTree(got.Outer.Predicate, want.Outer.Predicate))
                return $"outer IF tests [{Render(got.Outer.Predicate)}], expected [{Render(want.Outer.Predicate)}]";
            var gotConj = Conjuncts(got.Inner.Predicate);
            var wantConj = Conjuncts(want.Inner.Predicate);
            if (gotConj.Count != wantConj.Count)
                return $"inner IF has {gotConj.Count} conjunct(s), expected {wantConj.Count}: [{string.Join("] AND [", gotConj.Select(Render))}]";
            for (var k = 0; k < wantConj.Count; k++)
                if (!SameTree(gotConj[k], wantConj[k]))
                    return $"inner IF conjunct {k + 1} is [{Render(gotConj[k])}], expected [{Render(wantConj[k])}]";
            if (got.Throw.ErrorNumber is not IntegerLiteral num || num.Value != spec.Number.ToString())
                return $"THROW number {Render(got.Throw.ErrorNumber)}, expected {spec.Number}";
            if (got.Throw.Message is not StringLiteral msg || want.Throw.Message is not StringLiteral wantMsg
                || !string.Equals(msg.Value, wantMsg.Value, StringComparison.Ordinal))
                return "THROW message (as parsed) differs from the shipped wording";
            if (got.Throw.State is not IntegerLiteral st || st.Value != "1")
                return "THROW state is not 1";
            return null;
        }

        internal static TSqlStatement ParseGuard(string text)
        {
            var script = AlertQueryCensusSource.Parse(text, out var errors);
            Assert.True(script != null && errors.Count == 0, "a canonical guard does not parse: " + AlertQueryCensusSource.DescribeParseErrors(errors));
            return script!.Batches.SelectMany(b => b.Statements).Single();
        }

        /// <summary>A leading SET option: SET NOCOUNT ON (ScriptDom's PredicateSetStatement, a SetOnOffStatement),
        /// SET TRANSACTION ISOLATION LEVEL, SET LOCK_TIMEOUT and the like. SET @variable is not one.</summary>
        internal static bool IsSetOption(TSqlStatement s) =>
            s is SetOnOffStatement
            || (s.GetType().Name.StartsWith("Set", StringComparison.Ordinal) && s is not SetVariableStatement);

        internal sealed class Result
        {
            public List<string> Violations = new();
            public List<string> NamesSysDatabases = new();
            public List<string> CallsHasDbAccess = new();
            public List<string> ReadsMasterFiles = new();
            public int DynamicLiteralsWalked;
        }

        /// <summary>The census over any set of bodies. Pure: the tests below feed it the shipped catalogue
        /// and mutated copies of it.</summary>
        internal static Result Census(IEnumerable<AlertBody> bodies,
            IReadOnlyList<(string AlertId, string DefinitionSignature, string Why)> reviewed)
        {
            var r = new Result();
            var list = bodies.ToList();
            foreach (var a in list)
            {
                var script = AlertQueryCensusSource.Parse(a.Query, out var errors);
                if (script == null || errors.Count > 0)
                {
                    r.Violations.Add($"{a.Id}: its query does not parse ({AlertQueryCensusSource.DescribeParseErrors(errors)}), so this census cannot see what it reads.");
                    continue;
                }
                var statements = script.Batches.SelectMany(b => b.Statements).ToList();
                var reads = new Reads();
                foreach (var s in statements.Where(s => GuardShape(s) == null))
                    s.Accept(new ReadVisitor(reads, 0));
                r.DynamicLiteralsWalked += reads.DynamicLiteralsWalked;
                if (reads.NamesSysDatabases) r.NamesSysDatabases.Add(a.Id);
                if (reads.CallsHasDbAccess) r.CallsHasDbAccess.Add(a.Id);
                if (reads.ReadsMasterFiles) r.ReadsMasterFiles.Add(a.Id);

                if (!reads.NamesSysDatabases && !reads.CallsHasDbAccess && !reads.ReadsMasterFiles) continue;

                var first = statements.FindIndex(s => !IsSetOption(s));
                var next = first + 1;

                // R1: the first statement after any SET options is G1.
                if (reads.NamesSysDatabases || reads.CallsHasDbAccess)
                {
                    var why = first < 0 ? "missing (no statement after the SET options)" : Mismatch(statements[first], G1);
                    if (why != null)
                    {
                        r.Violations.Add($"{a.Id}: reads {Describe(reads)}, so its first statement after any SET options must be guard G1 (THROW 50002, VIEW ANY DATABASE); found: {why}. "
                                         + "Without it a login that cannot see every database answers as if all were well. CHECK: brief section 3a, and G1Text on this class.");
                        continue;
                    }
                }

                // R2: G2 is the very next statement.
                if (reads.CallsHasDbAccess)
                {
                    var why = next < 0 || next >= statements.Count ? "missing" : Mismatch(statements[next], G2);
                    if (why != null)
                        r.Violations.Add($"{a.Id}: calls HAS_DBACCESS, so the statement right after G1 must be guard G2 (THROW 50003, cannot enter any user database); found: {why}. "
                                         + "Without it a login that can enter no user database answers from the system databases alone. CHECK: brief section 3b, and G2Text on this class.");
                    next++;
                }

                // R3: a sys.master_files reader is on the reviewed list, for exactly this body.
                if (reads.ReadsMasterFiles)
                {
                    var entry = reviewed.FirstOrDefault(x => string.Equals(x.AlertId, a.Id, StringComparison.OrdinalIgnoreCase));
                    if (entry.AlertId == null)
                        r.Violations.Add($"{a.Id}: reads sys.master_files, and a login without VIEW ANY DEFINITION sees fewer (or no) rows of it, so what this alert reads for such a login must be REVIEWED. "
                                         + "It is not on MasterFilesReviewed. CHECK: what the alert reads for a login without VIEW ANY DEFINITION, against what it read before; then add an entry for its current body.");
                    else if (!string.Equals(entry.DefinitionSignature, a.Signature, StringComparison.OrdinalIgnoreCase))
                        r.Violations.Add($"{a.Id}: was reviewed for body {entry.DefinitionSignature}, but its body now signs {a.Signature}: the review covered a body that no longer ships. "
                                         + "CHECK: what the new body reads for a login without VIEW ANY DEFINITION, then re-sign or remove the MasterFilesReviewed entry.");
                }
            }

            // R3, the other direction: every reviewed entry still describes a sys.master_files reader.
            foreach (var x in reviewed)
            {
                var a = list.FirstOrDefault(b => string.Equals(b.Id, x.AlertId, StringComparison.OrdinalIgnoreCase));
                if (a == null || !r.ReadsMasterFiles.Contains(a.Id, StringComparer.OrdinalIgnoreCase))
                    r.Violations.Add($"MasterFilesReviewed names {x.AlertId}, which {(a == null ? "is not in the catalogue" : "no longer reads sys.master_files")}. Delete the entry.");
            }
            return r;
        }

        private static string Describe(Reads r) =>
            string.Join(" and ", new[] { r.NamesSysDatabases ? "sys.databases" : null, r.CallsHasDbAccess ? "HAS_DBACCESS" : null, r.ReadsMasterFiles ? "sys.master_files" : null }.Where(x => x != null));

        // ── The census, over the bytes that install ─────────────────────────────────────────────────────

        [Fact]
        public void Every_alert_that_reads_database_visibility_carries_its_guards()
        {
            var bodies = Bodies(ShippedRoot());
            Assert.NotEmpty(bodies);
            var r = Census(bodies, MasterFilesReviewed);

            _out.WriteLine($"alerts with a query: {bodies.Count}; dynamic-SQL literals parsed and walked: {r.DynamicLiteralsWalked}");
            _out.WriteLine($"R1 names sys.databases or sys.sysdatabases ({r.NamesSysDatabases.Count}): {string.Join(", ", r.NamesSysDatabases)}");
            _out.WriteLine($"R2 calls HAS_DBACCESS ({r.CallsHasDbAccess.Count}): {string.Join(", ", r.CallsHasDbAccess)}");
            _out.WriteLine($"R3 reads sys.master_files ({r.ReadsMasterFiles.Count}): {string.Join(", ", r.ReadsMasterFiles)}; reviewed: {string.Join(", ", MasterFilesReviewed.Select(x => x.AlertId))}");
            foreach (var b in bodies.Where(b => r.NamesSysDatabases.Contains(b.Id) || r.ReadsMasterFiles.Contains(b.Id)))
                _out.WriteLine($"  DefinitionSignature {b.Id} = {b.Signature}");   // the REAL AlertDefinitionMigrator.DefinitionSignature
            foreach (var v in r.Violations) _out.WriteLine("VIOLATION " + v);

            // R4: every enumerated set is non-empty, and no count is pinned.
            Assert.NotEmpty(r.NamesSysDatabases);
            Assert.NotEmpty(r.CallsHasDbAccess);
            Assert.NotEmpty(r.ReadsMasterFiles);
            Assert.True(r.Violations.Count == 0, string.Join(Environment.NewLine, r.Violations));
        }

        // ── R5: negative controls, one per rule, and the controls that keep the census honest ──────────

        private static Result CensusOf(params string[] queries) =>
            Census(queries.Select((q, i) => new AlertBody("specimen" + i, q, "specimen-signature")), Array.Empty<(string, string, string)>());

        internal static List<AlertBody> ShippedWith(string id, Func<string, string> mutate)
        {
            var root = ShippedRoot();
            var node = root["alerts"]!.AsArray().Select(n => n!.AsObject())
                .Single(o => string.Equals(o["id"]!.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase));
            var before = node["query"]!.GetValue<string>();
            var after = mutate(before);
            Assert.NotEqual(before, after);   // the mutation really happened
            node["query"] = after;
            return Bodies(root);
        }

        [Fact]
        public void R1_control_an_unguarded_read_of_sys_databases_is_a_violation()
        {
            var r = CensusOf("SELECT COUNT(*) AS value FROM sys.databases WHERE database_id > 4");
            Assert.Contains("guard G1", Assert.Single(r.Violations));

            var sysdb = CensusOf("SELECT COUNT(*) AS value FROM master.dbo.sysdatabases");
            Assert.Contains("guard G1", Assert.Single(sysdb.Violations));

            var guarded = CensusOf("SET NOCOUNT ON; " + G1Text + " SELECT COUNT(*) AS value FROM sys.databases WHERE database_id > 4;");
            Assert.Empty(guarded.Violations);

            // As the evaluator sends it: SqlSessionSafety.DefaultPrefix (SET options) in front of the body.
            var prefixed = CensusOf(SQLTriage.Data.SqlSessionSafety.DefaultPrefix + "SET NOCOUNT ON; " + G1Text + " SELECT COUNT(*) AS value FROM sys.databases;");
            Assert.Empty(prefixed.Violations);

            // A statement that is not a SET option before G1 is a violation: G1 must come FIRST.
            var late = CensusOf("DECLARE @n INT; " + G1Text + " SELECT COUNT(*) AS value FROM sys.databases;");
            Assert.Contains("guard G1", Assert.Single(late.Violations));
        }

        [Fact]
        public void R1_control_stripping_G1_from_a_shipped_alert_is_named()
        {
            var r = Census(ShippedWith("page_verify_disabled", q => q.Replace(G1Text + " ", "", StringComparison.Ordinal)), MasterFilesReviewed);
            var v = Assert.Single(r.Violations);
            Assert.StartsWith("page_verify_disabled:", v);
            Assert.Contains("guard G1", v);
        }

        [Fact]
        public void R1_control_a_read_inside_dynamic_SQL_still_requires_G1()
        {
            var r = CensusOf("SET NOCOUNT ON; DECLARE @t TABLE(n INT); INSERT INTO @t EXEC (N'SELECT database_id FROM sys.databases'); SELECT COUNT(*) AS value FROM @t;");
            Assert.Contains("guard G1", Assert.Single(r.Violations));
            Assert.True(r.DynamicLiteralsWalked > 0);
        }

        [Theory]
        [InlineData("THROW 50002,", "THROW 50099,", "THROW number 50099")]
        [InlineData("IF CONVERT(int, SERVERPROPERTY('EngineEdition')) <> 5 IF HAS_PERMS", "IF HAS_PERMS", "not guard-shaped")]
        [InlineData("<> 5 IF", "<> 6 IF", "outer IF tests")]
        [InlineData("N'VIEW ANY DATABASE') = 0", "N'VIEW SERVER STATE') = 0", "conjunct 1")]
        [InlineData("N'VIEW ANY DATABASE') = 0", "N'VIEW ANY DATABASE') = 0 AND 1 = 1", "2 conjunct(s)")]
        [InlineData("remove any DENY", "remove every DENY", "message")]
        [InlineData("or on public.', 1;", "or on public.', 2;", "state")]
        public void R1_control_every_part_of_G1_is_checked(string from, string to, string expected)
        {
            Assert.Contains(from, G1Text);
            var mutated = G1Text.Replace(from, to, StringComparison.Ordinal);
            var r = CensusOf(mutated + " SELECT COUNT(*) AS value FROM sys.databases;");
            Assert.Contains(expected, Assert.Single(r.Violations));
        }

        [Fact]
        public void R1_control_a_guard_on_an_ELSE_branch_is_not_a_guard()
        {
            var r = CensusOf(G1Text.TrimEnd(';') + " ELSE PRINT 1; SELECT COUNT(*) AS value FROM sys.databases;");
            Assert.Contains("guard G1", Assert.Single(r.Violations));
        }

        [Fact]
        public void Formatting_control_a_reformatted_guard_still_matches_because_the_census_reads_the_tree()
        {
            var reformatted = "set nocount on;\r\nif convert(INT, serverproperty('EngineEdition'))<>5\r\n    if has_perms_by_name(null,null,N'VIEW ANY DATABASE')=0\r\n        throw 50002, N'SQLTriage cannot see every database on this server. The monitoring login lacks VIEW ANY DATABASE, so this alert cannot give a reading. Grant it VIEW ANY DATABASE, and remove any DENY of VIEW ANY DATABASE on the login or on public.', 1;\r\nselect count(*) as value from sys.databases;";
            Assert.Empty(CensusOf(reformatted).Violations);
        }

        [Fact]
        public void R2_control_HAS_DBACCESS_without_G2_is_a_violation()
        {
            var r = CensusOf(G1Text + " SELECT COUNT(*) AS value FROM sys.databases WHERE HAS_DBACCESS(name) = 1;");
            Assert.Contains("guard G2", Assert.Single(r.Violations));

            var guarded = CensusOf(G1Text + " " + G2Text + " SELECT COUNT(*) AS value FROM sys.databases WHERE HAS_DBACCESS(name) = 1;");
            Assert.Empty(guarded.Violations);
        }

        [Fact]
        public void R2_control_stripping_G2_from_a_shipped_alert_is_named()
        {
            var r = Census(ShippedWith("vlf_count", q => q.Replace(G2Text + " ", "", StringComparison.Ordinal)), MasterFilesReviewed);
            var v = Assert.Single(r.Violations);
            Assert.StartsWith("vlf_count:", v);
            Assert.Contains("guard G2", v);
        }

        [Theory]
        [InlineData(" AND NOT EXISTS (SELECT 1 FROM sys.databases WHERE database_id > 4 AND state = 0 AND HAS_DBACCESS(name) = 1)", "", "1 conjunct(s)")]
        [InlineData("AND HAS_DBACCESS(name) = 1)", "AND HAS_DBACCESS(name) = 0)", "conjunct 2")]
        [InlineData("this server''s user", "this servers user", "message")]
        public void R2_control_every_part_of_G2_is_checked(string from, string to, string expected)
        {
            Assert.Contains(from, G2Text);
            var mutated = G2Text.Replace(from, to, StringComparison.Ordinal);
            var r = CensusOf(G1Text + " " + mutated + " SELECT COUNT(*) AS value FROM sys.databases WHERE HAS_DBACCESS(name) = 1;");
            Assert.Contains(expected, Assert.Single(r.Violations));
        }

        [Fact]
        public void The_message_is_compared_as_the_parsed_literal_not_the_raw_text()
        {
            var parts = GuardShape(ParseGuard(G2Text));
            Assert.NotNull(parts);
            var message = Assert.IsType<StringLiteral>(parts!.Throw.Message).Value;
            Assert.Contains("this server's user databases", message);   // the doubled quote is parsed to one
            Assert.DoesNotContain("''", message);
        }

        [Fact]
        public void R3_control_an_unreviewed_master_files_reader_is_a_violation_until_reviewed_for_that_body()
        {
            var body = "SELECT COUNT(*) AS value FROM sys.master_files WHERE database_id > 4;";
            var r = CensusOf(body);
            Assert.Contains("not on MasterFilesReviewed", Assert.Single(r.Violations));

            var reviewed = Census(new[] { new AlertBody("x", body, "sig-a") }, new[] { ("x", "sig-a", "control") });
            Assert.Empty(reviewed.Violations);

            var otherBody = Census(new[] { new AlertBody("x", body, "sig-b") }, new[] { ("x", "sig-a", "control") });
            Assert.Contains("no longer ships", Assert.Single(otherBody.Violations));
        }

        [Fact]
        public void R3_ratchet_editing_database_unavailables_body_goes_red()
        {
            var r = Census(ShippedWith("database_unavailable", q => q.Replace("WHERE mf.database_id > 4", "WHERE mf.database_id > 5", StringComparison.Ordinal)), MasterFilesReviewed);
            var v = Assert.Single(r.Violations);
            Assert.StartsWith("database_unavailable:", v);
            Assert.Contains("no longer ships", v);
        }

        [Fact]
        public void R3_ratchet_editing_disk_space_lows_body_goes_red()
        {
            var r = Census(ShippedWith("disk_space_low", q => q.Replace("MIN(v.available_bytes / 1048576)", "MIN(v.available_bytes / 1048576.0)", StringComparison.Ordinal)), MasterFilesReviewed);
            var v = Assert.Single(r.Violations);
            Assert.StartsWith("disk_space_low:", v);
            Assert.Contains("no longer ships", v);
        }

        [Fact]
        public void R3_ratchet_an_entry_whose_alert_no_longer_reads_master_files_goes_red()
        {
            var bodies = Bodies(ShippedRoot());
            var pv = bodies.Single(b => b.Id == "page_verify_disabled");
            var r = Census(bodies, MasterFilesReviewed.Append(("page_verify_disabled", pv.Signature, "control")).ToList());
            Assert.Contains("no longer reads sys.master_files", Assert.Single(r.Violations));
        }

        /// <summary>G3 (THROW 50004) was withdrawn (brief 9c). No shipped alert may carry it, or any other GUARD-SHAPED
        /// statement (an IF on EngineEdition whose THEN is an IF whose THEN is a THROW) that is not exactly one of
        /// KnownGuards: G1, G2, G4 (THROW 50005, VIEW SERVER STATE; lane vss-blind-alerts) and G5 (THROW 50008; lane
        /// gemini-tables-build batch 3), each enforced where it is required by AlertServerStateGuardCensusTests. A THROW written in another shape is not seen by THIS rule;
        /// Every_deliberate_error_in_a_shipped_alert_is_a_guard_or_reviewed (below) sees every THROW and RAISERROR.
        /// database_unavailable and disk_space_low stay covered by the MasterFilesReviewed signature ratchet.</summary>
        [Fact]
        public void No_shipped_alert_carries_a_guard_other_than_G1_G2_or_G4()
        {
            var strays = new List<string>();
            foreach (var b in Bodies(ShippedRoot()))
            {
                var script = AlertQueryCensusSource.Parse(b.Query, out var errors);
                if (script == null || errors.Count > 0) continue;   // the main census names a parse failure
                foreach (var st in script.Batches.SelectMany(x => x.Statements).Where(st => GuardShape(st) != null))
                    if (KnownGuards.All(g => Mismatch(st, g) != null))
                        strays.Add($"{b.Id}: a guard-shaped statement that is none of {string.Join(", ", KnownGuards.Select(g => g.Name))}: {Render(st)}");
            }
            Assert.True(strays.Count == 0, string.Join(Environment.NewLine, strays));

            var control = AlertQueryCensusSource.Parse("IF CONVERT(int, SERVERPROPERTY('EngineEdition')) <> 5 IF 1 = 0 THROW 50004, N'x', 1;", out _)!
                .Batches.SelectMany(x => x.Statements).Single();
            Assert.NotNull(GuardShape(control));
            Assert.NotNull(Mismatch(control, G1));
            Assert.NotNull(Mismatch(control, G2));
            Assert.NotNull(Mismatch(control, AlertServerStateGuardCensusTests.G4));
            Assert.NotNull(Mismatch(control, AlertServerStateGuardCensusTests.G5));
        }

        // ── I-T: every statement that makes an alert read Unknown ON PURPOSE is a known guard or reviewed ──
        //    (lane vss-blind-alerts stage 1c, 2026-09-25). The stray-guard rule above sees only GUARD-SHAPED
        //    statements, so a THROW written in any other shape passed it (the class1-1 gate's mutation M4).
        //    This rule reads STRUCTURE: every ThrowStatement (numbered or a bare re-THROW), RaiseErrorStatement
        //    and RaiseErrorLegacyStatement at any depth, and inside parseable string literals (dynamic SQL,
        //    depth 3, the same walk as ReadVisitor, which is not changed).

        private sealed class DeliberateErrorVisitor : TSqlFragmentVisitor
        {
            private readonly List<(TSqlStatement Statement, bool Dynamic)> _found;
            private readonly int _depth;
            public DeliberateErrorVisitor(List<(TSqlStatement Statement, bool Dynamic)> found, int depth) { _found = found; _depth = depth; }

            public override void ExplicitVisit(ThrowStatement node) { _found.Add((node, _depth > 0)); base.ExplicitVisit(node); }
            public override void ExplicitVisit(RaiseErrorStatement node) { _found.Add((node, _depth > 0)); base.ExplicitVisit(node); }
            public override void ExplicitVisit(RaiseErrorLegacyStatement node) { _found.Add((node, _depth > 0)); base.ExplicitVisit(node); }

            public override void ExplicitVisit(StringLiteral node)
            {
                if (_depth < 3 && !string.IsNullOrWhiteSpace(node.Value))
                {
                    var inner = AlertQueryCensusSource.Parse(node.Value, out var errors);
                    if (inner != null && errors.Count == 0 && inner.Batches.Count > 0)
                        inner.Accept(new DeliberateErrorVisitor(_found, _depth + 1));
                }
                base.ExplicitVisit(node);
            }
        }

        /// <summary>The error number when it is written as an integer literal; null for a bare THROW, a variable, or a
        /// RAISERROR with a message string. Only a literal number can be reviewed.</summary>
        private static int? ErrorNumberOf(TSqlStatement s)
        {
            var e = s switch
            {
                ThrowStatement t => t.ErrorNumber,
                RaiseErrorStatement r => r.FirstParameter,
                RaiseErrorLegacyStatement l => l.FirstParameter,
                _ => null,
            };
            return e is IntegerLiteral lit && int.TryParse(lit.Value, out var n) ? n : null;
        }

        private static string KindOf(TSqlStatement s) =>
            s is ThrowStatement t ? (t.ErrorNumber == null ? "bare THROW" : "THROW") : "RAISERROR";

        /// <summary>The I-T census over any set of bodies. Pure. <paramref name="seen"/>, when given, receives one line per
        /// deliberate error that passed, saying why.</summary>
        internal static List<string> DeliberateErrors(IEnumerable<AlertBody> bodies,
            IReadOnlyList<(string AlertId, string DefinitionSignature, int Number, string Why)> reviewed, List<string>? seen = null)
        {
            var violations = new List<string>();
            var carried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = bodies.ToList();
            foreach (var a in list)
            {
                var script = AlertQueryCensusSource.Parse(a.Query, out var errors);
                if (script == null || errors.Count > 0) continue;   // the main census names a parse failure
                var statements = script.Batches.SelectMany(b => b.Statements).ToList();

                // A THROW is a guard only as the THROW of a TOP-LEVEL statement that is exactly one of KnownGuards.
                var guardThrows = new Dictionary<TSqlFragment, string>();
                foreach (var st in statements)
                {
                    var g = KnownGuards.FirstOrDefault(k => Mismatch(st, k) == null);
                    if (g != null) guardThrows[GuardShape(st)!.Throw] = g.Name;
                }

                var found = new List<(TSqlStatement Statement, bool Dynamic)>();
                foreach (var st in statements) st.Accept(new DeliberateErrorVisitor(found, 0));
                foreach (var (st, inDynamicSql) in found)
                {
                    if (guardThrows.TryGetValue(st, out var guardName)) { seen?.Add($"{a.Id}: guard {guardName}"); continue; }
                    var number = ErrorNumberOf(st);
                    var what = KindOf(st) + (number is int shown ? " " + shown : "") + (inDynamicSql ? " (inside dynamic SQL)" : "");
                    if (number is int num)
                    {
                        var entry = reviewed.FirstOrDefault(x => string.Equals(x.AlertId, a.Id, StringComparison.OrdinalIgnoreCase) && x.Number == num);
                        if (entry.AlertId != null)
                        {
                            carried.Add(entry.AlertId + "#" + num);
                            if (string.Equals(entry.DefinitionSignature, a.Signature, StringComparison.OrdinalIgnoreCase))
                            {
                                seen?.Add($"{a.Id}: {what}, reviewed");
                                continue;
                            }
                            violations.Add($"{a.Id}: {what} was reviewed for body {entry.DefinitionSignature}, but its body now signs {a.Signature}: the review covered a body that no longer ships. "
                                           + "CHECK: that this error is still deliberate and still reads Unknown for the right reason, then re-sign or remove the ReviewedThrows entry.");
                            continue;
                        }
                    }
                    violations.Add($"{a.Id}: {what} makes this alert read Unknown on purpose, and it is neither an exact top-level {string.Join("/", KnownGuards.Select(k => k.Name))} guard "
                                   + $"nor on ReviewedThrows for this body: {Render(st)} CHECK: make it an exact known guard, or review it and add a ReviewedThrows entry for this body.");
                }
            }

            // The other direction: every reviewed entry still describes an error its alert carries.
            foreach (var x in reviewed.Where(x => !carried.Contains(x.AlertId + "#" + x.Number)))
            {
                var exists = list.Any(b => string.Equals(b.Id, x.AlertId, StringComparison.OrdinalIgnoreCase));
                violations.Add($"ReviewedThrows names {x.AlertId} error {x.Number}, which {(exists ? "that alert no longer carries" : "is not in the catalogue")}. Delete the entry.");
            }
            return violations;
        }

        [Fact]
        public void Every_deliberate_error_in_a_shipped_alert_is_a_guard_or_reviewed()
        {
            var seen = new List<string>();
            var violations = DeliberateErrors(Bodies(ShippedRoot()), ReviewedThrows, seen);
            foreach (var group in seen.GroupBy(s => s.Substring(s.IndexOf(": ", StringComparison.Ordinal) + 2)).OrderBy(g => g.Key, StringComparer.Ordinal))
                _out.WriteLine($"{group.Key} ({group.Count()}): {string.Join(", ", group.Select(s => s.Substring(0, s.IndexOf(':'))))}");
            foreach (var v in violations) _out.WriteLine("VIOLATION " + v);
            Assert.NotEmpty(seen);
            Assert.Contains(seen, s => s.EndsWith(", reviewed", StringComparison.Ordinal));
            Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
        }

        public static IEnumerable<object[]> DeliberateErrorControls() => new[]
        {
            // (1) the class1-1 gate's M4: a non-guard-shaped THROW right after G1.
            new object[] { "THROW 50004 after G1", "THROW 50004", "IF HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW ANY DEFINITION') = 0 THROW 50004, N'x', 1;", true },
            new object[] { "THROW inside TRY", "THROW 50010", "BEGIN TRY THROW 50010, N'x', 1; END TRY BEGIN CATCH SELECT 1; END CATCH", false },
            new object[] { "THROW inside EXEC", "THROW 50011 (inside dynamic SQL)", "EXEC (N'THROW 50011, N''x'', 1;')", false },
            new object[] { "RAISERROR", "RAISERROR", "RAISERROR(N'x', 16, 1)", false },
            new object[] { "bare THROW in CATCH", "bare THROW", "BEGIN TRY SELECT 1; END TRY BEGIN CATCH THROW; END CATCH", false },
        };

        [Theory]
        [MemberData(nameof(DeliberateErrorControls))]
        public void IT_control_a_deliberate_error_that_is_not_a_known_guard_is_named(string label, string expected, string statement, bool afterG1)
        {
            var bodies = ShippedWith("page_verify_disabled", q => afterG1 ? q.Replace(G1Text, G1Text + " " + statement, StringComparison.Ordinal) : q + "; " + statement);
            var v = Assert.Single(DeliberateErrors(bodies, ReviewedThrows));
            Assert.StartsWith("page_verify_disabled: " + expected, v);
            _out.WriteLine($"{label}: {v}");
        }

        [Fact]
        public void IT_ratchet_editing_integrity_check_overdues_body_goes_red()
        {
            var bodies = ShippedWith("integrity_check_overdue", q => q.Replace("SELECT MAX(DATEDIFF(HOUR,", "SELECT MAX(DATEDIFF(MINUTE,", StringComparison.Ordinal));
            var v = Assert.Single(DeliberateErrors(bodies, ReviewedThrows));
            Assert.StartsWith("integrity_check_overdue: THROW 50001 was reviewed for body", v);
            Assert.Contains("no longer ships", v);
        }

        [Fact]
        public void IT_ratchet_an_entry_for_an_alert_with_no_such_error_goes_red()
        {
            var bodies = Bodies(ShippedRoot());
            var pv = bodies.Single(b => b.Id == "page_verify_disabled");
            var v = Assert.Single(DeliberateErrors(bodies, ReviewedThrows.Append(("page_verify_disabled", pv.Signature, 50001, "control")).ToList()));
            Assert.Contains("ReviewedThrows names page_verify_disabled error 50001, which that alert no longer carries", v);
        }

        [Fact]
        public void IT_control_a_known_guard_nested_below_the_top_level_is_not_a_guard()
        {
            // G1's exact text inside BEGIN ... END is guard-shaped but not top-level, so its THROW is not accepted.
            var bodies = ShippedWith("page_verify_disabled", q => q + "; IF 1 = 1 BEGIN " + G1Text + " END");
            var v = Assert.Single(DeliberateErrors(bodies, ReviewedThrows));
            Assert.StartsWith("page_verify_disabled: THROW 50002", v);
        }

        [Fact]
        public void A_query_that_does_not_parse_is_a_violation_not_a_skip()
        {
            var r = CensusOf("SELECT COUNT(*) AS value FROM sys.databases WHERE");
            Assert.Contains("does not parse", Assert.Single(r.Violations));
        }
    }
}
