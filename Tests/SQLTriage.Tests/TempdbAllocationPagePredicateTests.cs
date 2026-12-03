/* In the name of God, the Merciful, the Compassionate */

// ── tempdb_contention's allocation-page filter (strings lane fix round, 2026-08-28) ────────────
//
// WHAT WAS WRONG. The lane's r2-11 fix gave tempdb_contention the database and page-type dimension
// sys.dm_os_wait_stats never had, by filtering sys.dm_os_waiting_tasks to database 2 and to
// allocation page numbers. The page arithmetic it shipped with was off by two:
//
//     p.pg = 2 OR (p.pg - 2) % 511232 = 0     -- GAM, as shipped
//     p.pg = 3 OR (p.pg - 3) % 511232 = 0     -- SGAM, as shipped
//
// A GAM interval is 511,232 pages, and the second GAM page is 511232 - not 511234. So the shipped
// predicate MISSED every GAM and SGAM page after the first pair and matched two ordinary data pages
// instead. Any tempdb data file over about 4 GB has those pages, and classic SGAM allocation
// contention on 2:1:511233 counted as zero while the alert's own description promised it was
// counting PFS, GAM and SGAM latch waits. Production tempdb files are routinely over 4 GB, so this
// was the common case and not the edge one. The PFS half (pg = 1 OR pg % 8088 = 0) was always right.
//
// THE TRUTH TABLE BELOW IS A MEASUREMENT, NOT A RECOLLECTION. On .\NEW2022 on 2026-08-28 a scratch
// database was created with a 4200 MB data file (instant file initialization confirmed enabled) and
// sys.dm_db_page_info was read directly for each page number:
//
//     1 PFS_PAGE   2 GAM_PAGE   3 SGAM_PAGE   8088 PFS_PAGE   16176 PFS_PAGE
//     511230 NULL  511231 NULL  511232 GAM_PAGE  511233 SGAM_PAGE
//     511234 NULL  511235 NULL  511236 NULL
//
// The scratch database was dropped and its files verified gone. That run also evaluated both the
// shipped and the corrected predicate against the same page numbers, which is what identified
// 511234/511235 as the two ordinary pages the shipped form matched.
//
// PAGE 0 (lane ctfp-no-fixed-value rider, 2026-10-08). Page 0 is a data file's header page
// (FILEHEADER_PAGE, type 15), not an allocation page, and 0 % 8088 = 0 and 0 % 511232 = 0, so the
// predicate counted it under both the PFS and the GAM terms (PROVED 2026-10-08 on .\NEW2022 tempdb by
// sys.dm_db_page_info: page 0 = FILEHEADER_PAGE, type 15). The predicate
// now opens with p.pg > 0 INSIDE the lifted parentheses, so the executed half below runs that term.
//
// PAGES 4, 8089 AND 16177 (lane tempdb-page-twins, 2026-10-08) were read the same way, on .\NEW2022
// tempdb file 1 (66,560 pages) at 01:57 that day: NULL page type, so not allocation pages (meta
// evidence/corpus-evidence-fixes-2026-10-08/critic/probes/out/pE2-pagetype-detailed.NEW2022.txt, which
// re-read pages 0, 1, 2, 3, 8088 and 16176 too). 8089 is the page a "% 8088 = 1" form would over-match.
//
// THE TRUTH TABLE IS ONE MEMBER, MeasuredPages below. This class's executed test reads it, and so does
// TempdbAllocationPageCensusTests, the guard for every OTHER shipped copy of this predicate (sp_triage's
// "Latches in TempDB" section, the vendored BPCheck script, any SQL string in a Config JSON file).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests
{
    public class TempdbAllocationPagePredicateTests
    {
        private static string ShippedQuery()
        {
            var json = File.ReadAllText(
                Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json"));
            var file = JsonSerializer.Deserialize<AlertDefinitionsFile>(
                json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(file);
            return file!.Alerts
                .Single(a => string.Equals(a.Id, "tempdb_contention", StringComparison.OrdinalIgnoreCase))
                .Query!;
        }

        /// <summary>
        /// The predicate as the shipped query carries it: everything after <c>p.pg IS NOT NULL AND</c>
        /// up to the trailing semicolon. Lifted from the file rather than retyped, so this suite can
        /// only ever be testing the text that installs.
        /// </summary>
        private static string PagePredicate()
        {
            var m = Regex.Match(ShippedQuery(), @"p\.pg IS NOT NULL AND\s*(\(.+\))\s*;", RegexOptions.Singleline);
            Assert.True(m.Success,
                "tempdb_contention's query no longer has the 'p.pg IS NOT NULL AND (...)' shape this "
                + "suite lifts its predicate from. Re-anchor it rather than deleting the tests.");
            return m.Groups[1].Value;
        }

        // ── 1. The always-on lint: the off-by-two form may not come back ────────────────────────

        [Fact]
        public void The_allocation_page_filter_uses_the_interval_and_not_an_offset_from_it()
        {
            var q = ShippedQuery();

            Assert.DoesNotContain("(p.pg - 2) % 511232", q, StringComparison.Ordinal);
            Assert.DoesNotContain("(p.pg - 3) % 511232", q, StringComparison.Ordinal);

            // The second GAM page is 511232 and the second SGAM page is 511233, so the interval is
            // taken modulo, not offset by the first pair's page numbers.
            Assert.Contains("p.pg % 511232 = 0", q, StringComparison.Ordinal);   // GAM
            Assert.Contains("p.pg % 511232 = 1", q, StringComparison.Ordinal);   // SGAM
            Assert.Contains("p.pg = 2", q, StringComparison.Ordinal);            // the first GAM
            Assert.Contains("p.pg = 3", q, StringComparison.Ordinal);            // the first SGAM
            Assert.Contains("p.pg % 8088 = 0", q, StringComparison.Ordinal);     // PFS, always correct

            // Page 0 is the file header page, and both modulo terms matched it. The exclusion sits
            // inside the parentheses PagePredicate() lifts, so the executed truth table runs it too.
            Assert.Contains("(p.pg > 0 AND (", q, StringComparison.Ordinal);
        }

        // ── 2. The predicate EXECUTED, against the measured truth table ─────────────────────────

        /// <summary>
        /// Runs the shipped predicate as SQL over the page numbers whose types were read from
        /// sys.dm_db_page_info (see this file's header) and asserts it selects exactly the allocation
        /// pages among them. Armed by SQLTRIAGE_LIVE_INSTANCE; reports SKIPPED, never a vacuous pass,
        /// when unset. RUN ARMED on 2026-08-28 against <c>.\NEW2022</c>.
        ///
        /// <para>The arithmetic needs no tempdb and no big file - only a SQL Server to evaluate it -
        /// which is why the 4200 MB scratch database belongs in the header as the provenance of the
        /// expected set, and not in the test body as a four-second setup on every run.</para>
        /// </summary>
        [LiveFact("SQLTRIAGE_LIVE_INSTANCE")]
        public void The_shipped_predicate_selects_exactly_the_measured_allocation_pages()
        {
            var target = Environment.GetEnvironmentVariable("SQLTRIAGE_LIVE_INSTANCE");
            Assert.False(string.IsNullOrWhiteSpace(target),
                "the attribute skips an unarmed run; this assertion is what makes a WEAKENED "
                + "attribute fail instead of passing on nothing");

            var values = string.Join(",", MeasuredPages.Keys.Select(k => "(" + k + ")"));
            var sql = "SET NOCOUNT ON; SELECT p.pg FROM (VALUES " + values
                      + ") AS v(pg) CROSS APPLY (SELECT v.pg AS pg) AS p WHERE " + PagePredicate();

            var matched = new HashSet<int>();
            var csb = new SqlConnectionStringBuilder
            {
                DataSource = target!,
                InitialCatalog = "master",
                IntegratedSecurity = true,
                TrustServerCertificate = true,
                ConnectTimeout = 10,
            };

            using (var conn = new SqlConnection(csb.ConnectionString))
            {
                conn.Open();
                using var cmd = new SqlCommand(sql, conn);
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) matched.Add(reader.GetInt32(0));
            }

            var expected = MeasuredPages.Where(kv => IsAllocationPage(kv.Value)).Select(kv => kv.Key).OrderBy(x => x).ToArray();
            Assert.Equal(expected, matched.OrderBy(x => x).ToArray());
        }

        // ── 3. THE truth table, one copy ─────────────────────────────────────────────────────────

        /// <summary>
        /// Each page number's type as sys.dm_db_page_info read it (this file's header gives the runs).
        /// ONE copy: the executed test above and TempdbAllocationPageCensusTests both read it. Only
        /// MEASURED pages belong here; a page number that is only arithmetic (24264, 1022464) does not.
        /// </summary>
        internal static readonly IReadOnlyDictionary<int, MeasuredPageType> MeasuredPages =
            new SortedDictionary<int, MeasuredPageType>
            {
                [0] = MeasuredPageType.FileHeader,  // FILEHEADER_PAGE (type 15): matched the PFS and GAM terms until 2026-10-08
                [1] = MeasuredPageType.Pfs,         // PFS_PAGE
                [2] = MeasuredPageType.Gam,         // GAM_PAGE
                [3] = MeasuredPageType.Sgam,        // SGAM_PAGE
                [4] = MeasuredPageType.None,        // NULL (measured 2026-10-08)
                [8088] = MeasuredPageType.Pfs,      // PFS_PAGE
                [8089] = MeasuredPageType.None,     // NULL (measured 2026-10-08): what a "% 8088 = 1" form would match
                [16176] = MeasuredPageType.Pfs,     // PFS_PAGE
                [16177] = MeasuredPageType.None,    // NULL (measured 2026-10-08)
                [511230] = MeasuredPageType.None,
                [511231] = MeasuredPageType.None,
                [511232] = MeasuredPageType.Gam,    // GAM_PAGE   - the 2026-08-28 shipped predicate MISSED this
                [511233] = MeasuredPageType.Sgam,   // SGAM_PAGE  - and this
                [511234] = MeasuredPageType.None,   // and matched this instead
                [511235] = MeasuredPageType.None,   // and this
                [511236] = MeasuredPageType.None,
            };

        /// <summary>sys.dm_db_page_info's page type, reduced to what the predicate has to decide.</summary>
        internal enum MeasuredPageType { None, FileHeader, Pfs, Gam, Sgam }

        internal static bool IsAllocationPage(MeasuredPageType type) =>
            type is MeasuredPageType.Pfs or MeasuredPageType.Gam or MeasuredPageType.Sgam;
    }
}
