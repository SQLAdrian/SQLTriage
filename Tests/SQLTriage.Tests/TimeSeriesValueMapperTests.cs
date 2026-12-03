/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Data;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Covers <see cref="TimeSeriesValueMapper.MapValue"/>, the seam extracted from dashboards-r2-04:
    /// <c>DynamicDashboard.MapTimeSeriesPoint</c> once coerced a NULL measurement into a plotted
    /// <c>0.0</c>, a fabricated point that reads as "the queue is empty / the metric is at rest" — a
    /// false all-clear on an availability signal such as an AG log_send_queue_size that is NULL because
    /// the replica state is unknown. The load-bearing assertion is that a NULL/DBNull maps to NaN (an
    /// unmeasured instant the caching layer then drops as a gap), NEVER to 0. If the 0.0 coercion is
    /// re-added, this test goes red.
    /// </summary>
    public class TimeSeriesValueMapperTests
    {
        [Fact]
        public void DbNull_maps_to_NaN_not_zero()
        {
            var v = TimeSeriesValueMapper.MapValue(DBNull.Value);
            Assert.True(double.IsNaN(v));
            Assert.NotEqual(0.0, v);
        }

        [Fact]
        public void Null_reference_maps_to_NaN()
        {
            Assert.True(double.IsNaN(TimeSeriesValueMapper.MapValue(null)));
        }

        [Theory]
        [InlineData(5.0)]
        [InlineData(0.0)]       // a REAL measured zero survives — only NULL becomes NaN
        [InlineData(-3.5)]
        [InlineData(1234567.0)]
        public void Real_values_pass_through_unchanged(double raw)
        {
            Assert.Equal(raw, TimeSeriesValueMapper.MapValue(raw));
        }

        [Fact]
        public void Boxed_integer_converts()
        {
            Assert.Equal(42.0, TimeSeriesValueMapper.MapValue((object)42L));
        }

        // ── MapPoint: the ONE TimeSeries row mapper (lane bundle-xe-ring-buffer-panels, I-2) ──
        // DynamicDashboard.MapTimeSeriesPoint and MetricHistoryCollectorService.MapPoint both call it. It maps the LONG
        // shape by column NAME. corr.cpu_pct shipped WIDE (Time, "SQL CPU %", "Other CPU %") and every load failed with the
        // bare message "Series"; a wide result must still fail, and the message must now say which column is missing.

        private static IDataReader Reader(DataTable t)
        {
            var r = t.CreateDataReader();
            Assert.True(r.Read(), "the fixture table has at least one row");
            return r;
        }

        private static DataTable Table(params (string Name, Type Type)[] columns)
        {
            var t = new DataTable();
            foreach (var (name, type) in columns) t.Columns.Add(name, type);
            return t;
        }

        [Fact]
        public void MapPoint_maps_a_long_row_by_column_name_not_position()
        {
            // Value first, Time last: a positional mapper would read the wrong cells.
            var t = Table(("Value", typeof(int)), ("Series", typeof(string)), ("Time", typeof(DateTime)));
            var at = new DateTime(2026, 10, 27, 6, 0, 0);
            t.Rows.Add(17, "SQL CPU %", at);
            var p = TimeSeriesValueMapper.MapPoint(Reader(t));
            Assert.Equal(at, p.Time);
            Assert.Equal("SQL CPU %", p.Series);
            Assert.Equal(17.0, p.Value);
        }

        [Fact]
        public void MapPoint_fails_loudly_on_a_wide_row_naming_the_missing_column()
        {
            var t = Table(("Time", typeof(DateTime)), ("SQL CPU %", typeof(int)), ("Other CPU %", typeof(int)));
            t.Rows.Add(new DateTime(2026, 10, 27, 6, 0, 0), 3, 14);
            // Lane bundle-operator-error-text M4 (R2): the operator's sentence is constant (an authored refusal, shown unchanged
            // to every caller); the missing column and the columns returned are LogDetail, in the log text (ToString).
            var ex = Assert.ThrowsAny<InvalidOperationException>(() => TimeSeriesValueMapper.MapPoint(Reader(t)));
            Assert.IsType<SQLTriage.Data.Services.AuthoredInvalidOperationException>(ex);
            Assert.Contains("no column named 'Series'", ex.ToString(), StringComparison.Ordinal);
            Assert.Contains("'SQL CPU %'", ex.ToString(), StringComparison.Ordinal);
            Assert.Contains("Time, Series and Value", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void MapPoint_maps_a_null_value_to_NaN_and_keeps_the_row()
        {
            var t = Table(("Time", typeof(DateTime)), ("Series", typeof(string)), ("Value", typeof(double)));
            t.Rows.Add(new DateTime(2026, 10, 27, 6, 0, 0), "Other CPU %", DBNull.Value);
            var p = TimeSeriesValueMapper.MapPoint(Reader(t));
            Assert.True(double.IsNaN(p.Value), "a NULL measurement is an unmeasured instant, never a fabricated 0");
            Assert.Equal("Other CPU %", p.Series);
        }

        [Fact]
        public void MapPoint_matches_names_case_insensitively_as_the_reader_indexer_did()
        {
            var t = Table(("time", typeof(DateTime)), ("SERIES", typeof(string)), ("value", typeof(long)));
            t.Rows.Add(new DateTime(2026, 10, 27, 6, 0, 0), "s", 5L);
            var p = TimeSeriesValueMapper.MapPoint(Reader(t));
            Assert.Equal("s", p.Series);
            Assert.Equal(5.0, p.Value);
        }
    }
}
