/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Data;
using System.Globalization;

namespace SQLTriage.Data.Models
{
    /// <summary>
    /// The words a per-database dashboard panel uses to say it could not read every database it tried.
    ///
    /// <para>INVARIANT I-3. A dashboard panel that walks databases one at a time and could read SOME but not all of the
    /// databases it tried says so IN WHAT IT SHOWS: "1 database not read" / "N databases not read". It never shows a
    /// count, list or chart that reads as complete while a database it tried was not read, and no pre-filter (such as
    /// HAS_DBACCESS) drops a database it would have tried. A stat card's SQL returns the count as a column named
    /// <see cref="ColumnName"/>; a grid's SQL puts the note, built from <see cref="OneSuffix"/> and <see cref="ManySuffix"/>,
    /// in the [Database] cell of a row that comes first. The guard is PerDatabasePanelIsolationCensusTests (rules C5 and
    /// C6), which reads every such panel's SQL as a syntax tree and checks the literals against these constants.</para>
    /// </summary>
    public static class PartialReadText
    {
        /// <summary>The stat-card result column that carries the number of databases tried and not read.</summary>
        public const string ColumnName = "Not Read";

        /// <summary>The note's suffix for one database. The grid SQL's literal must equal it.</summary>
        public const string OneSuffix = " database not read";

        /// <summary>The note's suffix for two or more databases. The grid SQL's literal must equal it.</summary>
        public const string ManySuffix = " databases not read";

        /// <summary>"1 database not read", "3 databases not read". Callers show it only when n &gt; 0.</summary>
        public static string For(int n) => n.ToString(CultureInfo.InvariantCulture) + (n == 1 ? OneSuffix : ManySuffix);

        /// <summary>
        /// The number of databases a stat card's result says it could not read, from the first row's
        /// <see cref="ColumnName"/> cell. 0 for: a null table, no rows, no such column (every stat card outside the class,
        /// and a cache entry written before the column existed), DBNull, a cell that is not a whole number, or a negative
        /// one. The SQLite cache tier hands cells back as invariant strings and the hot tier as CLR types; both give the
        /// same number (the same two cases CachingQueryExecutor.TryReadCachedStat handles).
        /// </summary>
        public static int Read(DataTable? dt)
        {
            if (dt is null || dt.Rows.Count == 0 || !dt.Columns.Contains(ColumnName)) return 0;
            var cell = dt.Rows[0][ColumnName];
            if (cell is null || cell == DBNull.Value) return 0;

            double d;
            if (cell is string text)
            {
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return 0;
            }
            else
            {
                try { d = Convert.ToDouble(cell, CultureInfo.InvariantCulture); }
                catch (Exception) { return 0; }
            }

            if (double.IsNaN(d) || d < 1 || d > int.MaxValue || d != Math.Floor(d)) return 0;
            return (int)d;
        }
    }
}
