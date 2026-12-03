/* In the name of God, the Merciful, the Compassionate */

// evidence/live-sessions-timeline-2026-11-19/BRIEF-step4a-live-timeline-tiles.md). ONE reader of an integer column, whatever
// width SQL Server sends it in: sys.dm_io_virtual_file_stats sends database_id and file_id as SMALLINT (PROVED on 2017, 2022
// and 2025), sys.master_files sends them as INT, and a direct GetInt32 on a smallint throws a cast exception. The live
// sampler's mapper (LiveSessionSampler.MapBatchAsync, rows D11) reads every id and counter through it; DiskIoService's two
// inline reads move to it in step 4a's section 4.5.

using System;
using System.Data.Common;
using System.Globalization;

namespace SQLTriage.Data.Services
{
    internal static class SqlIntReader
    {
        /// <summary>The column <paramref name="i"/> as an int (tinyint, smallint, int or a bigint in range).</summary>
        public static int Int32At(DbDataReader r, int i) => Convert.ToInt32(r.GetValue(i), CultureInfo.InvariantCulture);

        /// <summary>The column <paramref name="i"/> as a long (any integer width).</summary>
        public static long Int64At(DbDataReader r, int i) => Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);
    }
}
