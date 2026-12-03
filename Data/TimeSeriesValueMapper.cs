/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Data;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    /// <summary>
    /// Maps a raw reader value for a TimeSeries point.
    ///
    /// A NULL / DBNull measurement is an UNMEASURED instant, not a zero. The old inline mapper
    /// coerced it to 0.0, which plotted a fabricated point that reads as "the queue is empty" /
    /// "the metric is at rest", a false all-clear on an availability signal (e.g. an AG
    /// log_send_queue_size that is NULL because the replica state is unknown). This helper returns
    /// <see cref="double.NaN"/> instead, a sentinel the caller drops so the series shows a gap
    /// rather than a false zero. It mirrors the StatCard mapper, which already refuses to render on
    /// a NULL value.
    /// </summary>
    public static class TimeSeriesValueMapper
    {
        public static double MapValue(object? raw)
            => raw is null || raw is DBNull ? double.NaN : Convert.ToDouble(raw);

        // INVARIANT (lane bundle-xe-ring-buffer-panels, I-2): this is the ONE row mapper for TimeSeries panel rows.
        // Both readers of those rows call it: DynamicDashboard.MapTimeSeriesPoint (the page) and
        // MetricHistoryCollectorService.MapPoint (retained history), so the page and the history cannot read a row
        // differently. It maps the LONG shape by column NAME: Time, Series, Value, one row per point. Every shipped
        // TimeSeries body is held to that shape by TimeSeriesPanelShapeCensusTests (structural, both served configs);
        // this mapper is pinned by TimeSeriesValueMapperTests, and corr.cpu_pct's live result is run through it by
        // TimeSeriesCpuPctLiveMapperTests. Before this lane a wide body (Time, "SQL CPU %", "Other CPU %") failed here
        // with the bare message "Series", logged as "Panel loading failed: Series"; it now names the missing column
        // and the columns the result did carry.

        /// <summary>
        /// Maps one TimeSeries row (long shape: <c>Time</c>, <c>Series</c>, <c>Value</c>) to a point. A NULL Value
        /// becomes <see cref="double.NaN"/> (see <see cref="MapValue"/>); a NULL Time becomes
        /// <see cref="DateTime.MinValue"/> and a NULL Series becomes "", as before. A result without one of the three
        /// columns throws <see cref="InvalidOperationException"/> naming it.
        /// </summary>
        public static TimeSeriesPoint MapPoint(IDataReader reader) => new()
        {
            Time = reader[Ordinal(reader, "Time")] as DateTime? ?? DateTime.MinValue,
            Series = reader[Ordinal(reader, "Series")]?.ToString() ?? "",
            Value = MapValue(reader[Ordinal(reader, "Value")])
        };

        /// <summary>The column's ordinal: an exact name first, then case-insensitive (SqlDataReader's own order).</summary>
        private static int Ordinal(IDataReader reader, string name)
        {
            for (var i = 0; i < reader.FieldCount; i++)
                if (string.Equals(reader.GetName(i), name, StringComparison.Ordinal)) return i;
            for (var i = 0; i < reader.FieldCount; i++)
                if (string.Equals(reader.GetName(i), name, StringComparison.OrdinalIgnoreCase)) return i;
            var columns = string.Join(", ", Enumerable.Range(0, reader.FieldCount).Select(i => "'" + reader.GetName(i) + "'"));
            // INV-AUTH (lane bundle-operator-error-text M4, R2): guidance with CONSTANT words; the missing name and the
            // columns the query did return are LogDetail.
            throw new SQLTriage.Data.Services.AuthoredInvalidOperationException(
                "This TimeSeries query is missing a column it needs. A TimeSeries query must return Time, Series and Value, one row per point.")
            {
                LogDetail = "no column named '" + name + "'; columns returned: " + columns,
            };
        }
    }
}
